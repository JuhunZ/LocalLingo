const EXT_PATH = 'D:/DocumentData/NetRepostory/LocalLingo/extension';
for (let i = 0; i < 25; i++) {
  try { const v = await (await fetch(`http://127.0.0.1:${process.env.CDP_PORT||9222}/json/version`)).json(); var ver = v; break; } catch { await new Promise(r => setTimeout(r, 300)); }
}
const ws = new WebSocket(ver.webSocketDebuggerUrl);
await new Promise((res, rej) => { ws.onopen = res; ws.onerror = () => rej(new Error('ws fail')); });
let id = 0; const pending = new Map();
ws.onmessage = (e) => { const m = JSON.parse(e.data); if (m.id && pending.has(m.id)) { const p = pending.get(m.id); pending.delete(m.id); m.error ? p.rej(new Error(JSON.stringify(m.error))) : p.res(m.result); } };
const send = (method, params = {}) => new Promise((res, rej) => { const i = ++id; pending.set(i, {res, rej}); ws.send(JSON.stringify({id:i, method, params})); });
try {
  const r = await send('Extensions.loadUnpacked', { path: EXT_PATH });
  console.log('loaded:', JSON.stringify(r));
} catch (e) {
  console.log('load failed:', e.message);
}
ws.close();
