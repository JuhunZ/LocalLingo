// 行内标签还原的回归测试：不连真实模型，起一个假的 /v1/translate 接口，
// 在无头 Chrome 里装扩展跑一段「密集内联标签」的段落（README 那种）。
//
// 假接口故意做两件真模型常干的事：把代码字面量也翻掉、把标记原样带回。
// 断言的是结构：译文里的 <code> 必须是原文、<a href> 一个不少、<strong> 还在、
// 占位符不能漏进 DOM、代码不能被顶到段首。
//
// 跑法：node extension/test/markup.mjs

import http from 'node:http';
import { spawn, execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';

const PORT = Number(process.env.LLING_PORT || 5180);
const CDP_PORT = Number(process.env.CDP_PORT || 9333);
const CHROME = process.env.CHROME_PATH || 'C:/Program Files/Google/Chrome/Application/chrome.exe';
const EXT_DIR = path.resolve('extension');

const SRC_CODES = [
  'lang.latin/ea/cs',
  'direction=rtl',
  'rtlGutter',
  'pgBorders',
  'create --locale ar-SA'
];

const SRC_HREFS = [
  'https://example.com/i18n',
  'https://example.com/paragraph',
  'https://example.com/run',
  'https://example.com/table',
  'https://example.com/word-style',
  'https://example.com/textbox',
  'https://example.com/shape',
  'https://example.com/hf'
];

const data = { segments: [] };

const PAGE = `<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><title>markup fixture</title>
<style>
  body { max-width: 820px; margin: 40px auto; font: 16px/1.75 Georgia, serif; color: #1d1d1f; }
  code { font: 13px/1.5 Consolas, monospace; background: #f2f2f4; padding: 1px 4px; border-radius: 4px; }
  a { color: #0b62d6; }
</style></head>
<body>
<p id="rich" dir="auto"><strong>Word</strong> — full <a href="https://example.com/i18n">i18n &amp; RTL support</a>
(per-script font slots, per-script BCP-47 lang tags <code>lang.latin/ea/cs</code>,
complex-script bold/italic/size, <code>direction=rtl</code> cascading through
paragraph/run/section/table/style/header/footer/docDefaults, <code>rtlGutter</code>
+ <code>pgBorders</code> shorthand, locale-aware page numbering for Hindi/Arabic/Thai/CJK;
<code>create --locale ar-SA</code> auto-enables RTL),
<a href="https://example.com/paragraph">paragraphs</a> (framePr, tabs shorthand, char-based indents),
<a href="https://example.com/run">runs</a> (underline.color, position half-pts),
<a href="https://example.com/table">tables</a> (virtual column ops, hMerge),
<a href="https://example.com/word-style">styles</a>,
<a href="https://example.com/textbox">textbox</a> /
<a href="https://example.com/shape">shape</a> (textbox: rotation, gradient, shadow, opacity),
<a href="https://example.com/hf">headers/footers</a>.</p>

<p id="plain">NOMARK fallback path with <a href="https://example.com/kept">a link</a> and <code>keep_me</code>.</p>

<p id="alt">ALIAS round trip with <a href="https://example.com/alt">a link</a> and <code>code_x</code>.</p>

<h1 id="row" style="display:flex;align-items:center;gap:8px;font-size:20px;margin:18px 0">
  <a href="https://example.com/org">org</a><span>/</span><strong><a href="https://example.com/repo">repo</a></strong>
</h1>

<pre><code>const untouched = 1;</code></pre>
</body></html>`;

// 伪翻译：每个英文词换成一个「译」字，标记原样保留（模拟模型照抄占位符）
function fakeTranslate(text) {
  if (typeof text !== 'string') return '';
  if (text.includes('NOMARK')) {
    // 模型把标记全吞了，验证退回纯文本时不漏括号
    return text.replace(/[A-Za-z]{2,}/g, '译').replace(/<\s*\/?\s*[ace]\s*\d+\s*>/g, '');
  }
  const out = text.replace(/[A-Za-z]{2,}/g, '译');
  if (text.includes('ALIAS')) {
    // 长段落里模型常干的事：把 <a1> 写成 [a1]
    return out.replace(/<\s*(\/?)\s*([ace]\d+)\s*>/g, '[$1$2]');
  }
  return out;
}

const server = http.createServer(async (req, res) => {
  const send = (code, body) => {
    res.writeHead(code, {
      'content-type': 'application/json; charset=utf-8',
      'access-control-allow-origin': '*',
      'access-control-allow-headers': '*'
    });
    res.end(JSON.stringify(body));
  };

  if (req.method === 'OPTIONS') {
    res.writeHead(204, { 'access-control-allow-origin': '*', 'access-control-allow-headers': '*' });
    res.end();
    return;
  }

  if (req.method === 'GET' && (req.url === '/' || req.url.startsWith('/index'))) {
    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
    res.end(PAGE);
    return;
  }

  // 假后端：和真实 /v1/health 一样带上领域列表，扩展的领域下拉才有东西可选
  if (req.url === '/v1/health') {
    return send(200, {
      ok: true,
      source: 'auto',
      target: 'zh',
      domain: 'general',
      domains: [
        { id: 'general', name: '通用' },
        { id: 'tech', name: '技术文档' }
      ]
    });
  }

  let raw = '';
  for await (const chunk of req) raw += chunk;
  const body = raw ? JSON.parse(raw) : {};

  if (req.url === '/v1/translate/batch') {
    const segments = body.segments || [];
    data.segments.push(...segments);
    return send(200, { translations: segments.map(fakeTranslate), source: 'en', target: 'zh' });
  }

  if (req.url === '/v1/translate') return send(200, { text: fakeTranslate(body.text || '') });

  send(404, { error: 'not found' });
});

// ============ CDP ============

function connect(url) {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(url);
    let nextId = 0;
    const pending = new Map();

    ws.onopen = () => resolve({ send, close: () => ws.close() });
    ws.onerror = () => reject(new Error('CDP 连接失败'));
    ws.onmessage = (event) => {
      const message = JSON.parse(event.data);
      if (!message.id || !pending.has(message.id)) return;
      const { res, rej } = pending.get(message.id);
      pending.delete(message.id);
      if (message.error) rej(new Error(JSON.stringify(message.error)));
      else res(message.result);
    };

    function send(method, params = {}) {
      return new Promise((res, rej) => {
        const id = ++nextId;
        pending.set(id, { res, rej });
        ws.send(JSON.stringify({ id, method, params }));
      });
    }
  });
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitFor(fn, timeoutMs, label) {
  const started = Date.now();
  while (Date.now() - started < timeoutMs) {
    const value = await fn();
    if (value) return value;
    await sleep(300);
  }
  throw new Error(`超时：${label}`);
}

// Chrome 启动要一两秒，这期间 /json/list 是连不上的，别让它把整个流程打断
const list = async () => {
  try {
    return await (await fetch(`http://127.0.0.1:${CDP_PORT}/json/list`)).json();
  } catch {
    return [];
  }
};

let failures = 0;
function check(ok, label, detail) {
  if (ok) {
    console.log(`  ok   ${label}`);
  } else {
    failures++;
    console.log(`  FAIL ${label}${detail === undefined ? '' : ' -> ' + JSON.stringify(detail)}`);
  }
}

async function main() {
  await new Promise((resolve) => server.listen(PORT, '127.0.0.1', resolve));
  console.log(`假接口已起: http://127.0.0.1:${PORT}`);

  const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'lling-markup-'));
  // Chrome 137 之后命令行 --load-extension 已经不生效了，改用 CDP 的 Extensions.loadUnpacked
  // （需要 --enable-unsafe-extension-debugging）。
  const chrome = spawn(CHROME, [
    '--headless=new',
    `--remote-debugging-port=${CDP_PORT}`,
    '--enable-unsafe-extension-debugging',
    `--user-data-dir=${profile}`,
    '--no-first-run',
    '--no-default-browser-check',
    '--disable-gpu',
    'about:blank'
  ], { stdio: 'ignore' });

  const cleanup = () => {
    try {
      execFileSync('taskkill', ['/pid', String(chrome.pid), '/T', '/F'], { stdio: 'ignore' });
    } catch {
      // 已经退了
    }
  };

  try {
    const version = await waitFor(async () => {
      try {
        const response = await fetch(`http://127.0.0.1:${CDP_PORT}/json/version`);
        return response.ok ? response.json() : null;
      } catch {
        return null;
      }
    }, 25000, 'CDP 端口');

    const browser = await connect(version.webSocketDebuggerUrl);
    const loaded = await browser.send('Extensions.loadUnpacked', {
      path: EXT_DIR.replace(/\//g, '\\')
    });
    const extId = loaded.id;
    console.log('扩展 id:', extId);

    await browser.send('Target.createTarget', { url: `http://127.0.0.1:${PORT}/` });

    // Chrome 自带几个组件扩展，它们的 SW 也能被列出来但没有 storage 之类的 API。
    // 只认 URL 里带我们 extId 的 service worker。
    const worker = await waitFor(async () => {
      const targets = await list();
      return targets.find((t) => t.type === 'service_worker' && t.url.includes(extId)) || null;
    }, 20000, 'service worker');

    const background = await connect(worker.webSocketDebuggerUrl);
    await background.send('Runtime.enable');

    const evalInBackground = async (expression) => {
      const result = await background.send('Runtime.evaluate', {
        expression, awaitPromise: true, returnByValue: true
      });
      if (result.exceptionDetails) throw new Error('后台执行失败: ' + JSON.stringify(result.exceptionDetails));
      return result.result.value;
    };

    await evalInBackground(`chrome.storage.local.set({config:${JSON.stringify({
      port: PORT, token: 'test-token', source: 'auto', target: 'zh',
      autoTranslate: false, mode: 'bilingual', mark: false, floatingBall: true, cacheEnabled: false
    })}}).then(() => 'ok')`);

    // welcome 页用不上了，关掉免得抢 active tab
    await evalInBackground(`chrome.tabs.query({}).then(ts => Promise.all(
      ts.filter(t => (t.url||'').startsWith('chrome-extension://')).map(t => chrome.tabs.remove(t.id))
    )).then(() => 'closed')`);

    const page = await waitFor(async () => {
      const targets = await list();
      return targets.find((t) => t.type === 'page' && t.url.includes(`127.0.0.1:${PORT}`)) || null;
    }, 20000, '页面 target');

    const tab = await connect(page.webSocketDebuggerUrl);
    await tab.send('Page.enable');
    await tab.send('Runtime.enable');
    await tab.send('Page.bringToFront');
    await tab.send('Emulation.setDeviceMetricsOverride', {
      width: 900, height: 1200, deviceScaleFactor: 1, mobile: false
    });

    const evalInPage = async (expression) => {
      const result = await tab.send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
      if (result.exceptionDetails) throw new Error('页面执行失败: ' + JSON.stringify(result.exceptionDetails));
      return result.result.value;
    };

    const before = await evalInPage(`JSON.stringify({
      rich: document.getElementById('rich').innerHTML,
      plain: document.getElementById('plain').innerHTML,
      rowH: Math.round(document.getElementById('row').getBoundingClientRect().height)
    })`);

    // 没有 tabs 权限时 tab.url 是空的（host_permissions 只覆盖 5180），
    // 所以按 URL 找不准，退回「当前活动标签」——无头里只有一个窗口，够用。
    const tabId = await waitFor(async () => {
      const value = await evalInBackground(
        `chrome.tabs.query({active:true}).then(ts => String((ts[0] || {}).id || ''))`
      );
      return value || null;
    }, 15000, '标签页 id');

    await waitFor(async () => {
      const value = await evalInBackground(
        `chrome.tabs.sendMessage(${tabId},{type:'ping'}).then(r => JSON.stringify(r)).catch(e => 'ERR:' + e.message)`
      );
      return value && value.includes('"ok":true') ? value : null;
    }, 20000, 'content script 就绪');

    await evalInBackground(`chrome.tabs.sendMessage(${tabId},{type:'translate.start'}).then(r => JSON.stringify(r))`);

    await waitFor(async () => {
      const count = await evalInPage(`document.querySelectorAll('.lling-tr').length`);
      return count >= 3 ? count : null;
    }, 30000, '三段译文');
    await sleep(800);

    const info = JSON.parse(await evalInPage(`JSON.stringify((() => {
      const p = document.getElementById('rich');
      const tr = p.querySelector('.lling-tr');
      const flat = document.getElementById('plain').querySelector('.lling-tr');
      return {
        hasTr: !!tr,
        trText: tr ? tr.textContent : '',
        trHtml: tr ? tr.innerHTML : '',
        leaked: tr ? (tr.textContent.includes('⟦') || /<[/]?[ace][0-9]+>/.test(tr.textContent)) : null,
        trCodes: tr ? [...tr.querySelectorAll('code')].map(c => c.textContent) : [],
        trHrefs: tr ? [...tr.querySelectorAll('a[href]')].map(a => a.getAttribute('href')) : [],
        trStrong: tr ? tr.querySelectorAll('strong').length : 0,
        plainHasTr: !!flat,
        plainLeaked: flat ? (flat.textContent.includes('⟦') || /<[/]?[ace][0-9]+>/.test(flat.textContent)) : null,
        altTr: !!document.querySelector('#alt .lling-tr'),
        altHrefs: [...document.querySelectorAll('#alt .lling-tr a[href]')].map(a => a.getAttribute('href')),
        altCodes: [...document.querySelectorAll('#alt .lling-tr code')].map(c => c.textContent),
        altText: (document.querySelector('#alt .lling-tr') || {}).textContent || '',
        ball: (() => {
          const host = document.querySelector('.lling-ball');
          if (!host) return { found: false };
          const r = host.getBoundingClientRect();
          const style = getComputedStyle(host);
          return { found: true, w: Math.round(r.width), h: Math.round(r.height), display: style.display, right: Math.round(window.innerWidth - r.right) };
        })(),
        preText: (document.querySelector('pre') || {}).textContent || '',
        preTranslated: !!document.querySelector('pre .lling-tr'),
        rowTrLinks: document.querySelectorAll('#row .lling-tr a').length,
        rowH: Math.round(document.getElementById('row').getBoundingClientRect().height)
      };
    })())`));

    console.log('\n译文 DOM:', info.trHtml.slice(0, 240).replace(/></g, '>\n<'));

    console.log('\n结构检查:');
    check(info.hasTr, '段落有译文');
    check(info.leaked === false, '占位符没有漏进 DOM');
    check(JSON.stringify(info.trCodes) === JSON.stringify(SRC_CODES), '代码字面量原样还原（模型翻过也覆盖回原文）',
      { got: info.trCodes, want: SRC_CODES });
    check(JSON.stringify(info.trHrefs) === JSON.stringify(SRC_HREFS), '链接一个不少且 href 对得上',
      { got: info.trHrefs, want: SRC_HREFS });
    check(info.trStrong === 1, '<strong> 保留', info.trStrong);
    check(!info.trText.startsWith(SRC_CODES[0]), '代码没有被顶到段首', info.trText.slice(0, 40));
    check(info.plainHasTr && info.plainLeaked === false, '模型吞标记时退回纯文本且不漏括号');
    check(info.preTranslated === false && info.preText.includes('untouched'), '<pre> 没被翻');

    check(info.altTr && JSON.stringify(info.altHrefs) === JSON.stringify(['https://example.com/alt']),
      '模型把 <a1> 改写成 [a1] 时仍能还原链接', info.altHrefs);
    check(JSON.stringify(info.altCodes) === JSON.stringify(['code_x']), '改写成 [] 时代码也回填原文', info.altCodes);
    check(!/[⟦⟧]/.test(info.altText) && !/<[/]?[ace][0-9]+>/.test(info.altText) && !/\[a[0-9]+\]/.test(info.altText),
      '正文里没有残留标记', info.altText.slice(0, 60));

    check(info.ball && info.ball.found && info.ball.w === 27 && info.ball.h === 27 &&
      info.ball.right >= 0 && info.ball.right <= 22,
      '悬浮球 27×27，初次出现就贴着右边且完整可见', info.ball);

    // 悬浮球：球面用应用图标、悬停出小叉、已翻译出勾选、点叉收起
    const ballUi = JSON.parse(await evalInPage(`JSON.stringify((() => {
      const root = document.querySelector('.lling-ball').shadowRoot;
      const ball = root.querySelector('.ball');
      const r = ball.getBoundingClientRect();
      return {
        icon: root.querySelector('.logo').naturalWidth,
        label: getComputedStyle(root.querySelector('.label')).display,
        kill: getComputedStyle(root.querySelector('.kill')).opacity,
        tick: getComputedStyle(root.querySelector('.tick')).opacity,
        done: ball.classList.contains('done'),
        killW: Math.round(root.querySelector('.kill').getBoundingClientRect().width),
        tickW: Math.round(root.querySelector('.tick').getBoundingClientRect().width),
        disc: getComputedStyle(root.querySelector('.disc')).backgroundColor,
        discW: Math.round(root.querySelector('.disc').getBoundingClientRect().width),
        x: Math.min(Math.round(r.left + r.width / 2), document.documentElement.clientWidth - 6),
        y: Math.min(Math.max(Math.round(r.top + r.height / 2), 6), document.documentElement.clientHeight - 6)
      };
    })())`));

    console.log('\n悬浮球交互:');
    check(ballUi.icon >= 32, '球面是应用图标（不是「译」字）', ballUi.icon);
    check(ballUi.label === 'none', '图标可用时「译」字不再显示', ballUi.label);
    check(ballUi.kill === '0', '没悬停时叉号不出现', ballUi.kill);
    check(ballUi.disc === 'rgb(255, 255, 255)' && ballUi.discW >= 36,
      '图标外面垫了一圈页面背景色的托盘', { disc: ballUi.disc, discW: ballUi.discW });
    check(ballUi.done && ballUi.tick === '1', '已翻译状态右下角有勾选 tag', { done: ballUi.done, tick: ballUi.tick });

    await tab.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: ballUi.x, y: ballUi.y, button: 'none' });
    await sleep(350);
    const hovered = await evalInPage(`getComputedStyle(document.querySelector('.lling-ball').shadowRoot.querySelector('.kill')).opacity`);
    check(hovered === '1', '鼠标指上去左下角冒出叉号', hovered);

    const killGeom = JSON.parse(await evalInPage(`(() => {
      const root = document.querySelector('.lling-ball').shadowRoot;
      const ball = root.querySelector('.ball').getBoundingClientRect();
      const k = root.querySelector('.kill');
      const kr = k.getBoundingClientRect();
      const cs = getComputedStyle(k);
      return JSON.stringify({
        w: Math.round(kr.width),
        bg: cs.backgroundColor,
        radius: cs.borderTopLeftRadius,
        leftOut: Math.round(ball.left - kr.left),
        bottomOut: Math.round(kr.bottom - ball.bottom)
      });
    })()`));
    check(killGeom.w >= 12 && killGeom.bg !== 'rgba(0, 0, 0, 0)' && killGeom.leftOut >= 1 && killGeom.bottomOut >= 5,
      '叉号是带底色的独立圆钮，挂在球左下角外、不压图标', killGeom);

    const killAt = JSON.parse(await evalInPage(`(() => {
      const k = document.querySelector('.lling-ball').shadowRoot.querySelector('.kill');
      const r = k.getBoundingClientRect();
      return JSON.stringify({ x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) });
    })()`));
    await tab.send('Input.dispatchMouseEvent', { type: 'mousePressed', x: killAt.x, y: killAt.y, button: 'left', clickCount: 1 });
    await tab.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: killAt.x, y: killAt.y, button: 'left', clickCount: 1 });
    await sleep(700);

    const collapsed = JSON.parse(await evalInPage(`JSON.stringify((() => {
      const ui = document.querySelector('.lling-ui:not(.lling-ball)');
      const card = ui && ui.shadowRoot ? ui.shadowRoot.querySelector('.card') : null;
      return {
        display: getComputedStyle(document.querySelector('.lling-ball')).display,
        tr: document.querySelectorAll('.lling-tr').length,
        hint: card && !card.hidden ? card.querySelector('.body').textContent : ''
      };
    })())`));
    const prefAfter = await evalInBackground(`chrome.storage.local.get('config').then(s => String(s.config.floatingBall))`);

    check(collapsed.display === 'none' && prefAfter === 'false', '点叉号收起球，偏好写回 false',
      { display: collapsed.display, floatingBall: prefAfter });
    check(collapsed.tr >= 3, '收起球不影响已经翻出来的译文', collapsed.tr);
    check(collapsed.hint.includes('悬浮球已隐藏'), '收起时给一句恢复提示', collapsed.hint);

    // 弹窗开关写的是同一个字段，页面靠 storage 变化把球拉回来
    await evalInBackground(`chrome.storage.local.get('config').then(s => chrome.storage.local.set({config:{...s.config, floatingBall:true}})).then(() => 'ok')`);
    await sleep(500);
    const revived = await evalInPage(`getComputedStyle(document.querySelector('.lling-ball')).display`);
    check(revived !== 'none', '重新打开开关后球回到页面', revived);

    // 拖动：按在球上拖到中间松手，验证「无论拖到哪都吸到最近的边且整颗可见」
    const grab = async () => JSON.parse(await evalInPage(`(() => {
      const r = document.querySelector('.lling-ball').getBoundingClientRect();
      const w = document.documentElement.clientWidth;
      const h = document.documentElement.clientHeight;
      return JSON.stringify({
        x: Math.min(Math.round(r.left + r.width / 2), w - 6),
        y: Math.min(Math.max(Math.round(r.top + r.height / 2), 6), h - 6)
      });
    })()`));
    const dragTo = async (toX, toY) => {
      const from = await grab();
      await tab.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: from.x, y: from.y, button: 'none' });
      await sleep(200);
      await tab.send('Input.dispatchMouseEvent', { type: 'mousePressed', x: from.x, y: from.y, button: 'left', buttons: 1, clickCount: 1 });
      for (const [x, y] of [[from.x + (toX - from.x) / 3, from.y + (toY - from.y) / 3], [toX, toY]]) {
        await tab.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: Math.round(x), y: Math.round(y), button: 'left', buttons: 1 });
        await sleep(60);
      }
      await tab.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: toX, y: toY, button: 'left', buttons: 0, clickCount: 1 });
      await sleep(400);
      return JSON.parse(await evalInPage(`JSON.stringify((() => {
        const host = document.querySelector('.lling-ball');
        const r = host.getBoundingClientRect();
        const w = document.documentElement.clientWidth;
        return {
          display: getComputedStyle(host).display,
          left: Math.round(r.left),
          top: Math.round(r.top),
          w: Math.round(r.width),
          viewW: w
        };
      })())`));
    };

    const toLeft = await dragTo(8, 400);
    check(toLeft.display !== 'none' && toLeft.left === 2 && toLeft.w === 27,
      '拖到页面中间偏左松手，吸到左边且图标完整', toLeft);

    const toRight = await dragTo(700, 500);
    check(toRight.display !== 'none' && Math.abs(toRight.left + toRight.w - (toRight.viewW - 2)) <= 1,
      '拖到页面中间偏右松手，吸到右边且图标完整', toRight);

    await tab.send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Escape', code: 'Escape', windowsVirtualKeyCode: 27 });
    await tab.send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Escape', code: 'Escape', windowsVirtualKeyCode: 27 });
    await tab.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 10, y: 10, button: 'none' });
    await sleep(200);

    const rowBefore = JSON.parse(before).rowH;
    check(info.rowTrLinks === 0, '横排标题里没有复制出第二份链接', info.rowTrLinks);
    check(Math.abs(info.rowH - rowBefore) <= 2, '横排标题高度没变', { before: rowBefore, after: info.rowH });

    const sample = data.segments.find((segment) => /<[ace]\d+>/.test(segment));
    console.log('\n发给模型的段落（前 180 字）:', sample ? sample.slice(0, 180) + '…' : '（无）');

    // 「只看译文」：原文藏掉后，段落里的 <code> 也必须跟着藏，否则会剩一行裸代码挂在译文上方
    await evalInBackground(`chrome.tabs.sendMessage(${tabId},{type:'translate.mode',mode:'replace',mark:false}).then(r => JSON.stringify(r))`);
    await sleep(400);

    const replace = JSON.parse(await evalInPage(`JSON.stringify((() => {
      const p = document.getElementById('rich');
      const origin = [...p.querySelectorAll('code')].filter((c) => !c.closest('.lling-tr'));
      // display:none 的祖先不会改子元素的 computed display，只能按盒子尺寸判断
      const shown = origin.filter((c) => c.getBoundingClientRect().height > 0);
      return {
        originCode: origin.length,
        shownCode: shown.length,
        shownText: shown.map((c) => c.textContent).join(' '),
        visible: p.innerText.replace(/[ \\n\\t]+/g, ' ').trim().slice(0, 40)
      };
    })())`));

    console.log('\n只看译文:');
    check(replace.originCode === 5, '段落里有 5 个原文代码元素', replace.originCode);
    check(replace.shownCode === 0, '原文代码全部藏起来（不再裸在译文上方）', replace.shownText);
    check(!replace.visible.startsWith('lang.latin'), '译文上方没有残留代码行', replace.visible);

    const shotReplace = await tab.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true });
    fs.writeFileSync('extension/test/shot-markup-replace.png', Buffer.from(shotReplace.data, 'base64'));

    await evalInBackground(`chrome.tabs.sendMessage(${tabId},{type:'translate.mode',mode:'bilingual',mark:false}).then(r => JSON.stringify(r))`);
    await sleep(300);

    const shot = await tab.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true });
    const shotPath = 'extension/test/shot-markup.png';
    fs.writeFileSync(shotPath, Buffer.from(shot.data, 'base64'));
    console.log('\n截图:', shotPath, '/ shot-markup-replace.png');

    await evalInBackground(`chrome.tabs.sendMessage(${tabId},{type:'translate.restore'}).then(r => JSON.stringify(r))`);
    await sleep(500);

    const after = await evalInPage(`JSON.stringify({rich: document.getElementById('rich').innerHTML, plain: document.getElementById('plain').innerHTML})`);
    const leftovers = await evalInPage(`document.querySelectorAll('.lling-tr, font.lling-src, span.lling-orig, [data-lling-state]').length`);
    const origin = JSON.parse(before);

    console.log('\n还原检查:');
    check(after === JSON.stringify({ rich: origin.rich, plain: origin.plain }), '还原后 innerHTML 与原文一致');
    check(leftovers === 0, '没留下包裹节点', leftovers);

    // 球位存成视口外的脏数据：夹回来时整颗留在视口里，而不是半隐
    await evalInBackground(`chrome.storage.local.set({ballPos:{left:-9999, top:-9999}}).then(() => 'ok')`);
    await tab.send('Page.reload', { ignoreCache: true });
    await sleep(2200);

    const ball = JSON.parse(await evalInPage(`JSON.stringify((() => {
      const host = document.querySelector('.lling-ball');
      if (!host) return { found: false };
      const r = host.getBoundingClientRect();
      const k = host.shadowRoot.querySelector('.kill').getBoundingClientRect();
      return {
        found: true,
        left: Math.round(r.left),
        top: Math.round(r.top),
        w: Math.round(r.width),
        kill: { x: Math.round(k.left), y: Math.round(k.top) }
      };
    })())`));

    console.log('\n悬浮球贴边:');
    check(ball.found && ball.left >= 0 && ball.top >= 0 && ball.w === 27,
      '越界球位被夹回视口内，整颗可见', ball);
    check(ball.kill.x >= 0 && ball.kill.y >= 0, '贴左边时叉号翻到球右侧，仍然点得到', ball.kill);

    tab.close();
    background.close();
  } finally {
    cleanup();
    server.close();
  }

  console.log(failures === 0 ? '\nPASS' : `\nFAIL（${failures} 项）`);
  process.exit(failures === 0 ? 0 : 1);
}

main().catch((error) => {
  console.error('FAIL', error.message);
  process.exit(1);
});
