#!/usr/bin/env node
/* A tiny stand-in for the Microsoft Graph OneDrive endpoints TakeSplitter uses, backed by a folder on disk.
   Supports: /me, item metadata, children (paged), child-by-path, create folder, simple upload,
   upload sessions with Content-Range chunks, and pre-authenticated download URLs with Range.
   Usage: node fake-graph.js <root folder> [port] */
const http = require('http'), fs = require('fs'), path = require('path'), url = require('url'), crypto = require('crypto');
const root = path.resolve(process.argv[2] || 'drive'), port = parseInt(process.argv[3] || '7071', 10);
fs.mkdirSync(root, { recursive: true });
const idOf = (rel) => rel === '' ? 'root' : 'id-' + Buffer.from(rel).toString('base64url');
const relOf = (id) => id === 'root' ? '' : Buffer.from(id.replace(/^id-/, ''), 'base64url').toString();
const sessions = new Map();
const VIDEO = new Set(['.mts', '.m2ts', '.mp4', '.mov', '.mkv', '.avi', '.m4v', '.ts', '.mpg']);

function item(rel) {
  const abs = path.join(root, rel), st = fs.statSync(abs), name = rel === '' ? 'root' : path.basename(rel);
  const parentRel = rel === '' ? null : path.dirname(rel) === '.' ? '' : path.dirname(rel);
  const o = { id: idOf(rel), name, size: st.isDirectory() ? 0 : st.size, lastModifiedDateTime: st.mtime.toISOString(), eTag: '"' + st.mtimeMs + '"',
    webUrl: `http://127.0.0.1:${port}/web/${encodeURIComponent(rel)}`,
    parentReference: parentRel === null ? { path: '/drive/root:' } : { id: idOf(parentRel), path: '/drive/root:' + (parentRel ? '/' + parentRel.split(path.sep).join('/') : '') } };
  if (st.isDirectory()) o.folder = { childCount: fs.readdirSync(abs).length };
  else { o.file = { mimeType: VIDEO.has(path.extname(name).toLowerCase()) ? 'video/mp4' : 'application/octet-stream' };
    if (VIDEO.has(path.extname(name).toLowerCase())) o.video = { duration: 0 };
    o['@microsoft.graph.downloadUrl'] = `http://127.0.0.1:${port}/download/${encodeURIComponent(rel)}`; }
  return o;
}
const send = (res, code, body, headers = {}) => { const data = body === undefined ? '' : JSON.stringify(body); res.writeHead(code, { 'Content-Type': 'application/json', ...headers }); res.end(data); };
const readBody = (req) => new Promise(r => { const c = []; req.on('data', d => c.push(d)); req.on('end', () => r(Buffer.concat(c))); });
const safe = (rel) => { const p = path.normalize(rel).replace(/^(\.\.(\/|\\|$))+/, ''); return p === '.' ? '' : p; };

http.createServer(async (req, res) => {
  const u = url.parse(req.url, true); const p = decodeURIComponent(u.pathname);
  try {
    if (p === '/v1.0/me') return send(res, 200, { displayName: 'Fake User', mail: 'fake@example.test' });
    let m;
    if ((m = p.match(/^\/download\/(.*)$/))) {
      const abs = path.join(root, safe(m[1])); if (!fs.existsSync(abs)) return send(res, 404, {});
      const size = fs.statSync(abs).size; const range = req.headers.range && /bytes=(\d+)-/.exec(req.headers.range);
      const start = range ? parseInt(range[1], 10) : 0;
      res.writeHead(range ? 206 : 200, { 'Content-Type': 'application/octet-stream', 'Content-Length': size - start, ...(range ? { 'Content-Range': `bytes ${start}-${size - 1}/${size}` } : {}) });
      return fs.createReadStream(abs, { start }).pipe(res);
    }
    if ((m = p.match(/^\/upload\/([a-f0-9]+)$/)) && req.method === 'PUT') {
      const s = sessions.get(m[1]); if (!s) return send(res, 404, { error: { message: 'no session' } });
      const cr = /bytes (\d+)-(\d+)\/(\d+)/.exec(req.headers['content-range'] || ''); if (!cr) return send(res, 400, { error: { message: 'Content-Range required' } });
      const body = await readBody(req); const start = parseInt(cr[1], 10), end = parseInt(cr[2], 10), total = parseInt(cr[3], 10);
      if (body.length !== end - start + 1) return send(res, 400, { error: { message: `chunk length ${body.length} != range ${end - start + 1}` } });
      if (start !== s.received) return send(res, 416, { error: { message: `expected offset ${s.received}` } });
      if (body.length % 327680 !== 0 && end + 1 !== total) return send(res, 400, { error: { message: 'chunk must be a multiple of 320 KiB' } });
      fs.appendFileSync(s.tmp, body); s.received = end + 1;
      if (s.received >= total) { fs.mkdirSync(path.dirname(s.abs), { recursive: true }); fs.renameSync(s.tmp, s.abs); sessions.delete(m[1]); return send(res, 201, item(s.rel)); }
      return send(res, 202, { nextExpectedRanges: [`${s.received}-${total - 1}`] });
    }
    if (!p.startsWith('/v1.0/me/drive')) return send(res, 404, { error: { message: 'not found: ' + p } });
    let rest = p.slice('/v1.0/me/drive'.length); let rel;
    if (rest.startsWith('/root')) { rel = ''; rest = rest.slice(5); }
    else if ((m = rest.match(/^\/items\/([^/:]+)(.*)$/))) { rel = relOf(m[1]); rest = m[2]; }
    else return send(res, 400, { error: { message: 'bad drive url' } });
    if (!fs.existsSync(path.join(root, rel)) && !rest.startsWith(':/')) return send(res, 404, { error: { code: 'itemNotFound', message: 'item not found' } });

    if (rest === '' || rest === '/') return send(res, 200, item(rel));
    if (rest === '/children' && req.method === 'GET') {
      const all = fs.readdirSync(path.join(root, rel)).filter(n => !n.startsWith('.') && !n.endsWith('.part')).sort().map(n => item(rel ? path.join(rel, n) : n));
      const skip = parseInt(u.query.$skip || '0', 10), top = Math.min(parseInt(u.query.$top || '200', 10), 3); // tiny pages to exercise paging
      const page = all.slice(skip, skip + top); const out = { value: page };
      if (skip + top < all.length) out['@odata.nextLink'] = `http://127.0.0.1:${port}/v1.0/me/drive/${rel === '' ? 'root' : 'items/' + idOf(rel)}/children?$top=${top}&$skip=${skip + top}`;
      return send(res, 200, out);
    }
    if (rest === '/children' && req.method === 'POST') {
      const body = JSON.parse((await readBody(req)).toString() || '{}'); const childRel = rel ? path.join(rel, body.name) : body.name;
      if (fs.existsSync(path.join(root, childRel))) return send(res, 409, { error: { code: 'nameAlreadyExists', message: 'exists' } });
      fs.mkdirSync(path.join(root, childRel)); return send(res, 201, item(childRel));
    }
    if ((m = rest.match(/^:\/([^:]+):?(.*)$/))) {
      const childRel = safe(rel ? path.join(rel, decodeURIComponent(m[1])) : decodeURIComponent(m[1])); const action = m[2];
      if (action === '' && req.method === 'GET') return fs.existsSync(path.join(root, childRel)) ? send(res, 200, item(childRel)) : send(res, 404, { error: { code: 'itemNotFound', message: 'not found' } });
      if (action === '/content' && req.method === 'GET') { res.writeHead(302, { Location: `http://127.0.0.1:${port}/download/${encodeURIComponent(rel)}` }); return res.end(); }
      if (action === '/content' && req.method === 'PUT') { const body = await readBody(req); fs.mkdirSync(path.dirname(path.join(root, childRel)), { recursive: true }); fs.writeFileSync(path.join(root, childRel), body); return send(res, 201, item(childRel)); }
      if (action === '/createUploadSession' && req.method === 'POST') {
        const id = crypto.randomBytes(8).toString('hex'); const abs = path.join(root, childRel);
        sessions.set(id, { rel: childRel, abs, tmp: abs + '.part', received: 0 }); if (fs.existsSync(abs + '.part')) fs.unlinkSync(abs + '.part');
        return send(res, 200, { uploadUrl: `http://127.0.0.1:${port}/upload/${id}`, expirationDateTime: new Date(Date.now() + 3600e3).toISOString() });
      }
    }
    send(res, 404, { error: { message: 'unsupported: ' + req.method + ' ' + p } });
  } catch (e) { send(res, 500, { error: { message: e.message } }); }
}).listen(port, '127.0.0.1', () => console.log(`fake graph on http://127.0.0.1:${port}/v1.0 serving ${root}`));
