/* TakeSplitter review page. Plain JS, no build step. Talks to the local API in ReviewServer.cs. */
(() => {
  const $ = (s) => document.querySelector(s);
  const API = window.TAKESPLIT_API_BASE || '/api';
  const state = { project: null, sourceId: null, features: null, selectedTakeId: null, drag: null, exportJob: null };

  // ---------- helpers ----------
  const fmt = (s) => {
    if (s == null || isNaN(s)) return '--:--.-';
    const sign = s < 0 ? '-' : ''; s = Math.abs(s);
    const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), sec = s % 60;
    const body = `${String(m).padStart(2, '0')}:${sec.toFixed(1).padStart(4, '0')}`;
    return sign + (h ? `${h}:${body}` : body);
  };
  const api = async (method, url, body) => {
    const res = await fetch(url, { method, headers: body ? { 'Content-Type': 'application/json' } : undefined, body: body ? JSON.stringify(body) : undefined });
    if (!res.ok) { let msg = res.statusText; try { msg = (await res.json()).error || msg; } catch {} throw new Error(msg); }
    const text = await res.text(); return text ? JSON.parse(text) : null;
  };
  let toastTimer;
  const toast = (msg) => { const t = $('#toast'); t.textContent = msg; t.hidden = false; clearTimeout(toastTimer); toastTimer = setTimeout(() => t.hidden = true, 2500); };

  const source = () => state.project?.sources.find(s => s.id === state.sourceId);
  const takes = () => (state.project?.takes || []).filter(t => t.sourceId === state.sourceId).sort((a, b) => a.startSeconds - b.startSeconds);
  const selected = () => takes().find(t => t.id === state.selectedTakeId);
  const video = $('#video'), canvas = $('#timeline'), ctx = canvas.getContext('2d');

  // ---------- loading ----------
  async function loadProject(keepSelection = true) {
    state.project = await api('GET', `${API}/project`);
    $('#projectPath').textContent = state.project.path;
    const presetSel = $('#preset');
    if (!presetSel.options.length) {
      for (const name of state.project.presets) presetSel.append(new Option(name, name));
    }
    presetSel.value = state.project.preset.name;
    $('#threshold').value = state.project.preset.cutThreshold;
    $('#minTake').value = state.project.preset.minTakeSeconds;
    $('#minSilence').value = state.project.preset.minSilenceSeconds;
    renderSources();
    if (!keepSelection || !source()) { state.sourceId = state.project.sources[0]?.id || null; await selectSource(state.sourceId); }
    else renderTakes();
    $('#exportCount').textContent = `(${state.project.takes.filter(t => t.status !== 'rejected').length})`;
  }

  function renderSources() {
    const el = $('#sources'); el.innerHTML = '';
    for (const s of state.project.sources) {
      const n = state.project.takes.filter(t => t.sourceId === s.id).length;
      const div = document.createElement('div');
      div.className = 'source' + (s.id === state.sourceId ? ' active' : '');
      div.innerHTML = `<div class="name">${esc(s.name)}</div><div class="meta">${fmt(s.durationSeconds)} · ${s.width}x${s.height} ${s.frameRate?.toFixed(2)}fps${s.interlaced ? 'i' : ''} · ${n} take${n === 1 ? '' : 's'}${s.files.length > 1 ? ` · ${s.files.length} spanned files` : ''}</div>`;
      div.onclick = () => selectSource(s.id);
      el.append(div);
    }
  }

  async function selectSource(id) {
    state.sourceId = id; state.selectedTakeId = null; state.features = null;
    renderSources();
    const s = source();
    $('#empty').hidden = !!s; $('#player').hidden = !s; $('#takes').hidden = !s;
    if (!s) return;
    const hasProxy = state.project.hasProxies[s.id];
    $('#noProxy').hidden = hasProxy;
    video.hidden = !hasProxy;
    video.src = hasProxy ? `${API}/sources/${s.id}/proxy` : '';
    try { state.features = await api('GET', `${API}/sources/${s.id}/features?points=2000`); } catch { state.features = null; }
    renderTakes(); draw();
  }

  // ---------- takes table ----------
  function renderTakes() {
    const tbody = $('#takes tbody'); tbody.innerHTML = '';
    for (const t of takes()) {
      const tr = document.createElement('tr');
      tr.className = (t.id === state.selectedTakeId ? 'selected ' : '') + t.status;
      tr.innerHTML = `
        <td>T${String(t.number).padStart(2, '0')}</td>
        <td class="mono">${fmt(t.startSeconds)}</td><td class="mono">${fmt(t.endSeconds)}</td><td class="mono">${fmt(t.endSeconds - t.startSeconds)}</td>
        <td><span class="conf" title="${t.confidence}"><i style="width:${Math.round(t.confidence * 100)}%"></i></span></td>
        <td class="muted">${esc((t.signals || []).join('+'))}</td>
        <td><input data-field="scene" value="${esc(t.scene || '')}" placeholder="scene"></td>
        <td><input data-field="label" value="${esc(t.label || '')}" placeholder="label"></td>
        <td>${t.status}</td>
        <td class="actions">
          <button data-act="play" title="Play from in point">▶</button>
          <button data-act="confirm" title="Confirm">✓</button>
          <button data-act="reject" title="Reject (not exported)">✗</button>
          <button data-act="delete" title="Delete take">🗑</button>
        </td>`;
      tr.onclick = (e) => { if (e.target.tagName === 'INPUT' || e.target.tagName === 'BUTTON') return; select(t.id); };
      tr.querySelectorAll('input').forEach(inp => inp.onchange = () => patch(t.id, { [inp.dataset.field]: inp.value }));
      tr.querySelectorAll('button').forEach(btn => btn.onclick = async (e) => {
        e.stopPropagation(); select(t.id);
        const act = btn.dataset.act;
        if (act === 'play') { seek(t.startSeconds); video.play(); }
        if (act === 'confirm') await patch(t.id, { status: 'confirmed' });
        if (act === 'reject') await patch(t.id, { status: 'rejected' });
        if (act === 'delete') { if (confirm(`Delete take T${t.number}?`)) { await api('DELETE', `${API}/takes/${t.id}`); await loadProject(); } }
      });
      tbody.append(tr);
    }
  }
  function select(id) { state.selectedTakeId = id; renderTakes(); draw(); }
  async function patch(id, body) {
    try { await api('PUT', `${API}/takes/${id}`, body); await loadProject(); draw(); }
    catch (e) { toast(e.message); }
  }

  // ---------- timeline ----------
  const PAD_CSS = 20, RULER = 18;
  const PAD = () => PAD_CSS * devicePixelRatio;
  const dur = () => source()?.durationSeconds || state.features?.duration || 1;
  const xOf = (t) => PAD() + (t / dur()) * (canvas.width - 2 * PAD());
  const tOf = (x) => Math.max(0, Math.min(dur(), ((x - PAD()) / (canvas.width - 2 * PAD())) * dur()));

  function draw() {
    const rect = canvas.getBoundingClientRect();
    if (canvas.width !== Math.round(rect.width * devicePixelRatio)) { canvas.width = Math.round(rect.width * devicePixelRatio); canvas.height = Math.round(150 * devicePixelRatio); }
    const W = canvas.width, H = canvas.height, dpr = devicePixelRatio;
    ctx.clearRect(0, 0, W, H);
    if (!source()) return;
    const top = RULER * dpr, waveH = H - top;

    // waveform
    if (state.features?.rms?.length) {
      const rms = state.features.rms, n = rms.length;
      ctx.fillStyle = '#3a4a58';
      for (let i = 0; i < n; i++) {
        const db = Math.max(-60, rms[i]); const a = (db + 60) / 60;
        const x0 = xOf(i / n * dur()), x1 = xOf((i + 1) / n * dur());
        const h = a * waveH * 0.9;
        ctx.fillRect(x0, top + (waveH - h) / 2, Math.max(1, x1 - x0), h);
      }
    }
    // luma strip
    if (state.features?.luma?.length) {
      const luma = state.features.luma, n = luma.length;
      for (let i = 0; i < n; i++) {
        const v = Math.round(luma[i]); ctx.fillStyle = `rgb(${v},${v},${v})`;
        ctx.fillRect(xOf(i / n * dur()), H - 6 * dpr, Math.max(1, xOf((i + 1) / n * dur()) - xOf(i / n * dur())), 6 * dpr);
      }
    }
    // takes
    for (const t of takes()) {
      const x0 = xOf(t.startSeconds), x1 = xOf(t.endSeconds);
      ctx.fillStyle = t.status === 'confirmed' ? 'rgba(70,180,110,.35)' : t.status === 'rejected' ? 'rgba(200,80,60,.3)' : 'rgba(140,160,180,.28)';
      ctx.fillRect(x0, top, x1 - x0, waveH - 7 * dpr);
      ctx.strokeStyle = t.id === state.selectedTakeId ? '#3fb6c3' : 'rgba(255,255,255,.35)';
      ctx.lineWidth = (t.id === state.selectedTakeId ? 2 : 1) * dpr;
      ctx.strokeRect(x0 + .5, top + .5, x1 - x0 - 1, waveH - 7 * dpr - 1);
      ctx.fillStyle = '#e6edf3'; ctx.font = `${11 * dpr}px system-ui`;
      if (x1 - x0 > 30 * dpr) ctx.fillText(`T${String(t.number).padStart(2, '0')}`, x0 + 4 * dpr, top + 13 * dpr);
    }
    // pts gaps
    for (const g of state.features?.ptsGaps || []) { ctx.fillStyle = '#ffb74d'; ctx.fillRect(xOf(g.atSeconds) - dpr, top, 2 * dpr, waveH); }
    // ruler
    ctx.fillStyle = '#8a9bab'; ctx.font = `${10 * dpr}px system-ui`;
    const step = niceStep(dur());
    for (let t = 0; t <= dur(); t += step) { const x = xOf(t); ctx.fillRect(x, 0, dpr, RULER * dpr); ctx.fillText(fmt(t), x + 3 * dpr, 11 * dpr); }
    // playhead
    if (!video.hidden) { const x = xOf(video.currentTime || 0); ctx.fillStyle = '#ff5252'; ctx.fillRect(x - dpr, 0, 2 * dpr, H); }
  }
  const niceStep = (d) => [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600].find(s => d / s <= 12) || 3600;

  canvas.addEventListener('mousedown', (e) => {
    const x = (e.offsetX) * devicePixelRatio, y = e.offsetY * devicePixelRatio;
    if (y < RULER * devicePixelRatio) { seek(tOf(x)); return; }
    const grab = 6 * devicePixelRatio;
    for (const t of takes()) {
      if (Math.abs(xOf(t.startSeconds) - x) < grab) { state.drag = { id: t.id, edge: 'start' }; select(t.id); return; }
      if (Math.abs(xOf(t.endSeconds) - x) < grab) { state.drag = { id: t.id, edge: 'end' }; select(t.id); return; }
    }
    const hit = takes().find(t => x >= xOf(t.startSeconds) && x <= xOf(t.endSeconds));
    if (hit) select(hit.id); else seek(tOf(x));
  });
  canvas.addEventListener('mousemove', (e) => {
    const x = e.offsetX * devicePixelRatio;
    if (state.drag) {
      const t = takes().find(t => t.id === state.drag.id); if (!t) return;
      const v = tOf(x);
      if (state.drag.edge === 'start') t.startSeconds = Math.min(v, t.endSeconds - 0.1); else t.endSeconds = Math.max(v, t.startSeconds + 0.1);
      seek(v, false); draw(); return;
    }
    const grab = 6 * devicePixelRatio;
    canvas.style.cursor = takes().some(t => Math.abs(xOf(t.startSeconds) - x) < grab || Math.abs(xOf(t.endSeconds) - x) < grab) ? 'ew-resize' : 'crosshair';
  });
  window.addEventListener('mouseup', async () => {
    if (!state.drag) return;
    const t = takes().find(t => t.id === state.drag.id); state.drag = null;
    if (t) await patch(t.id, { startSeconds: t.startSeconds, endSeconds: t.endSeconds });
  });
  new ResizeObserver(draw).observe(canvas);

  // ---------- transport ----------
  function seek(t, updateVideo = true) { if (updateVideo && !video.hidden) video.currentTime = t; $('#clock').textContent = fmt(t); draw(); }
  video.addEventListener('timeupdate', () => { $('#clock').textContent = fmt(video.currentTime); draw(); });
  video.addEventListener('play', () => $('#playPause').textContent = 'Pause');
  video.addEventListener('pause', () => $('#playPause').textContent = 'Play');
  $('#playPause').onclick = () => video.paused ? video.play() : video.pause();
  document.querySelectorAll('[data-seek]').forEach(b => b.onclick = () => seek(Math.max(0, video.currentTime + parseFloat(b.dataset.seek))));

  const playhead = () => video.hidden ? null : video.currentTime;
  $('#setIn').onclick = () => { const t = selected(); const p = playhead(); if (t && p != null) patch(t.id, { startSeconds: p }); };
  $('#setOut').onclick = () => { const t = selected(); const p = playhead(); if (t && p != null) patch(t.id, { endSeconds: p }); };
  $('#split').onclick = async () => {
    const t = selected(); const p = playhead(); if (!t || p == null) return toast('Select a take and place the playhead inside it');
    try { await api('POST', `${API}/takes/${t.id}/split?at=${p}`); await loadProject(); draw(); } catch (e) { toast(e.message); }
  };
  $('#mergeNext').onclick = async () => {
    const t = selected(); if (!t) return toast('Select a take');
    try { await api('POST', `${API}/takes/${t.id}/merge-next`); await loadProject(); draw(); } catch (e) { toast(e.message); }
  };
  $('#newTake').onclick = async () => {
    const p = playhead(); if (p == null) return;
    const prev = takes().filter(t => t.endSeconds <= p).pop();
    const start = prev ? prev.endSeconds : 0;
    if (p - start < 0.5) return toast('Move the playhead further right');
    try { await api('POST', `${API}/sources/${state.sourceId}/takes`, { startSeconds: start, endSeconds: p }); await loadProject(); draw(); } catch (e) { toast(e.message); }
  };

  document.addEventListener('keydown', (e) => {
    if (e.target.tagName === 'INPUT' || e.target.tagName === 'SELECT') return;
    const k = e.key;
    if (k === ' ') { e.preventDefault(); $('#playPause').click(); }
    else if (k === 'ArrowLeft') seek(Math.max(0, video.currentTime - (e.shiftKey ? 10 : 1)));
    else if (k === 'ArrowRight') seek(video.currentTime + (e.shiftKey ? 10 : 1));
    else if (k === ',') seek(Math.max(0, video.currentTime - 1 / 25));
    else if (k === '.') seek(video.currentTime + 1 / 25);
    else if (k === '[') $('#setIn').click();
    else if (k === ']') $('#setOut').click();
    else if (k.toLowerCase() === 's') $('#split').click();
    else if (k.toLowerCase() === 'm') $('#mergeNext').click();
    else if (k.toLowerCase() === 'n') $('#newTake').click();
    else if (k === 'ArrowDown' || k === 'ArrowUp') {
      const list = takes(); if (!list.length) return;
      let i = list.findIndex(t => t.id === state.selectedTakeId); i = Math.max(0, Math.min(list.length - 1, i + (k === 'ArrowDown' ? 1 : -1)));
      select(list[i].id); seek(list[i].startSeconds);
    }
  });

  // ---------- re-detect ----------
  $('#resegment').onclick = async () => {
    const body = { preset: $('#preset').value, cutThreshold: parseFloat($('#threshold').value), minTakeSeconds: parseFloat($('#minTake').value), minSilenceSeconds: parseFloat($('#minSilence').value), replaceReviewed: $('#replaceReviewed').checked };
    try { const r = await api('POST', `${API}/resegment`, body); toast(`${r.takes} takes`); await loadProject(); draw(); } catch (e) { toast(e.message); }
  };
  $('#preset').onchange = () => {
    // Show the preset's defaults; the user may still tweak before re-detecting.
    const defaults = { narrative: [0.6, 3, 1.5], interview: [0.6, 5, 2.5], event: [0.7, 10, 3], continuous: [0.5, 5, 1.5] }[$('#preset').value];
    if (defaults) { [$('#threshold').value, $('#minTake').value, $('#minSilence').value] = defaults; }
  };

  // ---------- export ----------
  $('#export').onclick = async () => {
    const body = { outputDir: $('#outDir').value, mode: $('#mode').value, handleSeconds: parseFloat($('#handles').value), nameTemplate: $('#nameTemplate').value, container: $('#container').value, overwrite: $('#overwrite').checked, includeRejected: $('#includeRejected').checked };
    $('#export').disabled = true; $('#exportResults').innerHTML = '';
    try {
      const { jobId, outputDir } = await api('POST', `${API}/export`, body);
      $('#exportStatus').textContent = `Exporting to ${outputDir} ...`;
      const poll = async () => {
        const job = await api('GET', `${API}/jobs/${jobId}`);
        $('#exportStatus').textContent = `${job.state}: ${job.done}/${job.total} ${job.message || ''}`;
        if (job.state === 'running') return setTimeout(poll, 700);
        $('#export').disabled = false;
        for (const r of job.results || []) {
          const li = document.createElement('li'); li.textContent = `${r.file}${r.error ? ' : ' + r.error : ''}`; if (r.error) li.className = 'err'; $('#exportResults').append(li);
        }
        if (job.error) toast(job.error);
      };
      poll();
    } catch (e) { toast(e.message); $('#export').disabled = false; }
  };

  function esc(s) { return String(s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])); }

  loadProject(false).catch(e => toast('Could not load project: ' + e.message));
})();
