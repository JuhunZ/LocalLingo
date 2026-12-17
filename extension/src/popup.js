const LANGS = [
  { code: 'zh', name: '中文' },
  { code: 'en', name: 'English' },
  { code: 'ja', name: '日本語' },
  { code: 'ko', name: '한국어' },
  { code: 'fr', name: 'Français' },
  { code: 'de', name: 'Deutsch' },
  { code: 'es', name: 'Español' },
  { code: 'ru', name: 'Русский' },
  { code: 'pt', name: 'Português' },
  { code: 'it', name: 'Italiano' },
  { code: 'ar', name: 'العربية' },
  { code: 'th', name: 'ไทย' },
  { code: 'vi', name: 'Tiếng Việt' },
  { code: 'tr', name: 'Türkçe' },
  { code: 'id', name: 'Bahasa Indonesia' }
];

const $ = (id) => document.getElementById(id);

let config = null;
let active = false;
let tokenVisible = false;
// 最近一次 health 拿到的领域列表与当前领域，用来渲染下拉
let healthInfo = null;

function sw(message) {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendMessage(message, (response) => {
        void chrome.runtime.lastError;
        resolve(response);
      });
    } catch {
      resolve(undefined);
    }
  });
}

// ===================== 目标标签页 =====================

async function currentTab() {
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  return tab;
}

async function sendToTab(message) {
  const tab = await currentTab();
  if (!tab || tab.id === undefined) return null;

  // popup 被当成普通标签页打开（首次安装的引导页）时没有可操作的网页
  if (!tab.url || tab.url.startsWith('chrome-extension://') || tab.url.startsWith('chrome://')) {
    return { unsupported: true };
  }

  try {
    return await chrome.tabs.sendMessage(tab.id, message);
  } catch {
    try {
      await chrome.scripting.insertCSS({ target: { tabId: tab.id }, files: ['src/content.css'] });
      await chrome.scripting.executeScript({ target: { tabId: tab.id }, files: ['src/content.js'] });
      return await chrome.tabs.sendMessage(tab.id, message);
    } catch {
      return null;
    }
  }
}

// ===================== 状态 =====================

function setStatus(kind, text) {
  const box = $('status');
  box.classList.remove('ok', 'bad');
  if (kind) box.classList.add(kind);
  $('statusText').textContent = text;
  $('statusText').title = text;
}

async function checkHealth() {
  setStatus(null, '检查中…');
  const response = await sw({ type: 'health' });

  if (!response) {
    setStatus('bad', '扩展后台无响应，重开一次扩展');
    updateMainButton();
    return;
  }

  if (response.ok) {
    const info = response.info || {};
    healthInfo = info;
    renderDomains();

    // 状态行只放引擎 / 后端：领域在下面的下拉里已经有了，再塞进去会挤掉模型名
    const engine = info.engine === 'Embedded' ? '内置模型' : '接口';
    const backend = info.backend && info.backend !== 'unknown' ? ` · ${info.backend}` : '';
    setStatus('ok', `${info.model || '模型'} · ${engine}${backend} · :${response.port}`);
  } else if (response.reason === 'no-token') {
    setStatus('bad', '先填下面的访问令牌');
  } else if (response.reason === 'bad-token') {
    setStatus('bad', '令牌不对，回 LocalLingo 设置里重新复制');
  } else if (response.reason === 'offline') {
    setStatus('bad', 'LocalLingo 没在运行（或端口不对）');
  } else {
    setStatus('bad', response.message || '连接失败');
  }

  updateMainButton();
}

async function updateMainButton() {
  const button = $('mainBtn');
  const status = await sendToTab({ type: 'status' });

  if (status && status.unsupported) {
    button.disabled = true;
    button.textContent = '请在网页标签页使用';
    button.classList.remove('stop');
    return;
  }

  active = !!(status && status.active);
  button.disabled = !config || !config.token;
  button.textContent = active ? '还原原文' : '翻译此页';
  button.classList.toggle('stop', active);
}

// ===================== 表单 =====================

function fillLanguages() {
  const select = $('target');
  select.innerHTML = '';

  const follow = document.createElement('option');
  follow.value = 'global';
  follow.textContent = '跟随全局（LocalLingo 里的设置）';
  select.appendChild(follow);

  for (const lang of LANGS) {
    const option = document.createElement('option');
    option.value = lang.code;
    option.textContent = lang.name;
    select.appendChild(option);
  }
}

// ===================== 翻译领域 =====================

function domainName(id) {
  const list = (healthInfo && healthInfo.domains) || [];
  const found = list.find((item) => item.id === id);
  return found ? found.name : '';
}

/**
 * 领域下拉：第一项「跟随全局」，其余来自 LocalLingo 的 /v1/health。
 * 程序没起来的时候只剩「跟随全局」，不会把上次的领域列表留在界面上骗人。
 */
function renderDomains() {
  const select = $('domain');
  if (!select) return;

  const list = (healthInfo && healthInfo.domains) || [];
  const activeId = (healthInfo && healthInfo.domain) || '';
  const activeName = domainName(activeId);

  select.innerHTML = '';

  const follow = document.createElement('option');
  follow.value = 'global';
  follow.textContent = activeName ? `跟随全局（当前：${activeName}）` : '跟随全局';
  select.appendChild(follow);

  for (const item of list) {
    const option = document.createElement('option');
    option.value = item.id;
    option.textContent = item.name;
    select.appendChild(option);
  }

  // 存的领域可能已经在设置里删掉了，那就退回「跟随全局」
  const wanted = config && config.domain ? config.domain : 'global';
  const exists = [...select.options].some((option) => option.value === wanted);
  select.value = exists ? wanted : 'global';
}

function renderFields() {
  $('port').value = config.port;
  $('token').value = config.token || '';
  $('target').value = config.target;
  $('auto').checked = !!config.autoTranslate;
  $('replace').checked = config.mode === 'replace';
  $('mark').checked = !!config.mark;
  $('ball').checked = !!config.floatingBall;
  $('cache').checked = config.cacheEnabled !== false;
  renderDomains();
}

let saveTimer = null;

function patch(patchValue, { rerender = false } = {}) {
  config = { ...config, ...patchValue };

  if (saveTimer) clearTimeout(saveTimer);
  saveTimer = setTimeout(async () => {
    saveTimer = null;
    const saved = await sw({ type: 'config.set', patch: patchValue });
    if (saved) config = saved;
    if (rerender) renderFields();
    await checkHealth();
  }, 260);
}

// ===================== 事件 =====================

$('retry').addEventListener('click', () => checkHealth());

$('toggleToken').addEventListener('click', () => {
  tokenVisible = !tokenVisible;
  $('token').type = tokenVisible ? 'text' : 'password';
  $('toggleToken').textContent = tokenVisible ? '隐藏' : '显示';
});

$('port').addEventListener('change', () => {
  const port = Number($('port').value);
  if (!Number.isFinite(port) || port < 1024 || port > 65535) {
    $('port').value = config.port;
    return;
  }
  patch({ port });
});

$('token').addEventListener('input', () => {
  patch({ token: $('token').value.trim() });
});

$('target').addEventListener('change', () => {
  patch({ target: $('target').value });
  void sendToTab({ type: 'translate.restore' });
  active = false;
  updateMainButton();
});

// 换领域后，页面上已有的译文是旧领域翻的——直接还原，让用户重新翻一遍
$('domain').addEventListener('change', () => {
  patch({ domain: $('domain').value });
  void sendToTab({ type: 'translate.restore' });
  active = false;
  updateMainButton();
});

$('auto').addEventListener('change', () => patch({ autoTranslate: $('auto').checked }));

$('replace').addEventListener('change', () => {
  const mode = $('replace').checked ? 'replace' : 'bilingual';
  patch({ mode });
  void sendToTab({ type: 'translate.mode', mode, mark: $('mark').checked });
});

$('mark').addEventListener('change', () => {
  const mark = $('mark').checked;
  patch({ mark });
  void sendToTab({ type: 'translate.mode', mode: $('replace').checked ? 'replace' : 'bilingual', mark });
});

$('ball').addEventListener('change', () => {
  patch({ floatingBall: $('ball').checked });
  void sendToTab({ type: 'ball.sync' });
});

$('cache').addEventListener('change', () => {
  patch({ cacheEnabled: $('cache').checked });
  void refreshCacheInfo();
});

$('clearCache').addEventListener('click', async () => {
  await sw({ type: 'cache.clear' });
  await refreshCacheInfo();
});

async function refreshCacheInfo() {
  const stats = await sw({ type: 'cache.stats' });
  if (!stats) {
    $('cacheInfo').textContent = '缓存：不可用';
    return;
  }
  $('cacheInfo').textContent = stats.enabled === false
    ? '缓存：已关闭'
    : `缓存：${stats.size} / ${stats.limit} 条`;
}

$('mainBtn').addEventListener('click', async () => {
  const button = $('mainBtn');

  if (!config || !config.token) {
    setStatus('bad', '先填下面的访问令牌');
    $('token').focus();
    return;
  }

  button.disabled = true;
  const message = active ? { type: 'translate.restore' } : { type: 'translate.start' };
  const response = await sendToTab(message);

  if (response === null) {
    setStatus('bad', '这个页面不允许扩展操作（chrome:// 或应用商店页面）');
    button.disabled = false;
    return;
  }

  setTimeout(async () => {
    await updateMainButton();
    if (window.location.search.includes('welcome=1') === false) {
      // 普通 popup：点完就关，方便看页面
      window.close();
    }
  }, 350);
});

// ===================== 启动 =====================

(async () => {
  fillLanguages();

  config = (await sw({ type: 'config.get' })) || {
    port: 5180,
    token: '',
    target: 'zh',
    source: 'auto',
    domain: 'global',
    autoTranslate: false,
    mode: 'bilingual'
  };

  renderFields();
  await checkHealth();
  await updateMainButton();
  await refreshCacheInfo();

  if (window.location.search.includes('welcome=1')) {
    setStatus('bad', '首次使用：把 LocalLingo 设置里的令牌粘到下面');
    $('token').focus();
  }
})();
