/* TakeSplitter hosted page: sign in, pick a OneDrive folder, run, watch progress. Plain JS. */
(() => {
  const $ = (s, r = document) => r.querySelector(s);
  const view = $('#view');
  const state = { me: null, folderId: 'root', folderPath: '/', items: [], chosen: null, poll: null };

  const api = async (method, url, body) => {
    const res = await fetch(url, { method, headers: body ? { 'Content-Type': 'application/json' } : undefined, body: body ? JSON.stringify(body) : undefined });
    if (res.status === 401) { state.me = null; route(); throw new Error('Please sign in'); }
    if (!res.ok) { let m = res.statusText; try { m = (await res.json()).error || m; } catch {} throw new Error(m); }
    const t = await res.text(); return t ? JSON.parse(t) : null;
  };
  let toastTimer;
  const toast = (m) => { const t = $('#toast'); t.textContent = m; t.hidden = false; clearTimeout(toastTimer); toastTimer = setTimeout(() => t.hidden = true, 3000); };
  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const mb = (b) => b >= 1073741824 ? (b / 1073741824).toFixed(1) + ' GB' : Math.round(b / 1048576) + ' MB';
  const fmt = (s) => { const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), sec = Math.floor(s % 60); return (h ? h + ':' : '') + String(m).padStart(2, '0') + ':' + String(sec).padStart(2, '0'); };
  const ago = (iso) => { const d = (Date.now() - new Date(iso)) / 1000; return d < 60 ? 'just now' : d < 3600 ? Math.round(d / 60) + ' min ago' : d < 86400 ? Math.round(d / 3600) + ' h ago' : new Date(iso).toLocaleDateString(); };
  const show = (tplId) => { view.innerHTML = ''; view.append($('#' + tplId).content.cloneNode(true)); };

  async function route() {
    clearInterval(state.poll);
    if (state.me === null) {
      try { state.me = await fetch('/api/me').then(r => r.status === 401 ? false : r.status === 503 ? 'setup' : r.json()); } catch { state.me = false; }
    }
    if (state.me === 'setup') { show('tpl-setup'); $('#redirect').textContent = location.origin + '/signin-oidc'; return; }
    if (!state.me) { show('tpl-signin'); $('#user').textContent = ''; $('#signout').hidden = true; return; }
    $('#user').textContent = state.me.name || state.me.email || ''; $('#signout').hidden = false;
    const m = location.hash.match(/^#job\/(\w+)/);
    if (m) renderJob(m[1]); else renderHome();
  }

  // ---------- home: folder picker + runs ----------
  async function renderHome() {
    show('tpl-home');
    $('#useFolder').onclick = chooseFolder;
    $('#start').onclick = startJob;
    await Promise.all([browse(state.folderId), loadJobs()]);
  }

  async function browse(id) {
    state.folderId = id;
    const list = $('#browser'); list.innerHTML = '<li class="muted">Loading…</li>';
    try {
      const data = await api('GET', `/api/drive/children?id=${encodeURIComponent(id)}`);
      state.folderPath = data.path; state.items = data.items;
      const crumbs = $('#crumbs'); crumbs.innerHTML = '';
      data.crumbs.forEach((c, i) => {
        if (i) crumbs.append(Object.assign(document.createElement('span'), { textContent: ' / ' }));
        const a = document.createElement('a'); a.href = '#'; a.textContent = c.name || 'OneDrive'; a.onclick = (e) => { e.preventDefault(); browse(c.id); }; crumbs.append(a);
      });
      list.innerHTML = '';
      const folders = data.items.filter(i => i.isFolder), videos = data.items.filter(i => i.isVideo);
      for (const f of folders) {
        const li = document.createElement('li'); li.className = 'folder';
        li.innerHTML = `<span class="icon">📁</span><span class="name">${esc(f.name)}</span><span class="meta">${f.childCount} items ›</span>`;
        li.onclick = () => browse(f.id); list.append(li);
      }
      for (const v of videos) {
        const li = document.createElement('li');
        li.innerHTML = `<span class="icon">🎞</span><span class="name">${esc(v.name)}</span><span class="meta">${v.durationSeconds ? fmt(v.durationSeconds) + ' · ' : ''}${mb(v.size)}</span>`;
        list.append(li);
      }
      if (!folders.length && !videos.length) list.innerHTML = '<li class="muted">Empty folder</li>';
      const total = videos.reduce((s, v) => s + v.size, 0);
      $('#folderInfo').textContent = videos.length ? `${videos.length} video${videos.length > 1 ? 's' : ''} here, ${mb(total)}` : 'No videos directly in this folder (subfolders are included)';
      $('#useFolder').disabled = id === 'root';
    } catch (e) { list.innerHTML = `<li class="muted">${esc(e.message)}</li>`; }
  }

  function chooseFolder() {
    state.chosen = { id: state.folderId, path: state.folderPath };
    $('#chosen').hidden = false; $('#chosenPath').textContent = state.chosen.path;
    $('#chosen').scrollIntoView({ behavior: 'smooth', block: 'start' });
  }

  async function startJob() {
    if (!state.chosen) return toast('Choose a folder first');
    const body = { inputFolderId: state.chosen.id, outputFolderName: $('#outName').value || 'Takes', preset: $('#preset').value, mode: $('#mode').value, handleSeconds: parseFloat($('#handles').value) || 0, nameTemplate: $('#nameTemplate').value, autoExport: $('#autoExport').checked };
    $('#start').disabled = true;
    try { const job = await api('POST', '/api/jobs', body); location.hash = '#job/' + job.id; }
    catch (e) { toast(e.message); $('#start').disabled = false; }
  }

  async function loadJobs() {
    const ul = $('#jobs'); if (!ul) return;
    const jobs = await api('GET', '/api/jobs');
    ul.innerHTML = jobs.length ? '' : '<li class="muted">No runs yet</li>';
    for (const j of jobs) {
      const li = document.createElement('li');
      li.innerHTML = `<a href="#job/${j.id}"><div>${esc(j.inputPath || j.inputFolderId)}</div><div class="meta">${stateLabel(j)} · ${ago(j.createdAt)}${j.takeCount ? ' · ' + j.takeCount + ' takes' : ''}</div></a>`;
      ul.append(li);
    }
  }

  const stateLabel = (j) => ({ queued: 'Queued', downloading: 'Downloading', analyzing: 'Analyzing', awaitingReview: 'Ready for review', exporting: 'Exporting', done: 'Done', failed: 'Failed', cancelled: 'Cancelled', interrupted: 'Interrupted' }[j.state] || j.state);
  const isActive = (j) => ['queued', 'downloading', 'analyzing', 'exporting'].includes(j.state);

  // ---------- job page ----------
  async function renderJob(id) {
    show('tpl-job');
    const refresh = async () => {
      let j; try { const d = await api('GET', `/api/jobs/${id}`); j = { ...d.summary, log: d.log, results: d.results, error: d.error, outputWebUrl: d.outputWebUrl, takes: d.takes }; } catch (e) { toast(e.message); clearInterval(state.poll); return; }
      if (!$('#jobTitle')) { clearInterval(state.poll); return; }
      $('#jobTitle').textContent = j.inputPath || j.inputFolderId;
      const st = $('#jobState'); st.textContent = stateLabel(j); st.className = 'state ' + (isActive(j) ? 'active' : j.state);
      $('#jobBar').style.width = Math.round((j.progress || 0) * 100) + '%';
      $('#jobMessage').textContent = j.error || j.message || '';
      $('#jobLog').textContent = (j.log || []).join('\n');
      const actions = $('#jobActions'); actions.innerHTML = '';
      const btn = (label, cls, fn) => { const b = document.createElement('button'); b.className = 'btn ' + cls; b.textContent = label; b.onclick = fn; actions.append(b); return b; };
      const link = (label, href) => { const a = document.createElement('a'); a.className = 'btn'; a.textContent = label; a.href = href; actions.append(a); };
      if (isActive(j)) btn('Cancel', 'danger', async () => { await api('POST', `/api/jobs/${id}/cancel`); refresh(); });
      if (['failed', 'cancelled', 'interrupted'].includes(j.state)) btn('Resume', 'primary', async () => { await api('POST', `/api/jobs/${id}/retry`); refresh(); });
      if (j.state === 'awaitingReview' || j.state === 'done') link('Review takes', `/jobs/${id}/review/`);
      if (j.state === 'awaitingReview' || j.state === 'done') btn(j.state === 'done' ? 'Export again' : 'Export now', 'primary', async () => { await api('POST', `/api/jobs/${id}/export`); refresh(); });
      if (j.outputWebUrl && (j.state === 'done' || j.state === 'exporting')) link('Open output folder', j.outputWebUrl);
      if (!isActive(j)) btn('Delete run', '', async () => { if (confirm('Delete this run and its cached data? Files already in OneDrive stay.')) { await api('DELETE', `/api/jobs/${id}`); location.hash = ''; } });

      if (j.takes && j.takes.length) {
        $('#takesCard').hidden = false; $('#takeCount').textContent = `(${j.takes.length})`;
        let html = '<table class="takes"><tr><th>#</th><th>In</th><th>Out</th><th>Length</th><th>Why</th><th></th></tr>'; let src = null;
        for (const t of j.takes) {
          if (t.source !== src) { src = t.source; html += `<tr><td colspan="6" class="src">${esc(src)}</td></tr>`; }
          html += `<tr><td>T${String(t.number).padStart(2, '0')}</td><td>${fmt(t.start)}</td><td>${fmt(t.end)}</td><td>${fmt(t.end - t.start)}</td><td class="muted small">${esc(t.signals.join('+'))}</td><td class="muted small">${t.status === 'proposed' ? '' : t.status}</td></tr>`;
        }
        $('#takesList').innerHTML = html + '</table>';
      }
      if (j.results && j.results.length) {
        $('#resultsCard').hidden = false; const ul = $('#results'); ul.innerHTML = '';
        for (const r of j.results) { const li = document.createElement('li'); li.innerHTML = `<span class="name">${esc(r.file)}</span><span class="meta" style="color:${r.error ? 'var(--bad)' : 'var(--ok)'}">${esc(r.error || 'uploaded')}</span>`; ul.append(li); }
      }
      if (!isActive(j)) clearInterval(state.poll);
    };
    await refresh();
    state.poll = setInterval(refresh, 2000);
  }

  window.addEventListener('hashchange', route);
  route();
})();
