// LocalLingo 扩展的 service worker：配置、请求队列、缓存、探活、右键菜单。
// 所有对 http://127.0.0.1 的 fetch 都放在这里——SW 的 Origin 是 chrome-extension://，
// 有 host_permissions 就不做 CORS 检查；放在 content script 里会被当成页面 Origin。

const DEFAULTS = {
  port: 5180,
  token: '',
  source: 'auto',
  target: 'global',  // global = 跟随 LocalLingo 里的全局目标语言
  domain: 'global',  // global = 跟随 LocalLingo 里当前的翻译领域
  autoTranslate: false,
  mode: 'bilingual', // bilingual | replace
  mark: false,       // 译文左侧绿杠（会改变缩进，默认关）
  floatingBall: false, // 页面右下角悬浮球，点击切换译文/原文
  cacheEnabled: true   // 译文缓存
};

const MAX_BATCH_SEGMENTS = 8;
const MAX_BATCH_CHARS = 1200;
const CACHE_LIMIT = 4000;
const BADGE_BG = '#2ED47A';

// ============ 配置 ============

async function getConfig() {
  const stored = await chrome.storage.local.get('config');
  return { ...DEFAULTS, ...(stored.config || {}) };
}

async function setConfig(patch) {
  const cfg = { ...(await getConfig()), ...patch };
  await chrome.storage.local.set({ config: cfg });
  return cfg;
}

function baseUrl(cfg) {
  return `http://127.0.0.1:${cfg.port}`;
}

// ============ HTTP ============

async function api(cfg, path, body, signal) {
  let response;
  try {
    response = await fetch(baseUrl(cfg) + path, {
      method: body === undefined ? 'GET' : 'POST',
      headers: {
        'content-type': 'application/json',
        'X-LocalLingo-Token': cfg.token
      },
      body: body === undefined ? undefined : JSON.stringify(body),
      signal
    });
  } catch (e) {
    if (e.name === 'AbortError') throw e;
    const err = new Error('连不上 LocalLingo，确认程序在运行、端口和设置里一致');
    err.offline = true;
    throw err;
  }

  const raw = await response.text();
  let data = null;
  if (raw) {
    try {
      data = JSON.parse(raw);
    } catch {
      data = null;
    }
  }

  if (!response.ok) {
    const err = new Error((data && data.error) || `接口返回 ${response.status}`);
    err.status = response.status;
    err.hint = data && data.hint;
    throw err;
  }

  return data;
}

async function health() {
  const cfg = await getConfig();
  if (!cfg.token) return { ok: false, reason: 'no-token' };

  try {
    const info = await api(cfg, '/v1/health');
    return { ok: true, info, port: cfg.port };
  } catch (e) {
    if (e.status === 401) return { ok: false, reason: 'bad-token', message: e.message };
    if (e.offline) return { ok: false, reason: 'offline', message: e.message };
    return { ok: false, reason: 'error', message: e.message };
  }
}

// 「跟随全局」：目标语言和翻译领域都取 LocalLingo 设置里的值，health 里带着它们。
// 缓存 10 秒：本地 GET 很便宜，而领域是「切了就想立刻见效」的东西，
// 缓存太久会出现「应用里换了领域、扩展还在用旧的」。
const GLOBAL_TTL = 10000;
let globalInfo = { at: 0, source: 'auto', target: 'zh', domain: '' };

async function fetchGlobal(cfg) {
  const now = Date.now();
  if (now - globalInfo.at <= GLOBAL_TTL) return globalInfo;

  try {
    const info = await api(cfg, '/v1/health');
    globalInfo = {
      at: now,
      source: (info && info.source) || 'auto',
      target: (info && info.target) || 'zh',
      domain: (info && info.domain) || ''
    };
  } catch {
    // 程序没起来的话，后面的翻译请求自然会报错，这里先给个兜底
    globalInfo = { at: now, source: 'auto', target: 'zh', domain: '' };
  }

  return globalInfo;
}

// 语言和领域一起解析：扩展里选「跟随全局」的那一项取 LocalLingo 的设置，
// 选具体值的直接用它自己。领域最终一定会带一个 id 过去，缓存键才对得上。
async function resolveTargets(cfg) {
  const global = await fetchGlobal(cfg);

  const target = cfg.target === 'global' ? (global.target || 'zh') : cfg.target;
  const source = cfg.source === 'global' ? (global.source || 'auto') : cfg.source;
  const domain = cfg.domain === 'global' ? (global.domain || '') : cfg.domain;

  return { source, target, domain };
}

// ============ 请求队列（整页翻译一次几十批，串起来发，不打满本机推理） ============

let chain = Promise.resolve();

function enqueue(task) {
  const run = chain.then(task, task);
  chain = run.catch(() => {});
  return run;
}

const controllers = new Set();

function cancelAll() {
  for (const controller of controllers) controller.abort();
  controllers.clear();
}

// ============ 翻译缓存 ============

const cache = new Map();
let cacheDirty = false;
let cacheTimer = null;

function hash(text) {
  let h = 0x811c9dc5;
  for (let i = 0; i < text.length; i++) {
    h ^= text.charCodeAt(i);
    h = Math.imul(h, 0x01000193);
  }
  return (h >>> 0).toString(36);
}

async function loadCache() {
  const stored = await chrome.storage.local.get('cache');
  for (const [key, entry] of Object.entries(stored.cache || {})) {
    if (entry && typeof entry.v === 'string') cache.set(key, entry.v);
  }
}

function scheduleCacheFlush() {
  if (!cacheDirty || cacheTimer) return;
  cacheTimer = setTimeout(flushCache, 3000);
}

async function flushCache() {
  cacheTimer = null;
  if (!cacheDirty) return;
  cacheDirty = false;

  const entries = [...cache.entries()].slice(-CACHE_LIMIT);
  const payload = {};
  for (const [key, value] of entries) payload[key] = { v: value, t: Date.now() };

  try {
    await chrome.storage.local.set({ cache: payload });
  } catch {
    // 配额满了就算了，下次重新攒
  }
}

// ============ 翻译 ============

function chunkPending(items) {
  const chunks = [];
  let current = [];
  let chars = 0;

  for (const item of items) {
    const size = item.text.length;
    if (current.length > 0 && (current.length >= MAX_BATCH_SEGMENTS || chars + size > MAX_BATCH_CHARS)) {
      chunks.push(current);
      current = [];
      chars = 0;
    }
    current.push(item);
    chars += size;
  }

  if (current.length) chunks.push(current);
  return chunks;
}

async function translateBatch(segments, cfg) {
  const output = new Array(segments.length).fill('');
  const misses = [];
  const useCache = cfg.cacheEnabled !== false;

  segments.forEach((text, index) => {
    // 缓存键带领域：同一段文字在不同领域下译出来不一样，不能串
    const key = hash(cfg.domain + '|' + cfg.target + '|' + text);
    if (useCache && cache.has(key)) output[index] = cache.get(key);
    else misses.push({ index, key, text });
  });

  if (misses.length === 0) return { translations: output, cached: segments.length };

  for (const chunk of chunkPending(misses)) {
    const controller = new AbortController();
    controllers.add(controller);

    try {
      const data = await enqueue(() =>
        api(cfg, '/v1/translate/batch', {
          segments: chunk.map((item) => item.text),
          source: cfg.source,
          target: cfg.target,
          domain: cfg.domain
        }, controller.signal)
      );

      const translations = (data && data.translations) || [];
      chunk.forEach((item, i) => {
        const text = translations[i];
        if (typeof text === 'string' && text.length > 0) {
          output[item.index] = text;
          if (useCache) {
            cache.set(item.key, text);
            cacheDirty = true;
            if (cache.size > CACHE_LIMIT * 1.5) trimCache();
          }
        }
      });
    } finally {
      controllers.delete(controller);
    }
  }

  scheduleCacheFlush();
  return { translations: output, cached: segments.length - misses.length };
}

// 内存里超了就砍掉最旧的一半，避免长会话无限长
function trimCache() {
  const keep = [...cache.entries()].slice(-Math.floor(CACHE_LIMIT / 2));
  cache.clear();
  for (const [key, value] of keep) cache.set(key, value);
  cacheDirty = true;
  scheduleCacheFlush();
}

// ============ 徽标 ============

async function setBadge(tabId, text) {
  try {
    await chrome.action.setBadgeBackgroundColor({ color: BADGE_BG, tabId });
    await chrome.action.setBadgeText({ text: text || '', tabId });
  } catch {
    // tab 已经关了就忽略
  }
}

// ============ 生命周期 ============

chrome.runtime.onInstalled.addListener(async () => {
  await loadCache();

  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: 'lling-selection',
      title: '用 LocalLingo 翻译选中文本',
      contexts: ['selection']
    });
    chrome.contextMenus.create({
      id: 'lling-page',
      title: '翻译整页（LocalLingo）',
      contexts: ['page']
    });
  });

  const cfg = await getConfig();
  if (!cfg.token) {
    // 装完先开一次 popup，省得用户不知道要先填令牌
    chrome.tabs.create({ url: chrome.runtime.getURL('src/popup.html?welcome=1') });
  }
});

chrome.runtime.onStartup.addListener(() => {
  loadCache();
});

loadCache();

chrome.contextMenus.onClicked.addListener((info, tab) => {
  if (!tab || tab.id === undefined) return;

  if (info.menuItemId === 'lling-selection' && info.selectionText) {
    const text = info.selectionText.trim();
    if (text) sendToTab(tab.id, { type: 'translate.selection', text });
    return;
  }

  if (info.menuItemId === 'lling-page') {
    sendToTab(tab.id, { type: 'translate.toggle' });
  }
});

chrome.commands.onCommand.addListener(async (command) => {
  if (command !== 'translate-page') return;
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (tab && tab.id !== undefined) sendToTab(tab.id, { type: 'translate.toggle' });
});

async function sendToTab(tabId, message) {
  try {
    await chrome.tabs.sendMessage(tabId, message);
  } catch {
    // 安装扩展之前就打开的页面没有 content script，注入一次再发
    try {
      await chrome.scripting.insertCSS({ target: { tabId }, files: ['src/content.css'] });
      await chrome.scripting.executeScript({ target: { tabId }, files: ['src/content.js'] });
      await chrome.tabs.sendMessage(tabId, message);
    } catch {
      await setBadge(tabId, '×');
    }
  }
}

// ============ 消息路由 ============

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  const tabId = sender.tab && sender.tab.id;

  (async () => {
    switch (message.type) {
      case 'config.get':
        return await getConfig();

      case 'config.set': {
        const saved = await setConfig(message.patch || {});
        // 端口 / 令牌 / 领域都可能刚改过，别让「跟随全局」的缓存顶着旧值
        globalInfo = { at: 0, source: globalInfo.source, target: globalInfo.target, domain: globalInfo.domain };
        return saved;
      }

      case 'health':
        return await health();

      case 'translate.batch': {
        const cfg = await getConfig();
        if (!cfg.token) throw Object.assign(new Error('还没有填访问令牌'), { status: 401 });
        const targets = await resolveTargets(cfg);
        return await translateBatch(message.segments || [], { ...cfg, ...targets });
      }

      case 'translate.one': {
        const cfg = await getConfig();
        if (!cfg.token) throw Object.assign(new Error('还没有填访问令牌'), { status: 401 });

        const targets = await resolveTargets(cfg);
        const text = message.text || '';
        const useCache = cfg.cacheEnabled !== false;
        const key = hash(targets.domain + '|' + targets.target + '|' + text);

        if (useCache && cache.has(key)) {
          return { text: cache.get(key), cached: true, target: targets.target };
        }

        const data = await enqueue(() =>
          api(cfg, '/v1/translate', { text, source: targets.source, target: targets.target, domain: targets.domain })
        );

        if (useCache && data && typeof data.text === 'string' && data.text.length > 0) {
          cache.set(key, data.text);
          cacheDirty = true;
          scheduleCacheFlush();
        }

        return data;
      }

      case 'cache.stats':
        return { size: cache.size, limit: CACHE_LIMIT, enabled: (await getConfig()).cacheEnabled !== false };

      case 'cache.clear':
        cache.clear();
        cacheDirty = false;
        await chrome.storage.local.remove('cache').catch(() => {});
        return { ok: true, size: 0 };

      case 'cancel':
        cancelAll();
        return { ok: true };

      case 'badge':
        if (tabId !== undefined) await setBadge(tabId, message.text);
        return { ok: true };

      default:
        return { error: `unknown message: ${message.type}` };
    }
  })().then(
    (result) => sendResponse(result),
    (error) => sendResponse({ error: error.message, status: error.status, hint: error.hint, offline: !!error.offline })
  );

  return true;
});
