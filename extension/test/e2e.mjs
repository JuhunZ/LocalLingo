// 用 CDP 驱动无头 Chrome：加载扩展、写入配置、触发整页翻译、比对布局、截图。
// 重点验证「不破坏原样式」：容器宽度不变、flex/grid 里不塞译文、pre/button 不动。
//
// 跑法见同目录 README。依赖 Node 22 的全局 WebSocket。

const CHROME_PORT = process.env.CDP_PORT || 9222;
const PAGE_HOST = process.env.PAGE_HOST || '127.0.0.1:8765';
const TOKEN = process.env.LLING_TOKEN || '';
const TARGET = process.env.LLING_TARGET || 'zh';
const EXPECTED = Number(process.env.EXPECTED || 18);
const SHOT = process.env.SHOT_PATH || 'extension/test/shot-bilingual.png';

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

async function targets() {
  const response = await fetch(`http://127.0.0.1:${CHROME_PORT}/json/list`);
  return response.json();
}

async function waitFor(fn, timeoutMs, label) {
  const started = Date.now();
  while (Date.now() - started < timeoutMs) {
    const value = await fn();
    if (value) return value;
    await sleep(400);
  }
  throw new Error(`超时：${label}`);
}

// MV3 的 service worker 空闲 30 秒会被回收，目标就不在列表里了。
async function ensureWorker() {
  const find = async () => {
    const list = await targets();
    const workers = list.filter((t) => t.type === 'service_worker');
    // 指定了扩展 id 就只认它：Chrome 自带的几个组件扩展也有 background.js，
    // 没起来时按文件名兜底会连到别人的 SW 上（表现是 chrome.storage 不存在）
    if (process.env.EXT_ID) return workers.find((t) => t.url.includes(process.env.EXT_ID)) || null;
    return workers.find((t) => t.url.includes('background.js')) || null;
  };

  const existing = await find();
  if (existing) return existing;

  const extId = process.env.EXT_ID;
  if (!extId) throw new Error('需要 EXT_ID 环境变量（chrome://extensions 里那个扩展 id）');

  const version = await (await fetch(`http://127.0.0.1:${CHROME_PORT}/json/version`)).json();
  const browser = await connect(version.webSocketDebuggerUrl);
  await browser.send('Target.createTarget', { url: `chrome-extension://${extId}/src/popup.html` });
  browser.close();

  return await waitFor(find, 15000, 'service worker 唤醒');
}

const LAYOUT_EXPR = `JSON.stringify([...document.querySelectorAll('.repohead,.reponame,.flexrow,.grid,.inline-cards,table,blockquote,.statrow,.statrow2,.tmp-built,.starsfloat')].map(el => ({
  sel: el.className || el.tagName.toLowerCase(),
  w: Math.round(el.getBoundingClientRect().width * 10) / 10,
  h: Math.round(el.getBoundingClientRect().height)
})))`;

async function main() {
  const workerTarget = await ensureWorker();
  const background = await connect(workerTarget.webSocketDebuggerUrl);
  await background.send('Runtime.enable');

  const evalInBackground = async (expression) => {
    const result = await background.send('Runtime.evaluate', {
      expression,
      awaitPromise: true,
      returnByValue: true
    });
    if (result.exceptionDetails) throw new Error('后台执行失败: ' + JSON.stringify(result.exceptionDetails));
    return result.result.value;
  };

  await evalInBackground(`chrome.storage.local.set({config:${JSON.stringify({
    port: Number(process.env.LLING_PORT || 5180),
    token: TOKEN,
    source: 'auto',
    target: TARGET,
    autoTranslate: false,
    mode: 'bilingual',
    mark: false
  })}}).then(() => 'ok')`);

  const page = await waitFor(async () => {
    const now = await targets();
    return now.find((t) => t.type === 'page' && t.url.includes(PAGE_HOST));
  }, 15000, '页面 target');

  const tab = await connect(page.webSocketDebuggerUrl);
  await tab.send('Page.enable');
  await tab.send('Runtime.enable');
  await tab.send('Emulation.setDeviceMetricsOverride', {
    width: 900,
    height: 1200,
    deviceScaleFactor: 1,
    mobile: false
  });

  // 扩展是在页面已经打开之后才装上的，重新载入一次才会注入 content script
  await tab.send('Page.reload', { ignoreCache: true });
  await sleep(1500);

  const evalInPage = async (expression) => {
    const result = await tab.send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
    if (result.exceptionDetails) throw new Error('页面执行失败: ' + JSON.stringify(result.exceptionDetails));
    return result.result.value;
  };

  const layoutBefore = JSON.parse(await evalInPage(LAYOUT_EXPR));
  const heightBefore = await evalInPage('document.body.scrollHeight');
  console.log('翻译前:', JSON.stringify(layoutBefore));

  await tab.send('Page.bringToFront');
  await sleep(300);

  const tabId = await waitFor(async () => {
    const value = await evalInBackground(
      `chrome.tabs.query({active:true,currentWindow:true}).then(ts => ts[0] ? String(ts[0].id) : '')`
    );
    return value || null;
  }, 15000, '标签页 id');

  await waitFor(async () => {
    const value = await evalInBackground(
      `chrome.tabs.sendMessage(${tabId},{type:'ping'}).then(r => JSON.stringify(r)).catch(e => 'ERR:' + e.message)`
    );
    return value && value.includes('"ok":true') ? value : null;
  }, 20000, 'content script 响应 ping');

  await evalInBackground(`chrome.tabs.sendMessage(${tabId},{type:'translate.start'}).then(r => JSON.stringify(r))`);

  const count = await waitFor(async () => {
    const value = await evalInPage('document.querySelectorAll(".lling-tr").length');
    return value >= EXPECTED ? value : null;
  }, 180000, `译文达到 ${EXPECTED} 条`);
  console.log('译文条数:', count);

  await sleep(2000);

  const layoutAfter = JSON.parse(await evalInPage(LAYOUT_EXPR));
  console.log('翻译后:', JSON.stringify(layoutAfter));

  const widthDeltas = layoutBefore.map((before, i) => ({
    sel: before.sel,
    dw: Math.round((layoutAfter[i].w - before.w) * 10) / 10,
    dh: layoutAfter[i].h - before.h
  }));
  console.log('尺寸变化:', JSON.stringify(widthDeltas));

  const diagnostics = JSON.parse(await evalInPage(`JSON.stringify({
    tr: document.querySelectorAll('.lling-tr').length,
    src: document.querySelectorAll('font.lling-src').length,
    srcDisplay: getComputedStyle(document.querySelector('font.lling-src')).display,
    trInFlexOrGrid: document.querySelectorAll('.flexrow > .lling-tr, .grid > .lling-tr').length,
    trInPreOrButton: document.querySelectorAll('pre .lling-tr, button .lling-tr').length,
    chipTranslations: [...document.querySelectorAll('.chip')].map(c => c.querySelectorAll('.lling-tr').length),
    statrowTr: document.querySelectorAll('.statrow .lling-tr').length,
    statrowBlockTr: [...document.querySelectorAll('.statrow .lling-tr')].filter(n => n.dataset.inline !== '1').length,
    statrowText: (document.querySelector('.statrow') || {}).innerText || '',
    titleInline: [...document.querySelectorAll('.reponame .lling-tr')].map(n => n.dataset.inline === '1' ? 'inline' : 'block'),
    colboxTr: document.querySelectorAll('.colbox .lling-tr').length,
    tmpBuiltBlock: [...document.querySelectorAll('.tmp-built .lling-tr')].filter(n => n.dataset.inline !== '1').length,
    tmpBuiltTr: document.querySelectorAll('.tmp-built .lling-tr').length,
    tmpBuiltText: (document.querySelector('.tmp-built') || {}).innerText || '',
    tmpBuiltOrder: [...(document.querySelector('.tmp-built') || { children: [] }).children]
      .map(n => n.classList.contains('lling-tr') ? 'TR' : n.tagName.toLowerCase()).join('>'),
    listStructure: [...document.querySelectorAll('ul > li')].map(li => [...li.children]
      .map(n => n.tagName.toLowerCase() + (n.classList.contains('lling-tr') ? ':TR' : ''))
      .join('>')),
    sample: [...document.querySelectorAll('.lling-tr')].slice(0, 5).map(n => n.textContent.trim().slice(0, 26)),
    untouched: [...document.querySelectorAll('pre, button')].map(el => el.textContent.trim().slice(0, 24)),
    readme: (() => {
      const bar = document.querySelector('.readmebar');
      if (!bar) return { found: false };
      const link = bar.querySelector('.readmelink');
      const icon = bar.querySelector('.bookicon');
      const tr = bar.querySelector('.lling-tr');
      const g = (el) => el ? { t: Math.round(el.getBoundingClientRect().top), h: Math.round(el.getBoundingClientRect().height) } : null;
      return {
        found: true,
        inLink: !!(tr && link.contains(tr)),
        sameLine: icon && tr ? Math.abs(icon.getBoundingClientRect().top - tr.getBoundingClientRect().top) < 6 : null,
        barHeight: g(bar) ? g(bar).h : null
      };
    })(),
    insights: [...document.querySelectorAll('.insightitem')].map((el) => {
      const icon = el.querySelector('svg');
      const tr = el.querySelector('.lling-tr');
      return {
        inline: tr ? tr.dataset.inline === '1' : null,
        sameLine: icon && tr ? Math.abs(icon.getBoundingClientRect().top - tr.getBoundingClientRect().top) < 6 : null,
        height: Math.round(el.getBoundingClientRect().height)
      };
    }),
    mdLinkEnd: (() => {
      const p = document.querySelector('.mdpara2');
      if (!p) return { found: false };
      const tr = p.querySelector('.lling-tr');
      return {
        found: true,
        trParent: tr ? tr.parentElement.tagName.toLowerCase() : null,
        trInsideLink: !!p.querySelector('.commitlink .lling-tr'),
        trLinks: p.querySelectorAll('.lling-tr a[href]').length,
        extraCount: document.querySelectorAll('.lling-extra').length,
        allText: p.innerText.replace(/\\n/g, ' / ')
      };
    })(),
    mdLink: (() => {
      const a = document.querySelector('.mdlink');
      const tr = document.querySelector('.mdpara .lling-tr');
      if (!a) return { found: false };
      const r = a.getBoundingClientRect();
      const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
      return {
        found: true,
        trParent: tr ? tr.parentElement.tagName.toLowerCase() : null,
        hitChain: hit ? [hit.tagName.toLowerCase(), (hit.closest('a') ? 'inA' : 'notInA')] : null,
        linkVisible: r.width > 0 && r.height > 0
      };
    })()
  })`));

  console.log('诊断:', JSON.stringify(diagnostics, null, 1));

  const shot = await tab.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true });
  const fs = await import('node:fs');
  fs.writeFileSync(SHOT, Buffer.from(shot.data, 'base64'));
  console.log('截图:', SHOT);

  await evalInBackground(`chrome.tabs.sendMessage(${tabId},{type:'translate.mode',mode:'replace',mark:false}).then(r => JSON.stringify(r))`);
  await sleep(500);
  const heightReplace = await evalInPage('document.body.scrollHeight');
  const hidden = await evalInPage('getComputedStyle(document.querySelector("font.lling-src")).display');
  console.log(`只看译文: 高度 ${heightBefore} -> ${heightReplace}, .lling-src display=${hidden}`);

  const layoutReplace = JSON.parse(await evalInPage(LAYOUT_EXPR));
  const wrapCheck = layoutBefore.map((before, i) => ({
    sel: before.sel,
    dh: layoutReplace[i].h - before.h
  })).filter((item) => ['statrow', 'statrow2', 'repohead', 'flexrow', 'tmp-built', 'starsfloat'].includes(item.sel));
  console.log('只看译文下的行高变化:', JSON.stringify(wrapCheck));

  // 句中链接要等一次「单独翻译链接文字」的异步补全，给它 15 秒
  let midLink = 0;
  for (let i = 0; i < 30; i++) {
    midLink = await evalInPage(`document.querySelectorAll('.mdpara .lling-tr a[href]').length`);
    if (midLink > 0) break;
    await new Promise((r) => setTimeout(r, 500));
  }
  console.log('句中链接数量:', midLink);

  const mdLinkReplace = JSON.parse(await evalInPage(`JSON.stringify((() => {
    const tr = document.querySelector('.mdpara .lling-tr');
    if (!tr) return { found: false };
    const link = tr.querySelector('a[href]');
    const original = document.querySelector('.mdlink');
    const rect = link ? link.getBoundingClientRect() : null;
    const hit = rect && rect.width > 0 ? document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2) : null;
    return {
      found: true,
      trLink: !!link,
      trLinkText: link ? link.textContent : null,
      hitInA: hit ? !!hit.closest('a') : false,
      originalLinkWidth: original ? Math.round(original.getBoundingClientRect().width) : 0
    };
  })())`));
  console.log('只看译文下的链接:', JSON.stringify(mdLinkReplace));

  if (mdLinkReplace.found && !(mdLinkReplace.trLink && mdLinkReplace.hitInA)) {
    console.error('E2E: FAIL 只看译文模式下链接消失了 ->', JSON.stringify(mdLinkReplace));
    process.exit(1);
  }

  const shot2 = await tab.send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true });
  fs.writeFileSync(SHOT.replace('.png', '-replace.png'), Buffer.from(shot2.data, 'base64'));

  await evalInBackground(`chrome.tabs.sendMessage(${tabId},{type:'translate.restore'}).then(r => JSON.stringify(r))`);
  await sleep(500);

  const leftovers = await evalInPage(`JSON.stringify({
    tr: document.querySelectorAll('.lling-tr').length,
    src: document.querySelectorAll('font.lling-src').length,
    state: document.querySelectorAll('[data-lling-state]').length,
    cls: document.documentElement.className,
    height: document.body.scrollHeight
  })`);
  console.log('还原后:', leftovers, '（原始高度', heightBefore, '）');

  tab.close();
  background.close();

  // 宽度只在「块级容器」上必须不变。.reponame / .tmp-built 是收缩适应（shrink-to-fit）
  // 的 flex 行 / inline-block，行内译文把它们加宽是正常结果——那正说明文字没换行
  const contentSized = new Set(['reponame', 'tmp-built', 'starsfloat']);
  const brokenWidths = widthDeltas.filter((item) => Math.abs(item.dw) > 1.5 && !contentSized.has(item.sel));
  if (brokenWidths.length) {
    console.error('E2E: FAIL 容器宽度变了 ->', JSON.stringify(brokenWidths));
    process.exit(1);
  }
  if (diagnostics.trInFlexOrGrid > 0) {
    console.error('E2E: FAIL flex/grid 容器里被塞进了译文');
    process.exit(1);
  }
  if (diagnostics.trInPreOrButton > 0) {
    console.error('E2E: FAIL pre/button 被翻译了');
    process.exit(1);
  }

  // GitHub 那种「一行几个控件」的 flex 行：译文必须留在行内，行高不能变
  const statrow = widthDeltas.find((item) => item.sel === 'statrow');
  if (diagnostics.statrowBlockTr > 0) {
    console.error('E2E: FAIL 横排 flex 行里出现了块级译文 ->', diagnostics.statrowText);
    process.exit(1);
  }
  if (statrow && statrow.dh !== 0) {
    console.error(`E2E: FAIL 横排 flex 行高度变了 ${statrow.dh}px`);
    process.exit(1);
  }

  // 标题（图标 + 横排 repo 名）不能被撑成两行
  const repohead = widthDeltas.find((item) => item.sel === 'repohead');
  const reponame = widthDeltas.find((item) => item.sel === 'reponame');
  if (repohead && repohead.dh !== 0) {
    console.error(`E2E: FAIL 仓库头部高度变了 ${repohead.dh}px（标题换行 / 图标被挤下去）`);
    process.exit(1);
  }
  if (reponame && reponame.dh !== 0) {
    console.error(`E2E: FAIL 标题本身高度变了 ${reponame.dh}px`);
    process.exit(1);
  }
  if (diagnostics.titleInline.some((display) => display !== 'inline')) {
    console.error('E2E: FAIL 标题里的译文不是行内 ->', JSON.stringify(diagnostics.titleInline));
    process.exit(1);
  }

  // 纵向 flex 容器里的段落必须照常翻
  if (diagnostics.colboxTr === 0) {
    console.error('E2E: FAIL 纵向 flex 容器里的段落没翻');
    process.exit(1);
  }

  // 「Built by + 头像」两种合格结果：裹着头像拆成两段（由 ●●●● 构成），或整段跳过。
  // 不接受的是：块级译文、或者拆成其它数量。
  if (diagnostics.tmpBuiltBlock > 0 || ![0, 2].includes(diagnostics.tmpBuiltTr)) {
    console.error('E2E: FAIL Built by 那段处理不对 ->', JSON.stringify({
      tr: diagnostics.tmpBuiltTr, block: diagnostics.tmpBuiltBlock, text: diagnostics.tmpBuiltText
    }));
    process.exit(1);
  }
  console.log('Built by 一行:', JSON.stringify({ tr: diagnostics.tmpBuiltTr, order: diagnostics.tmpBuiltOrder, text: diagnostics.tmpBuiltText }));

  // 段落里的链接：译文不能被塞进 <a> 里，链接中心点必须还能命中 <a>
  if (diagnostics.mdLink && diagnostics.mdLink.found) {
    if (diagnostics.mdLink.trParent !== 'p') {
      console.error('E2E: FAIL 段落的译文被插进了', diagnostics.mdLink.trParent, '（应为 p）');
      process.exit(1);
    }
    if (!diagnostics.mdLink.linkVisible || diagnostics.mdLink.hitChain && diagnostics.mdLink.hitChain[1] !== 'inA') {
      console.error('E2E: FAIL 链接点不动 ->', JSON.stringify(diagnostics.mdLink));
      process.exit(1);
    }
  }

  // 段落以链接结尾时：译文必须在 <p> 里，不能钻进 <a>；括注也不能带中文
  // 侧栏统计项：图标与译文必须同行
  for (const item of diagnostics.insights || []) {
    if (item.inline !== true || item.sameLine === false) {
      console.error('E2E: FAIL 统计项图标与译文分行 ->', JSON.stringify(item));
      process.exit(1);
    }
  }

  if (diagnostics.readme && diagnostics.readme.found) {
    if (!diagnostics.readme.inLink) {
      console.error('E2E: FAIL Readme 的译文没在链接里');
      process.exit(1);
    }
    if (diagnostics.readme.sameLine === false) {
      console.error('E2E: FAIL Readme 图标与译文分行了');
      process.exit(1);
    }
    console.log('Readme 行:', JSON.stringify(diagnostics.readme));
  }

  if (diagnostics.mdLinkEnd && diagnostics.mdLinkEnd.found) {
    // 整段就是一条链接时，译文就该在链接内部（这样才可点、也不另起一行）
    if (!diagnostics.mdLinkEnd.trInsideLink) {
      console.error('E2E: FAIL 整段是链接时译文没进链接 ->', JSON.stringify(diagnostics.mdLinkEnd));
      process.exit(1);
    }
    if (diagnostics.mdLinkEnd.extraCount > 0) {
      console.error('E2E: FAIL 还在用括注塞链接');
      process.exit(1);
    }
    // 两种合格形态：译文本身在链接内部，或译文里包了一条链接
    if (!diagnostics.mdLinkEnd.trInsideLink && diagnostics.mdLinkEnd.trLinks === 0) {
      console.error('E2E: FAIL 整段是链接的译文没变成超链接 ->', JSON.stringify(diagnostics.mdLinkEnd));
      process.exit(1);
    }
    console.log('段落末尾链接:', JSON.stringify(diagnostics.mdLinkEnd));
  }

  const wrapped = wrapCheck.filter((item) => item.dh !== 0);
  if (wrapped.length) {
    console.error('E2E: FAIL 只看译文下有行换行了 ->', JSON.stringify(wrapped));
    process.exit(1);
  }

  console.log('E2E: PASS');
}

main().catch((error) => {
  console.error('E2E: FAIL', error.message);
  process.exit(1);
});
