try {
  const v = await (await fetch(`http://127.0.0.1:${process.env.CDP_PORT || 9222}/json/version`)).json();
  const ws = new WebSocket(v.webSocketDebuggerUrl);
  await new Promise(r => { ws.onopen = r; });
  ws.send(JSON.stringify({ id: 1, method: 'Browser.close' }));
  await new Promise(r => setTimeout(r, 500));
  console.log('已关闭测试用 Chrome');
} catch (e) { console.log('无需关闭:', e.message); }
