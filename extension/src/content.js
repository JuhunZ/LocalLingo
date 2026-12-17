// 网页侧的取词与回填。
//
// 两条硬约束（都踩过坑）：
// 1. 不能按文本节点翻——`<p>Hello <a>world</a> again</p>` 会被切成三段，译文必然错位。
//    所以按「最近的非 inline 祖先」归组，一个盒子出一次请求。
// 2. 不能改动原文的结构。早期版本把整块原文包进 `<span>`，等于把块级子元素塞进行内盒，
//    flex/grid 布局直接散架。现在改成给每个文本节点套一个行内 `<font>`——行内包裹对布局零影响，
//    又能让「只看译文」和折叠有东西可隐藏。

(() => {
  if (window.__llingLoaded) return;
  window.__llingLoaded = true;

  loadBallPos();

  const SKIP_SELECTOR = [
    'script', 'style', 'noscript', 'code', 'pre', 'kbd', 'samp', 'var',
    'textarea', 'input', 'select', 'option', 'button', 'svg', 'canvas', 'iframe',
    'math', '[contenteditable]', '[aria-hidden="true"]', '[translate="no"]',
    '[role="button"]', '.lling-tr', '.lling-src', '.lling-ui', '.notranslate'
  ].join(',');

  // 行内结构占位符：<a1>…</a1>（a=链接，c=代码，e=加粗）。
  // 为什么是标签形状，而不是 ⟦1⟧ / [1] 这类括号：拿真模型（Hy-MT2-1.8B）逐种试过，
  // 标签形状下模型把标签内文字照常翻译、标签原样带回；数学括号那套会被当成
  // 「不要动」的占位符，链接文字就留在英文里了。
  // parse 时三种写法都认：模型偶尔会把 <a1> 改写成 [a1] / ⟦a1⟧ / 【a1】。
  const MARKER_RE =
    /(?:<\s*(\/?)\s*([ace])\s*(\d+)\s*>)|(?:[⟦\[［【〔〈⟨]\s*(\/?)\s*([ace])\s*(\d+)\s*[⟧\]］】〕〉⟩])/gi;
  // 兜底清洗：两种形状都刮掉，外加括号里写坏了的（⟦c…⟧ 这种）
  const MARKER_LOOSE_RE =
    /(?:<\s*\/?\s*[ace]\s*\d+\s*>)|(?:[⟦\[［【〔〈⟨]\s*\/?\s*[ace]\s*\d+\s*[⟧\]］】〕〉⟩])|(?:⟦[^⟧]{0,12}⟧)/gi;
  // 残留检测：只要长得像标记就算漏网
  const STRICT_MARKER_RE = /<\s*\/?\s*[ace]\s*\d+\s*>|[⟦\[［【〔〈⟨]\s*\/?\s*[ace]\s*\d+\s*[⟧\]］】〕〉⟩]/i;
  const MEDIA_SELECTOR = 'img, svg, canvas, video, picture';
  const CODE_TAGS = new Set(['CODE', 'KBD', 'SAMP', 'VAR']);
  const EMPHASIS_TAGS = new Set([
    'STRONG', 'B', 'EM', 'I', 'U', 'S', 'DEL', 'INS',
    'MARK', 'SUP', 'SUB', 'ABBR', 'CITE', 'Q', 'SMALL', 'TIME'
  ]);
  // 太长的行内代码不整段塞进 prompt，位置照样用空占位符钉住，回填时补原文
  const CODE_MAX_CHARS = 120;

  const BATCH_SEGMENTS = 8;
  const BATCH_CHARS = 1200;

  let config = { target: 'zh', source: 'auto', mode: 'bilingual', mark: false };
  let active = false;
  let running = false;
  let generation = 0;
  let observer = null;
  let mutationObserver = null;
  let mutationTimer = null;

  let seenAnchors = new WeakSet();
  let planned = new WeakMap();
  const trOwner = new WeakMap();

  const queue = [];
  const queuedTexts = new Map();
  let totalPlanned = 0;
  let totalDone = 0;
  let drainTimer = null;

  // ===================== 工具 =====================

  const isVisible = (el) => {
    if (!el || !el.isConnected) return false;
    const style = getComputedStyle(el);
    if (style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0') return false;
    return el.getClientRects().length > 0;
  };

  const normalize = (text) => text.replace(/\s+/g, ' ').trim();

  const hasLetter = (text) => /[\p{L}]/u.test(text);

  // 译文里还原出来的 <a> 要能点：点在链接上就交给浏览器，不去折叠原文。
  // （这个函数一直只被调用、从没定义过——点译文就抛 ReferenceError，折叠也一起失效。）
  const isLinkClick = (event) => {
    const hit = event && event.target;
    return !!(hit && hit.closest && hit.closest('a[href]'));
  };

  // 已经是目标语言的整段就别翻了（否则中文页面翻成中文，白等一轮推理）
  function looksLikeTarget(text, target) {
    const han = (text.match(/[\u3400-\u9fff\uf900-\ufaff]/g) || []).length;
    const kana = (text.match(/[\u3040-\u30ff]/g) || []).length;
    const hangul = (text.match(/[\uac00-\ud7af]/g) || []).length;
    const latin = (text.match(/[A-Za-z]/g) || []).length;
    const letters = han + kana + hangul + latin;
    if (letters < 4) return false;

    switch (target) {
      case 'zh':
        return han / letters > 0.4 && kana / letters < 0.1;
      case 'ja':
        return kana > 2;
      case 'ko':
        return hangul / letters > 0.3;
      case 'en':
        return latin / letters > 0.9;
      default:
        return false;
    }
  }

  let lastSendError = null;

  // 发消息给 service worker。MV3 的 SW 会被浏览器挂起、扩展更新后旧页面里
  // 的 runtime 也会失效——这两种情况回调都不带 response，只留一个 lastError。
  // 以前把 lastError 吞掉，上层看到 undefined 就弹「翻译失败」，什么线索都没有。
  function sendOnce(message) {
    return new Promise((resolve) => {
      try {
        chrome.runtime.sendMessage(message, (response) => {
          const error = chrome.runtime.lastError;
          if (error) {
            lastSendError = error.message || String(error);
            resolve(undefined);
            return;
          }
          lastSendError = null;
          resolve(response);
        });
      } catch (error) {
        lastSendError = error && error.message ? error.message : String(error);
        resolve(undefined);
      }
    });
  }

  async function send(message, attempts = 3) {
    for (let i = 0; i < attempts; i++) {
      const response = await sendOnce(message);
      if (response !== undefined) return response;

      // 扩展上下文已经失效，重试也没用，留个准确的错误给上层
      if (lastSendError && lastSendError.includes('context invalidated')) return undefined;

      await new Promise((resolve) => setTimeout(resolve, 150 * (i + 1)));
    }
    return undefined;
  }

  // ===================== 找锚点 =====================

  // 元素是不是「横排 flex/grid 里的一行内容」—— 它自己可能是被块化的 flex item，
  // 也可能只是 item 内部的 <strong> / <em>。GitHub 的标题就是
  // `<h1 class="d-flex"><a>files-community</a><span>/</span><strong><a>Files</a></strong></h1>`：
  // 文本节点离 `<a>` 最近，而 `<a>` 本身是行项，往上还要再看一层父级。
  const isInlineLevel = (display) =>
    display === 'inline' || display === 'contents' || display.startsWith('inline');

  // parentEl 是不是「横排 flex/grid」
  function isRowContainer(parentEl) {
    if (!parentEl) return false;

    const style = getComputedStyle(parentEl);
    if (style.display.includes('flex')) return style.flexDirection.startsWith('row');
    if (style.display.includes('grid')) return style.gridTemplateColumns.trim().split(/\s+/).length > 1;
    return false;
  }

  // 元素是不是「横排容器里的一行内容」。
  // 两种情形：
  //   a) 它自己就是横排容器的子元素（药丸、标签、被块化的 span）；
  //   b) 它是某个 flex item 内部的行内片段（GitHub 标题里的 <a> 和 <strong>）。
  // 注意不能无脑往上找 N 层——卡片里的 h3 隔着 .card 再往上是两列 grid，
  // 那样会被误判成行内，译文就跟标题挤到同一行了。
  function inRowFlexContext(el) {
    if (isRowContainer(el.parentElement)) return true;

    let current = el;
    while (current.parentElement && isInlineLevel(getComputedStyle(current).display)) {
      current = current.parentElement;
      if (isRowContainer(current.parentElement)) return true;
    }

    return false;
  }

  // 从文本节点往上走，第一个「不是纯 inline」的元素就是锚点。
  // inline / contents 继续往上；inline-block、flex、grid、table-cell、list-item 都算盒子。
  function findAnchor(node) {
    let el = node.parentElement;

    while (el && el !== document.body && el !== document.documentElement) {
      const style = getComputedStyle(el);
      const display = style.display;

      if (display === 'inline' || display === 'contents') {
        el = el.parentElement;
        continue;
      }

      // 收缩适应（shrink-to-fit）的盒子：浮动 / 绝对定位。
      // 它们的宽度由内容决定，而且 float 还会把 inline-block 块化成 display:block；
      // 往里塞块级译文，盒子会先按块级的最小宽度算，内容就被挤成两行了
      // （GitHub 的 `25 stars today` 就是这样：星号一行、译文一行）。
      const shrinkToFit = style.cssFloat !== 'none'
        || style.position === 'absolute'
        || style.position === 'fixed';

      // 行内级盒子：inline-block / inline-flex / inline-table。
      // 它自己就在行内流里，往里塞块级元素会让它内部换行——
      // GitHub 的 `Built by` 就是 `<span class="d-inline-block">Built by <a><img></a>…</span>`，
      // 块级译文一进去就自己占一行，头像被挤到下一行。
      const inlineLevel = display.startsWith('inline') || shrinkToFit;

      if (display.includes('flex') || display.includes('grid')) {
        // 横向排布的 flex / 多列 grid 是「一行几个控件」的结构：
        // 标签、徽标、统计数字、头像。文字直接挂在这种容器上（中间没有条目元素）时，
        // 译文照样行内插——它会成为新的 flex item 排在同一行；
        // 已知唯一会崩的做法是插入块级元素（把整行撑高）。
        if (inlineLevel || isRowContainer(el)) return { anchor: el, kind: 'inline' };
        return { anchor: el, kind: 'flexgrid' };
      }

      // 行里的一行内容（标题里的仓库名、Built by、统计标签）：一律行内插。
      // 这里不再用「有没有边框/背景」判断——那套启发式在真实站点上误判过：
      // GitHub 的 Built by 外层带了浅底色，被判成块级，整行就被撑开了。
      // 只有长文本（成段内容被摆进 flex 列 / inline-block 卡片里）才用块级。
      const text = normalize(node.nodeValue || '');
      if (inlineLevel || inRowFlexContext(el)) {
        return { anchor: el, kind: text.length <= 60 ? 'inline' : 'block' };
      }

      let kind = 'block';
      if (display === 'table-cell' || display === 'table-caption') kind = 'cell';
      else if (display === 'list-item') kind = 'list';

      return { anchor: el, kind };
    }

    return null;
  }

  // ===================== 行内结构 =====================

  const collapsed = (text) => text.replace(/\s+/g, ' ');

  // 这个行内元素值不值得当占位符还原：链接要保住 href，代码要原文不动，其余只保样式
  function tokenPrefix(el) {
    if (el.tagName === 'A') return el.hasAttribute('href') ? 'a' : 'e';
    if (CODE_TAGS.has(el.tagName)) return 'c';
    return EMPHASIS_TAGS.has(el.tagName) ? 'e' : null;
  }

  // 把锚点子树里的文字和内联元素交错序列化成「文字 ⟦a1⟧标签⟦/a1⟧ 文字」
  function serializeInline(el, allowed, tokens) {
    let out = '';

    for (const child of el.childNodes) {
      if (child.nodeType === Node.TEXT_NODE) {
        // 只收本次归组认领的节点：被 SKIP_SELECTOR 挡掉的（脚本、隐藏文本）不进 prompt
        if (allowed.has(child)) out += child.nodeValue;
        continue;
      }
      if (child.nodeType !== Node.ELEMENT_NODE) continue;
      if (child.classList.contains('lling-tr') || child.classList.contains('lling-src')) continue;

      const prefix = tokenPrefix(child);

      if (!prefix) {
        if (child.tagName === 'BR') {
          out += ' ';
          continue;
        }
        if (child.matches('img,svg,canvas,video,picture,button,input,select,textarea,script,style')) continue;
        out += serializeInline(child, allowed, tokens);
        continue;
      }

      const rawCode = prefix === 'c' ? (child.textContent || '') : '';
      const body = prefix === 'c'
        ? (rawCode.length > CODE_MAX_CHARS ? '' : collapsed(rawCode))
        : serializeInline(child, allowed, tokens);

      const media = child.querySelector(MEDIA_SELECTOR);
      // 空标记只会让模型多输出两个括号，留着没意义
      if (!body && !media) continue;

      const token = { id: tokens.length, prefix, el: child, code: rawCode, media: !!media };
      tokens.push(token);

      out += `<${prefix}${token.id}>${body}</${prefix}${token.id}>`;
    }

    return out;
  }

  // 返回带占位符的整段文本，以及「占位符 id → 原元素」的对照表
  function buildSegment(anchor, nodes) {
    const tokens = [];
    const raw = serializeInline(anchor, new Set(nodes), tokens);
    return { text: normalize(raw), tokens };
  }

  // 克隆一个空壳（只留标签和属性），内容由译文填。
  // id / name 必须摘掉：译文里再出现一遍同名 id，页面上就有两个了。
  function cloneShell(el) {
    const clone = el.cloneNode(false);
    clone.removeAttribute('id');
    clone.removeAttribute('name');
    if (clone.tagName === 'A') clone.setAttribute('rel', 'noreferrer noopener');
    return clone;
  }

  // 按占位符把译文还原成 DOM 片段。
  // 对不上（少了标记、顺序乱了、嵌套交叉）就返回 null，调用方退回贴纯文本——
  // 宁可丢掉格式，也不能把一段错位的 HTML 拼进页面。
  function renderMarked(translation, tokens) {
    if (!translation) return null;
    if (!STRICT_MARKER_RE.test(translation)) return null;

    const byId = new Map(tokens.map((token) => [`${token.prefix}${token.id}`, token]));
    const fragment = document.createDocumentFragment();
    const stack = [{ el: fragment, token: null }];
    const seen = new Set();

    let cursor = 0;
    MARKER_RE.lastIndex = 0;

    for (let match; (match = MARKER_RE.exec(translation)); ) {
      const text = translation.slice(cursor, match.index);
      cursor = match.index + match[0].length;

      const top = stack[stack.length - 1];
      // 代码标记里的文字是模型翻过的，一律丢掉，关标签时用原文回填
      if (text && !(top.token && top.token.prefix === 'c')) {
        top.el.appendChild(document.createTextNode(text));
      }

      // <a1> 和 [a1] 两种写法都会落进这两组捕获
      const closing = (match[1] ?? match[4]) === '/';
      const prefix = (match[2] ?? match[5]).toLowerCase();
      const key = `${prefix}${match[3] ?? match[6]}`;
      const token = byId.get(key);
      if (!token) return null;

      if (!closing) {
        if (seen.has(key)) return null;
        seen.add(key);
        const clone = cloneShell(token.el);
        top.el.appendChild(clone);
        stack.push({ el: clone, token });
      } else {
        // 关标签必须对上栈顶，否则就是嵌套错了
        if (!top.token || `${top.token.prefix}${top.token.id}` !== key) return null;
        if (top.token.prefix === 'c') top.el.textContent = top.token.code;
        stack.pop();
      }
    }

    if (stack.length !== 1) return null;

    const tail = translation.slice(cursor);
    if (tail) fragment.appendChild(document.createTextNode(tail));

    // 链接和代码必须一个不少：模型吞掉一个标记，链接就没了，不如整段退回纯文本
    for (const token of tokens) {
      if ((token.prefix === 'a' || token.prefix === 'c') && !seen.has(`${token.prefix}${token.id}`)) {
        return null;
      }
    }

    // 正文里还残留标记（写错了、全角数字……），说明有东西没识别出来——整段退回纯文本
    if (STRICT_MARKER_RE.test(fragment.textContent)) return null;

    return fragment;
  }

  const stripMarkers = (text) => (text || '').replace(MARKER_LOOSE_RE, '');

  // 往译文节点里填内容：有占位符且对得上就还原成真实元素，否则贴纯文本
  function setTranslationContent(node, translation, target) {
    const tokens = target && target.tokens;

    if (tokens && tokens.length) {
      const fragment = renderMarked(translation, tokens);
      if (fragment) {
        node.textContent = '';
        node.appendChild(fragment);
        node.dataset.markup = '1';
        return true;
      }

      // 还原失败：把标记（含 [a1] 这种改写过的）刮干净再贴，页面上不能出现 ⟦⟧
      node.textContent = stripMarkers(translation);
      return false;
    }

    node.textContent = translation;
    return false;
  }

  // ===================== 切段 =====================

  function collect(root) {
    if (!root || !root.isConnected) return;

    const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT, {
      acceptNode(node) {
        const value = node.nodeValue;
        if (!value || !value.trim()) return NodeFilter.FILTER_REJECT;

        const parent = node.parentElement;
        if (!parent) return NodeFilter.FILTER_REJECT;
        if (parent.closest(SKIP_SELECTOR)) return NodeFilter.FILTER_REJECT;
        if (!isVisible(parent)) return NodeFilter.FILTER_REJECT;

        return NodeFilter.FILTER_ACCEPT;
      }
    });

    // 同一个锚点下的所有文本节点合成一段，否则链接/加粗会把句子切断
    const groups = new Map();

    while (walker.nextNode()) {
      const node = walker.currentNode;
      const found = findAnchor(node);
      if (!found) continue;
      if (seenAnchors.has(found.anchor)) continue;
      if (found.anchor.dataset.llingState === 'done') continue;

      const group = groups.get(found.anchor) || { kind: found.kind, nodes: [], parts: [] };
      group.nodes.push(node);
      group.parts.push(node.nodeValue);
      groups.set(found.anchor, group);
    }

    for (const [anchor, group] of groups) {
      const plain = normalize(group.parts.join(' '));
      if (plain.length < 2 || !hasLetter(plain)) continue;
      if (looksLikeTarget(plain, config.target)) continue;

      // 带内联结构（链接 / 代码 / 加粗）的段落走占位符协议。三种情况不走：
      // - 行内短标签（标题里的仓库名、`33.9k stars`）：还原成真实元素等于在 flex 行里
      //   多摆一份 <a>，行会被撑开；这种标签本来就只翻几个词，纯文本足够。
      // - 整段就是一个链接（Readme 按钮、提交信息）：译文要留在原链接内部才可点、不换行。
      // - 段里有图片：头像那种「译文要裹住图片」的排版已经有专门处理。
      const segment = buildSegment(anchor, group.nodes);
      const firstLink = group.nodes[0] && group.nodes[0].parentElement
        ? group.nodes[0].parentElement.closest('a[href]')
        : null;
      const insideOneLink = !!firstLink && group.nodes.every((n) => {
        const owner = n.parentElement && n.parentElement.closest('a[href]');
        return owner === firstLink;
      });

      const useMarkup = group.kind !== 'inline'
        && !insideOneLink
        && segment.tokens.length > 0
        && !anchor.querySelector(MEDIA_SELECTOR);

      const text = useMarkup ? segment.text : plain;
      if (!hasLetter(stripMarkers(text))) continue;

      const plan = {
        nodes: group.nodes,
        kind: group.kind,
        text,
        tokens: useMarkup ? segment.tokens : null
      };
      seenAnchors.add(anchor);
      planned.set(anchor, plan);
      totalPlanned++;

      // 视口优先：先登记，滚到附近才真正发请求
      if (observer) observer.observe(anchor);
      else enqueue({ anchor, ...plan });
    }

    flushProgress();
  }

  // ===================== 队列 =====================

  function enqueue(target) {
    const existing = queuedTexts.get(target.text);
    if (existing) {
      existing.targets.push(target);
    } else {
      const entry = { text: target.text, targets: [target] };
      queuedTexts.set(target.text, entry);
      queue.push(entry);
    }

    if (drainTimer) return;
    drainTimer = setTimeout(() => {
      drainTimer = null;
      void drain();
    }, 220);
  }

  function takeBatch() {
    const batch = [];
    let chars = 0;

    while (queue.length > 0) {
      const entry = queue[0];
      if (batch.length > 0 && (batch.length >= BATCH_SEGMENTS || chars + entry.text.length > BATCH_CHARS)) break;

      queue.shift();
      queuedTexts.delete(entry.text);
      batch.push(entry);
      chars += entry.text.length;
    }

    return batch;
  }

  async function drain() {
    if (!active || running) return;
    running = true;

    const currentGeneration = generation;

    try {
      while (active && queue.length > 0 && generation === currentGeneration) {
        const batch = takeBatch();
        if (batch.length === 0) break;

        const response = await send({ type: 'translate.batch', segments: batch.map((item) => item.text) });

        if (generation !== currentGeneration) return;
        if (!response || response.error) {
          fail(response);
          return;
        }

        batch.forEach((entry, index) => {
          const translation = response.translations && response.translations[index];
          if (typeof translation !== 'string' || translation.length === 0) return;

          for (const target of entry.targets) {
            if (target.anchor.isConnected) insert(target, translation);
          }

          totalDone++;
          flushProgress();
        });
      }
    } catch (error) {
      if (generation === currentGeneration) fail({ error: error.message });
    } finally {
      running = false;
      if (active && queue.length > 0 && generation === currentGeneration) {
        if (!drainTimer) {
          drainTimer = setTimeout(() => {
            drainTimer = null;
            void drain();
          }, 120);
        }
      } else if (active && queue.length === 0) {
        flushProgress(true);
      }
    }
  }

  function fail(response) {
    let message = response && (response.hint || response.error);

    if (!message) {
      if (lastSendError && lastSendError.includes('context invalidated')) {
        message = '扩展刚更新过，这个页面还连着旧的扩展，刷新页面后再翻译';
      } else if (lastSendError) {
        message = `翻译没成功：${lastSendError}`;
      } else {
        message = '本地接口没响应，确认 LocalLingo 正在运行';
      }
    }

    notify(message, 'error');
    void send({ type: 'badge', text: '×' });
  }

  // ===================== 回填 =====================

  // 每个原文文本节点套一个行内 <font>：inline 包裹不改变排版，
  // 「只看译文」时 display:none 也不会留下空行。
  function wrapNodes(nodes, anchor) {
    for (const node of nodes) {
      if (!node.isConnected) continue;
      const parent = node.parentNode;
      if (!parent) continue;
      if (parent.nodeType === Node.ELEMENT_NODE && parent.classList.contains('lling-src')) continue;

      const wrapper = document.createElement('font');
      wrapper.className = 'lling-src';
      parent.insertBefore(wrapper, node);
      wrapper.appendChild(node);
    }

    if (anchor) wrapInlineCode(anchor);
  }

  // el 是不是 anchor 的行内后代（中间没有夹块级元素）
  function inlineWithin(anchor, el) {
    let current = el.parentElement;

    while (current && current !== anchor) {
      const display = getComputedStyle(current).display;
      if (!(display === 'inline' || display === 'contents' || display.startsWith('inline'))) return false;
      current = current.parentElement;
    }

    return current === anchor;
  }

  // 段落里的行内代码（<code>/<kbd>/<samp>/<var>）的文字不在 nodes 里——SKIP_SELECTOR 挡掉了，
  // 所以它们从来没被套上 .lling-src。「只看译文」把原文藏掉之后，整段会剩下一行裸代码挂在译文上方
  // （README 那种满是 <code> 的功能列表最明显）。这里把代码元素自己也包进去。
  function wrapInlineCode(anchor) {
    for (const code of anchor.querySelectorAll('code, kbd, samp, var')) {
      if (code.closest('.lling-tr')) continue;
      if (!inlineWithin(anchor, code)) continue;

      const parent = code.parentNode;
      if (!parent) continue;
      if (parent.nodeType === Node.ELEMENT_NODE && parent.classList.contains('lling-src')) continue;

      const wrapper = document.createElement('font');
      wrapper.className = 'lling-src';
      parent.insertBefore(wrapper, code);
      wrapper.appendChild(code);
    }
  }

  function lastWrapper(nodes) {
    for (let i = nodes.length - 1; i >= 0; i--) {
      const parent = nodes[i].parentNode;
      if (parent && parent.nodeType === Node.ELEMENT_NODE && parent.classList.contains('lling-src')) {
        return parent;
      }
    }
    return null;
  }

  // 把一个文本节点替换成「外层 font 里包着原文 span + 译文 font」。
  // 外层 font 占据原来那个文本节点的位置，条目数不变，flex 行不会被挤开。
  // 行内插在最后一个原文节点后面（用于「链接里有多个文本节点」「图标 + 数字 + 单词」这类）
  function insertInlineAfterLast(nodes, translation, anchor, target) {
    wrapNodes(nodes, anchor);

    const inline = document.createElement('font');
    inline.className = 'lling-tr';
    setTranslationContent(inline, translation, target);
    inline.setAttribute('dir', 'auto');
    inline.dataset.inline = '1';
    trOwner.set(inline, anchor);

    inline.addEventListener('click', (event) => {
      if (isLinkClick(event)) return;
      event.preventDefault();
      event.stopPropagation();
      (trOwner.get(inline) || anchor).classList.toggle('lling-folded');
    });

    const last = lastWrapper(nodes);
    if (last && last.parentNode) last.after(inline);
    else anchor.appendChild(inline);

    return inline;
  }

  function insertInlineInPlace(textNode, translation, anchor, target) {
    const parent = textNode.parentNode;
    if (!parent) return;

    const pair = document.createElement('font');
    pair.className = 'lling-pair';

    const orig = document.createElement('span');
    orig.className = 'lling-orig';

    const tr = document.createElement('font');
    tr.className = 'lling-tr';
    setTranslationContent(tr, translation, target);
    tr.setAttribute('dir', 'auto');
    tr.dataset.inline = '1';
    trOwner.set(tr, anchor);

    parent.insertBefore(pair, textNode);
    orig.appendChild(textNode);
    pair.appendChild(orig);
    pair.appendChild(tr);


    tr.addEventListener('click', (event) => {
      if (isLinkClick(event)) return;
      event.preventDefault();
      event.stopPropagation();
      (trOwner.get(tr) || anchor).classList.toggle('lling-folded');
    });

    return tr;
  }

  // 模型翻 "Built by [头像×5]" 这种标签时，会用省略号占位："由……构建"。
  // 那串点就是头像该出现的位置，按它劈成前后两半。
  function splitPlaceholder(text) {
    const match = text.match(/(…+|\.{2,})/);
    if (!match) return null;

    const before = text.slice(0, match.index).trim();
    const after = text.slice(match.index + match[0].length).trim();
    if (!before || !after) return null;
    return [before, after];
  }

  // 从图片往上找，拿到它在锚点下的那一层直属子元素。
  // 头像通常包在 <a> 里，直接 references 到 <img> 会把译文插进链接内部。
  function outermostChild(anchor, el) {
    let current = el;
    while (current && current.parentElement && current.parentElement !== anchor) {
      current = current.parentElement;
    }
    return current && current.parentElement === anchor ? current : el;
  }

  // 取链接的「原始文字」：先摘掉我们自己插进去的译文/原文包裹，
  // 否则会拿到「英文 + 中文」。
  function linkLabel(a) {
    const clone = a.cloneNode(true);
    for (const el of clone.querySelectorAll('.lling-tr')) el.remove();
    for (const el of clone.querySelectorAll('.lling-pair, .lling-src, .lling-orig')) {
      el.replaceWith(...el.childNodes);
    }
    return clone.textContent.replace(/\s+/g, ' ').trim();
  }

  // 已经带译文的链接不再处理，文字太短的也没有链接价值
  function usableLinks(anchor) {
    return [...anchor.querySelectorAll('a[href]')]
      .filter((a) => !a.querySelector('.lling-tr'))
      .filter((a) => linkLabel(a).length >= 2);
  }

  const makeLink = (a, text) => {
    const link = document.createElement('a');
    link.setAttribute('href', a.getAttribute('href'));
    if (a.getAttribute('target')) link.setAttribute('target', a.getAttribute('target'));
    if (a.getAttribute('rel')) link.setAttribute('rel', a.getAttribute('rel'));
    link.textContent = text;
    return link;
  };

  // 按候选位置把译文切开，命中处换成 <a>。
  // candidates: [{ find: '译文里要匹配的文字', link: <原始 a> }]
  function buildLinkedContent(node, translation, candidates) {
    const hits = candidates
      .map((c) => ({ ...c, at: translation.indexOf(c.find) }))
      .filter((c) => c.at >= 0 && c.find.length > 0)
      .sort((x, y) => x.at - y.at);

    if (hits.length === 0) return false;

    node.textContent = '';
    let cursor = 0;

    for (const hit of hits) {
      if (hit.at < cursor) continue;
      if (hit.at > cursor) node.appendChild(document.createTextNode(translation.slice(cursor, hit.at)));
      node.appendChild(makeLink(hit.link, hit.find));
      cursor = hit.at + hit.find.length;
    }

    if (cursor < translation.length) node.appendChild(document.createTextNode(translation.slice(cursor)));
    return true;
  }

  // 链接文字被模型翻掉了，逐字匹配不上时：
  // 单独把链接文字翻一次，再拿这个译法去整段译文里找，命中就把那段做成链接。
  async function refineLinks(node, anchor, translation, verbatim) {
    const pending = usableLinks(anchor).filter((a) => !translation.includes(linkLabel(a)));
    if (pending.length === 0) return;

    const candidates = [];

    for (const a of pending) {
      const label = linkLabel(a);
      if (!label) continue;

      const response = await send({ type: 'translate.one', text: label });
      if (!node.isConnected) return;
      if (!response || response.error) continue;

      const zh = typeof response.text === 'string' ? response.text.trim() : '';
      if (zh && zh !== label && translation.includes(zh)) {
        candidates.push({ find: zh, link: a });
      }
    }

    if (candidates.length === 0) return;
    buildLinkedContent(node, translation, [...verbatim, ...candidates]);
  }

  // 把一段译文插到某个元素的前面/后面（行内）
  function insertAround(anchor, text, reference, position) {
    const node = document.createElement('font');
    node.className = 'lling-tr';
    node.textContent = text;
    node.setAttribute('dir', 'auto');
    node.dataset.inline = '1';
    trOwner.set(node, anchor);

    if (position === 'before') reference.before(node);
    else reference.after(node);

    node.addEventListener('click', (event) => {
      if (isLinkClick(event)) return;
      event.preventDefault();
      event.stopPropagation();
      (trOwner.get(node) || anchor).classList.toggle('lling-folded');
    });
  }

  function insert(target, translation) {
    const { anchor, nodes, kind } = target;
    if (!anchor.isConnected || anchor.dataset.llingState === 'done') return;

    // 先打标记再动 DOM：MutationObserver 那边靠它跳过自己造成的变更
    anchor.dataset.llingState = 'done';

    // 这一段是带占位符发出去的：译文里的 <a>/<code>/<strong> 由占位符还原，
    // 不再走下面那套「按链接文字在译文里搜」的重建逻辑
    const markup = !!(target.tokens && target.tokens.length);

    // 兜底用的纯文本译文：标记先刮干净。下面的链接重建会拿它重写 textContent，
    // 用原始译文的话，还原失败时标记就跟着重新贴上页面了（踩过）。
    const plainText = markup ? stripMarkers(translation) : translation;

    // 模型原样返回（"C#"、"MIT"、网址这类）就别插了，
    // 否则双语模式下会变成 "C# C#"，纯属噪音
    if (translation.trim() === target.text.trim()) return;

    // 「文字 + 一串头像」的标签（GitHub 的 Built by）：译文要裹着头像，
    // 变成「由 ●●●● 构成」。模型没给省略号占位就整段跳过——
    // 翻成「由……构建 ●●●●」或者让译文独占一行，都不如不翻。
    const media = anchor.querySelectorAll('img, svg, canvas');
    if (!markup && kind === 'inline' && media.length >= 2 && target.text.length <= 40) {
      const parts = splitPlaceholder(translation);
      if (!parts) return;

      wrapNodes(nodes, anchor);
      insertAround(anchor, parts[0], outermostChild(anchor, media[0]), 'before');
      insertAround(anchor, parts[1], outermostChild(anchor, media[media.length - 1]), 'after');
      return;
    }

    // 模型用省略号占位、但这里没有头像可裹（头像在锚点外面），
    // 插进去就是「由...构建」——这种残句不如不翻，和沉浸式翻译的处理一致
    if (!markup && kind === 'inline' && target.text.length <= 40 && splitPlaceholder(translation)) return;

    // 从这里开始要往页面里写东西了：先把段落里的行内代码收进原文包裹，
    // 否则「只看译文」模式下它们不会被藏起来，会在译文上方留一行裸代码
    wrapInlineCode(anchor);

    // 文字整个落在链接里（`📖 Readme` 这种图标 + 标题、整段就是一个链接的提交信息）：
    // 译文要插进链接内部并保持行内，否则块级译文会在链接后面另起一行，
    // 图标被单独留在上一行。插在链接里也顺带解决了「译文不可点」的问题。
    const linkOwner = nodes.length > 0 && nodes[0].parentElement
      ? nodes[0].parentElement.closest('a[href]')
      : null;

    if (linkOwner && anchor.contains(linkOwner) && nodes.every((n) => linkOwner.contains(n))) {
      if (nodes.length === 1) {
        insertInlineInPlace(nodes[0], translation, anchor, target);
        return;
      }

      // 链接里有多个文本节点（图标是文字而非 svg 时会这样）：
      // 行内插在最后一个原文节点后面，仍然留在链接内部
      insertInlineAfterLast(nodes, translation, anchor, target);
      return;
    }

    // 「图标 + 数字 + 单词」这种短标签（GitHub 侧栏的 `33.9k stars`）：
    // 文本都躺在行内元素里、整体很短，块级译文会另起一行、把图标单独留在上一行。
    if (nodes.length > 0 && nodes.every((n) => n.parentElement !== anchor) && target.text.length <= 40) {
      insertInlineAfterLast(nodes, translation, anchor, target);
      return;
    }

    // 行内语境：原地包一层，把「原文 + 译文」塞进同一个盒子。
    // 关键是不要在 flex 容器里凑出第二个条目——GitHub 那行是 flex-wrap，
    // 多一个 item 就会把头像挤到下一行，译文自己顶到上面。
    if (kind === 'inline' && nodes.length === 1 && nodes[0].parentNode) {
      const inlineNode = insertInlineInPlace(nodes[0], translation, anchor, target);
      if (inlineNode && !markup) {
        const label = usableLinks(anchor).map(linkLabel).find((t) => t && translation.includes(t));
        if (label) buildLinkedContent(inlineNode, translation, [{ find: label, link: usableLinks(anchor).find((a) => linkLabel(a) === label) }]);
      }
      return;
    }

    wrapNodes(nodes, anchor);

    const node = document.createElement('font');
    node.className = 'lling-tr';
    // 行内译文不加前导空格：空格的宽度也会撑宽标题（flex-wrap 的头部会因此换行），
    // 间距交给 CSS 的 margin-left，原文被隐藏时那个 margin 也会一并去掉
    const usedMarkup = setTranslationContent(node, translation, target);
    node.setAttribute('dir', 'auto');
    if (kind === 'inline') node.dataset.inline = '1';
    trOwner.set(node, anchor);

    let placed = false;

    // 纵向 flex/grid 容器：父级是普通块级流就插到容器后面，
    // 父级也是 flex/grid 就直接追加进去（纵向布局里多一个 item 只是往下排一行）
    if (kind === 'flexgrid') {
      const parentDisplay = anchor.parentElement ? getComputedStyle(anchor.parentElement).display : 'block';
      const parentIsFlexOrGrid = parentDisplay.includes('flex') || parentDisplay.includes('grid');

      if (!parentIsFlexOrGrid) {
        anchor.after(node);
        placed = true;
      }
    }

    if (!placed) {
      // 插在最后一个原文文本节点后面，而不是容器末尾——
      // 「文字 + 嵌套列表」的 <li> 里，译文会紧跟文字，不会跑到列表下面去。
      // 但如果那个文本节点在行内元素里（段落以 <a> 结尾很常见），
      // 要爬到锚点的直属子元素再插，否则整段译文会被塞进 <a> 内部。
      let ref = lastWrapper(nodes);
      if (ref && ref.parentElement !== anchor) ref = outermostChild(anchor, ref);
      if (ref && ref.parentNode) ref.after(node);
      else anchor.appendChild(node);
    }

    // 段落里的链接：让译文自己带上链接，而不是在旁边另起一段文字。
    // 走通占位符的段落已经还原出真的 <a>，这里跳过；占位符没对上（退回纯文本）时照旧兜底。
    const links = usedMarkup ? [] : usableLinks(anchor);
    if (links.length > 0) {
      const verbatim = links
        .map((a) => ({ find: linkLabel(a), link: a }))
        .filter((c) => c.find && plainText.includes(c.find));

      if (verbatim.length > 0) buildLinkedContent(node, plainText, verbatim);

      const missing = links.filter((a) => !plainText.includes(linkLabel(a)));
      if (missing.length > 0) {
        // 整段就是这条链接（提交信息那种）：整句译文直接做成链接
        if (links.length === 1 && missing.length === 1 && target.text.trim() === linkLabel(links[0])) {
          buildLinkedContent(node, plainText, [{ find: plainText, link: links[0] }]);
        } else {
          void refineLinks(node, anchor, plainText, verbatim);
        }
      }
    }

    node.addEventListener('click', (event) => {
      if (isLinkClick(event)) return; // 里面的链接自己跳
      event.preventDefault();
      event.stopPropagation();
      const owner = trOwner.get(node) || anchor;
      owner.classList.toggle('lling-folded');
    });
  }

  function applyMode() {
    document.documentElement.classList.toggle('lling-replace', config.mode === 'replace');
    document.documentElement.classList.toggle('lling-mark', !!config.mark);
  }

  function restore() {
    active = false;
    generation++;

    if (observer) {
      observer.disconnect();
      observer = null;
    }
    if (mutationObserver) {
      mutationObserver.disconnect();
      mutationObserver = null;
    }
    if (drainTimer) {
      clearTimeout(drainTimer);
      drainTimer = null;
    }
    if (mutationTimer) {
      clearTimeout(mutationTimer);
      mutationTimer = null;
    }

    queue.length = 0;
    queuedTexts.clear();
    totalPlanned = 0;
    totalDone = 0;
    seenAnchors = new WeakSet();
    planned = new WeakMap();

    void send({ type: 'cancel' });

    for (const node of document.querySelectorAll('.lling-tr')) node.remove();
    for (const wrapper of document.querySelectorAll('font.lling-src')) {
      const parent = wrapper.parentNode;
      if (!parent) continue;
      while (wrapper.firstChild) parent.insertBefore(wrapper.firstChild, wrapper);
      wrapper.remove();
    }

    // 行内「原地包裹」的结构：先拆原文 span，再拆外层 font
    for (const orig of document.querySelectorAll('span.lling-orig')) {
      const parent = orig.parentNode;
      if (!parent) continue;
      while (orig.firstChild) parent.insertBefore(orig.firstChild, orig);
      orig.remove();
    }

    for (const pair of document.querySelectorAll('font.lling-pair')) {
      const parent = pair.parentNode;
      if (!parent) continue;
      while (pair.firstChild) parent.insertBefore(pair.firstChild, pair);
      pair.remove();
    }

    for (const element of document.querySelectorAll('[data-lling-state]')) {
      delete element.dataset.llingState;
    }
    for (const folded of document.querySelectorAll('.lling-folded')) folded.classList.remove('lling-folded');

    document.documentElement.classList.remove('lling-active', 'lling-replace', 'lling-mark');
    void send({ type: 'badge', text: '' });
    updateBall();
  }

  function flushProgress(done = false) {
    if (!active) return;

    const busy = !done;
    if (busy !== ballBusy) {
      ballBusy = busy;
      updateBall();
    }

    void send({ type: 'badge', text: totalDone > 0 ? String(totalDone) : '' });

    if (done && totalDone > 0) {
      setTimeout(() => {
        if (active) void send({ type: 'badge', text: '' });
      }, 1500);
    }
  }

  // ===================== 启动 =====================

  function start() {
    if (active) return;

    active = true;
    generation++;
    totalPlanned = 0;
    totalDone = 0;

    document.documentElement.classList.add('lling-active');
    applyMode();
    updateBall();

    observer = new IntersectionObserver((entries) => {
      for (const entry of entries) {
        if (!entry.isIntersecting) continue;
        const anchor = entry.target;
        observer.unobserve(anchor);
        if (anchor.dataset.llingState === 'done') continue;

        // 用 collect 阶段算好的整段文本，别拿 textContent（会把嵌套元素也拼进来）
        const plan = planned.get(anchor);
        if (!plan) continue;
        enqueue({ anchor, ...plan });
      }
    }, { rootMargin: '400px 0px' });

    collect(document.body);

    mutationObserver = new MutationObserver((records) => {
      let touched = false;

      for (const record of records) {
        for (const node of record.addedNodes) {
          if (node.nodeType === Node.ELEMENT_NODE) {
            if (node.classList.contains('lling-tr') || node.classList.contains('lling-src')) continue;
            touched = true;
            break;
          }
          if (node.nodeType === Node.TEXT_NODE) touched = true;
        }
        if (touched) break;
      }

      if (!touched) return;

      if (mutationTimer) clearTimeout(mutationTimer);
      mutationTimer = setTimeout(() => {
        mutationTimer = null;
        if (active) collect(document.body);
      }, 600);
    });

    mutationObserver.observe(document.body, { childList: true, subtree: true });
  }

  async function toggle() {
    if (active) {
      restore();
      return;
    }

    const fresh = await send({ type: 'config.get' });
    if (fresh) config = { ...config, ...fresh };

    if (!config.token) {
      notify('还没有填访问令牌：点扩展图标，把 LocalLingo 设置里的令牌粘进去', 'error');
      return;
    }

    start();
  }

  // ===================== 悬浮球 =====================

  let ballHost = null;
  let ballRoot = null;
  let ballBusy = false;
  let ballPos = null; // 用户拖动后的位置，{ left, top }

  const BALL_SIZE = 27; // 原来是 36，缩到 3/4

  // 视口尺寸必须按「内容区」算：position:fixed 的坐标是相对 viewport 的，
  // 而经典滚动条那 15px 也占在 viewport 里。用 innerWidth 的话球贴到右边会被
  // 整个压到滚动条底下——看上去就是「拖到边框根本没半隐」。clientWidth 减掉滚动条才对得上眼睛。
  const viewW = () => document.documentElement.clientWidth || window.innerWidth;
  const viewH = () => document.documentElement.clientHeight || window.innerHeight;

  // 悬浮球直接用应用自己的图标。这里是 72px 版本的 PNG（量化到 128 色，约 2.4 KB），
  // 内嵌成 data URI 而不是走 chrome-extension:// + web_accessible_resources：
  // 页面自己的 CSP（img-src 里没有 chrome-extension:）会把扩展 URL 的图片拦掉，
  // GitHub 这类站点上球就变成裂图。data: 被绝大多数站点的 img-src 放行，
  // 真被拦了还有下面的「译」字兜底。
  const BALL_ICON = 'data:image/png;base64,' +
    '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';

  // 拖过的位置记在 storage 里，换显示器 / 把窗口缩小后原来的坐标就跑到视口外了，
  // 表现是「悬浮球不见了」——用到之前先夹回来。
  // 整颗球必须留在视口里（不再半隐）：贴到左/右边就是 left=0 / left=viewW-27，
  // 图标永远完整，只有外面那圈背景色托盘会跟着边缘被裁一点。
  function clampBallPos(pos) {
    return {
      left: Math.round(Math.min(Math.max(0, pos.left), viewW() - BALL_SIZE)),
      top: Math.round(Math.min(Math.max(0, pos.top), viewH() - BALL_SIZE))
    };
  }

  // 松手就吸到最近的左/右边缘，垂直位置保留——跟沉浸式翻译一样，
  // 球永远贴着屏幕侧边，不会停在正文中间挡字。
  // 贴边留 2px：图标、右下角的勾选角标都完整，只有背景色托盘会探出去一点。
  function snapBallPos(pos) {
    const width = viewW();
    const nearLeft = pos.left + BALL_SIZE / 2 < width / 2;

    return clampBallPos({
      left: nearLeft ? 2 : width - BALL_SIZE - 2,
      top: pos.top
    });
  }

  function loadBallPos() {
    try {
      chrome.storage.local.get('ballPos', (stored) => {
        const pos = stored && stored.ballPos;
        if (pos && Number.isFinite(pos.left) && Number.isFinite(pos.top)) {
          ballPos = clampBallPos(pos);
          applyBallPos();
        }
      });
    } catch {
      // storage 不可用就待在默认位置
    }
  }

  // 悬浮球开不开，storage 里就写着。直接读，不绕后台——
  // service worker 没起来或者消息失败时，绕后台会导致球干脆不出现。
  function loadBallPref() {
    try {
      chrome.storage.local.get('config', (stored) => {
        const saved = stored && stored.config;
        if (saved && typeof saved.floatingBall === 'boolean' && saved.floatingBall !== config.floatingBall) {
          config.floatingBall = saved.floatingBall;
          updateBall();
        }
      });
    } catch {
      // 读不到就等 config.get 的结果
    }
  }

  function applyBallPos() {
    if (!ballHost) return;

    let left;
    let top;

    if (ballPos) {
      ballPos = clampBallPos(ballPos);
      left = ballPos.left;
      top = ballPos.top;
    } else {
      // 初次出现也直接贴在右边（沉浸式翻译的默认姿势），不要先浮在正文上
      left = viewW() - BALL_SIZE - 2;
      top = viewH() - BALL_SIZE - 24;
    }

    ballHost.style.left = `${left}px`;
    ballHost.style.top = `${top}px`;
    ballHost.style.right = 'auto';
    ballHost.style.bottom = 'auto';

    placeKill(left, top);
  }

  // 球半隐进视口外的时候，固定在左下角的叉号和右下角的勾选角标可能整块被裁掉——
  // 叉号尤其要命：看不见就点不到，球就再也收不起来了。
  // 所以哪边被裁，就把叉号翻到还露着的那一侧。
  function placeKill(left, top) {
    if (!ballRoot) return;

    const kill = ballRoot.querySelector('.kill');
    if (!kill) return;

    // 叉号挂在球左外 4px：贴到左边（left 很小）时它会被视口裁掉，翻到右下方去
    const cutLeft = left < 4;
    // 叉号挂在球下方 11px，球贴到底时它会掉出视口，所以按「球底 + 11」判断
    const cutBottom = top + BALL_SIZE + 11 > viewH();

    kill.style.left = cutLeft ? 'auto' : '-4px';
    kill.style.right = cutLeft ? '-4px' : 'auto';
    kill.style.top = cutBottom ? '-11px' : 'auto';
    kill.style.bottom = cutBottom ? 'auto' : '-11px';
  }

  // 窗口大小变了就要重新贴边：记过位置的按原来的左右边重算半隐位置，
  // 没记过位置的（刚显示、还没拖过）走默认分支——这里不能因为 ballPos 为空就 return，
  // 否则页面内容脚本早于视口稳定创建出来的球会一直卡在错误坐标上。
  window.addEventListener('resize', () => {
    if (!ballHost) return;
    if (ballPos) ballPos = snapBallPos(ballPos);
    applyBallPos();
  });

  // 「用浏览器背景色当底色」：托盘跟着页面自己的背景走，页面是深色托盘就深色，
  // 贴边时才不会在页面上糊一块突兀的浅色圆。哪层透明就往上找一层，
  // 都透明（很多站点把底色画在 body 之后的容器上）就用白色。
  function pageBackdrop() {
    for (const el of [document.body, document.documentElement]) {
      if (!el) continue;
      const color = getComputedStyle(el).backgroundColor;
      if (color && color !== 'transparent' && color !== 'rgba(0, 0, 0, 0)') return color;
    }
    return '#fff';
  }

  function refreshBallBg() {
    if (!ballHost) return;
    ballHost.style.setProperty('--lling-bg', pageBackdrop());
  }

  function ensureBall() {
    if (ballHost && ballHost.isConnected) return ballRoot;

    ballHost = document.createElement('div');
    ballHost.className = 'lling-ui lling-ball';
    ballHost.style.cssText = `all:initial;position:fixed;z-index:2147483645;width:${BALL_SIZE}px;height:${BALL_SIZE}px;`;
    document.documentElement.appendChild(ballHost);

    ballRoot = ballHost.attachShadow({ mode: 'open' });
    ballRoot.innerHTML = `
      <style>
        :host { all: initial; }
        .ball {
          position: relative; width: 100%; height: 100%; box-sizing: border-box; border-radius: 50%;
          display: grid; place-items: center; cursor: pointer;
          background: transparent; border: 0; color: #EDEDED;
          font: 600 10px/1 "Microsoft YaHei UI", "Segoe UI", sans-serif;
          user-select: none; touch-action: none;
          transition: filter .12s ease;
        }
        .ball:hover { filter: brightness(1.06); }

        /* 底衬：一圈页面背景色的圆盘，把图标托起来。贴边时它有一半在视口外，
           露出的那半和页面底色连成一片，图标就像嵌在边缘里，而不是硬贴在正文上。
           --lling-bg 是脚本按页面背景色写进来的，跟着深浅色主题走。 */
        /* 托盘不带投影：它要的就是「和页面底色连成一片」，压一层暗影反而在深色页上
           变成一块更暗的圆。完成态才加一圈绿光，让「译好了」在两种底色上都看得出。 */
        .disc {
          position: absolute; left: 50%; top: 50%; transform: translate(-50%, -50%);
          width: 40px; height: 40px; border-radius: 50%;
          background: var(--lling-bg, #fff);
          pointer-events: none; z-index: 0;
        }
        /* 没有边框和底色，图标自己就是球；圆角由 img 裁，容器不能 overflow:hidden，
           否则右下角的勾选角和 hover 出的小叉会被切掉 */
        .ball.no-logo { background: #26262a; }

        /* 应用图标铺满整个球（72px 源图缩到 27，高密度屏也不糊） */
        .logo {
          display: block; width: 100%; height: 100%; border-radius: 50%;
          object-fit: cover; pointer-events: none; -webkit-user-drag: none;
          position: relative; z-index: 2;
        }
        .label { display: none; color: #EDEDED; position: relative; z-index: 2; }
        .ball.no-logo .logo { display: none; }
        .ball.no-logo .label { display: block; }

        /* 已翻译：托盘外沿一层柔光（硬环会比托盘大一圈，太抢眼；柔光在深浅底上都自然） */
        .ball.done .disc {
          box-shadow: 0 0 10px rgba(46, 212, 122, .5);
        }

        /* 翻译中：外圈一道转动的绿弧 */
        .ring {
          position: absolute; inset: -2px; border-radius: 50%; pointer-events: none;
          border: 1.5px solid transparent; border-top-color: #2ED47A;
          opacity: 0; z-index: 1;
        }
        .ball.busy .ring { opacity: 1; animation: lling-spin .9s linear infinite; }
        @keyframes lling-spin { to { transform: rotate(360deg); } }

        /* 已翻译标记：右下角的勾选 tag，白描边把它从球上分出来 */
        .tick {
          position: absolute; right: -1.5px; bottom: -1.5px; width: 10.5px; height: 10.5px;
          box-sizing: border-box; border-radius: 50%;
          background: #2ED47A; border: 1px solid #fff;
          display: grid; place-items: center; pointer-events: none; z-index: 3;
          opacity: 0; transform: scale(.5);
          transition: opacity .16s ease, transform .16s ease;
        }
        .ball.done .tick { opacity: 1; transform: none; }
        .tick svg { display: block; width: 6px; height: 6px; }
        .tick path { fill: none; stroke: #0d2a1b; stroke-width: 1.8; stroke-linecap: round; stroke-linejoin: round; }

        /* 悬停时冒出来的小叉：独立的小圆钮挂在球左下角外侧，和图标分开、不压图案。
           它跟球之间有一道缝，鼠标滑过去时球的 :hover 会断——所以这个钮的
           pointer-events 一直开着（只是透明），滑进去就能接住，再让球重新 hover 起来。 */
        .kill {
          all: unset; position: absolute; left: -4px; bottom: -11px; width: 12px; height: 12px;
          box-sizing: border-box; border-radius: 50%;
          background: #4a4a4f; border: 0;
          display: grid; place-items: center; cursor: pointer; z-index: 4;
          box-shadow: 0 2px 6px rgba(0, 0, 0, .32);
          opacity: 0; transform: scale(.6);
          transition: opacity .14s ease, transform .14s ease, background .14s ease;
        }
        .ball:hover .kill, .kill:focus-visible { opacity: 1; transform: none; }
        .ball.dragging .kill { opacity: 0; transform: scale(.6); pointer-events: none; }
        .kill:hover { background: #5c5c63; }
        .kill svg { display: block; width: 6.5px; height: 6.5px; }
        .kill path { fill: none; stroke: #fff; stroke-width: 1.5; stroke-linecap: round; }
      </style>
      <div class="ball" role="button" tabindex="0" title="Alt+T 也可以">
        <span class="disc" aria-hidden="true"></span>
        <img class="logo" alt="" draggable="false"${BALL_ICON ? ` src="${BALL_ICON}"` : ''}>
        <span class="label">译</span>
        <span class="ring" aria-hidden="true"></span>
        <span class="tick" aria-hidden="true"><svg viewBox="0 0 12 12"><path d="M2.4 6.2 L4.8 8.7 L9.6 3.3"/></svg></span>
        <button class="kill" type="button" title="隐藏悬浮球" aria-label="隐藏悬浮球"><svg viewBox="0 0 12 12"><path d="M3.6 3.6 L8.4 8.4 M8.4 3.6 L3.6 8.4"/></svg></button>
      </div>
    `;

    const ball = ballRoot.querySelector('.ball');
    const logo = ballRoot.querySelector('.logo');
    const kill = ballRoot.querySelector('.kill');

    if (!BALL_ICON) ball.classList.add('no-logo');
    // 资源被页面 CSP 之类挡掉时也要有个能看的球
    logo.addEventListener('error', () => ball.classList.add('no-logo'));

    // 叉号放大到和勾选角标一样大之后，它正好压在球心上——如果在这里拦住 pointerdown，
    // 用户按住球心想拖就拖不动了。所以 pointerdown 照常冒泡给拖动逻辑接管，
    // 鼠标点走的路径是 pointerup（见下面 pressOnKill 分支）：
    // 一旦 setPointerCapture 到球上，click 的目标会变成球，叉号自己的 click 收不到。
    kill.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      // 只剩键盘 Enter/Space 这条路径（detail 为 0）
      if (event.detail === 0 && !dragMoved) hideBall();
    });

    applyBallPos();
    refreshBallBg();

    let dragging = false;
    let moved = false;
    let dragMoved = false;   // 刚拖过一下：别把随后的 click 当成点叉
    let pressOnKill = false; // 这一下是按下在叉号上
    let startX = 0;
    let startY = 0;
    let originX = 0;
    let originY = 0;

    ball.addEventListener('pointerdown', (event) => {
      dragging = true;
      moved = false;
      pressOnKill = event.composedPath().includes(kill);
      startX = event.clientX;
      startY = event.clientY;

      const rect = ball.getBoundingClientRect();
      originX = rect.left;
      originY = rect.top;

      ball.classList.add('dragging');
      ball.setPointerCapture(event.pointerId);
    });

    ball.addEventListener('pointermove', (event) => {
      if (!dragging) return;

      const dx = event.clientX - startX;
      const dy = event.clientY - startY;
      if (Math.abs(dx) > 3 || Math.abs(dy) > 3) moved = true;
      if (!moved) return;

      const left = Math.min(Math.max(0, originX + dx), viewW() - BALL_SIZE);
      const top = Math.min(Math.max(0, originY + dy), viewH() - BALL_SIZE);
      ballPos = { left: Math.round(left), top: Math.round(top) };
      applyBallPos();
    });

    ball.addEventListener('pointerup', (event) => {
      if (!dragging) return;
      dragging = false;
      ball.classList.remove('dragging');
      ball.releasePointerCapture(event.pointerId);

      if (moved) {
        dragMoved = true;
        setTimeout(() => { dragMoved = false; }, 300);
        // 靠近边框就吸附成半隐，落点固定，不用像素级对位
        ballPos = snapBallPos(ballPos);
        applyBallPos();
        try {
          chrome.storage.local.set({ ballPos });
        } catch {
          // 存不下就算了
        }
        return;
      }

      // 按在叉号上没挪动：这一下是「收球」，别再去切换翻译
      if (pressOnKill) {
        hideBall();
        return;
      }

      void toggle();
    });

    ball.addEventListener('keydown', (event) => {
      if (event.key === 'Enter' || event.key === ' ') {
        event.preventDefault();
        void toggle();
      }
    });

    return ballRoot;
  }

  // 悬浮球跟翻译状态绑定：译好后右上角的勾亮起、外圈转弧停掉
  function updateBall() {
    // config 还没同步下来（undefined）时保持现状：别把已经显示出来的球藏了。
    // 只有明确关掉才藏。
    if (config.floatingBall === false) {
      if (ballHost) ballHost.style.display = 'none';
      return;
    }

    if (!config.floatingBall) return;

    const root = ensureBall();
    ballHost.style.display = '';
    // 页面可能切了深色主题，托盘的底色跟着重新取一次
    refreshBallBg();
    // 每次显示都按当前视口重新贴边：球可能是上个视口尺寸下创建的
    if (ballPos) ballPos = snapBallPos(ballPos);
    applyBallPos();

    const ball = root.querySelector('.ball');
    // done → 右下角勾选 tag + 外圈绿环；busy → 外圈转弧
    ball.classList.toggle('done', active);
    ball.classList.toggle('busy', ballBusy && active);
    ball.setAttribute('aria-pressed', active ? 'true' : 'false');
    // 只在图标加载失败时看得见：退回原来的「译 / 原」字样
    root.querySelector('.label').textContent = active ? '原' : '译';
    ball.title = active ? '点击还原原文（Alt+T）' : '点击翻译此页（Alt+T）';
  }

  // 球左下角的小叉：只收起球本身，翻译状态不动。
  // 偏好写进 storage（content script 有 storage 权限），不依赖 service worker——
  // SW 被挂起时消息可能失败，那样球会「点了没反应」。弹窗里的开关会跟着变成未勾选。
  function hideBall() {
    config.floatingBall = false;
    if (ballHost) ballHost.style.display = 'none';

    try {
      chrome.storage.local.get('config', (stored) => {
        const saved = { ...((stored && stored.config) || {}), floatingBall: false };
        try {
          chrome.storage.local.set({ config: saved });
        } catch {
          // 写不进去也不影响这一次隐藏
        }
      });
    } catch {
      // storage 不可用就只隐藏当前页面
    }

    const at = ballHost ? ballHost.getBoundingClientRect() : null;
    showUi('悬浮球已隐藏，扩展弹窗里可以重新打开',
      { ttl: 6000, ...(at ? { at: { x: at.left, y: at.top } } : {}) });
  }

  // ===================== 提示气泡 / 划词 =====================

  let uiHost = null;

  function ensureUi() {
    if (uiHost && uiHost.isConnected) return uiHost.shadowRoot;

    uiHost = document.createElement('div');
    uiHost.className = 'lling-ui';
    uiHost.style.cssText = 'all:initial;position:fixed;z-index:2147483647;top:0;left:0;width:0;height:0;';
    document.documentElement.appendChild(uiHost);

    const root = uiHost.attachShadow({ mode: 'open' });
    root.innerHTML = `
      <style>
        :host { all: initial; }
        .card {
          position: fixed; max-width: 360px; min-width: 220px;
          background: #212122; color: #EDEDED; border: 1px solid #3a3a3c; border-radius: 10px;
          padding: 10px 12px; font: 13px/1.6 "Microsoft YaHei UI", "Segoe UI", sans-serif;
          box-shadow: 0 8px 24px rgba(0,0,0,.45);
        }
        .head { display: flex; align-items: center; gap: 6px; margin-bottom: 6px; }
        .dot { width: 6px; height: 6px; border-radius: 50%; background: #2ED47A; }
        .title { font-size: 11px; color: #9B9B9E; letter-spacing: .2px; }
        .body { white-space: pre-wrap; word-break: break-word; max-height: 260px; overflow: auto; }
        .body.error { color: #F07A5F; }
        .foot { display: flex; gap: 8px; margin-top: 8px; }
        button {
          all: unset; cursor: pointer; font-size: 11px; color: #9B9B9E;
          padding: 2px 8px; border: 1px solid #3a3a3c; border-radius: 6px;
        }
        button:hover { color: #EDEDED; border-color: #555; }
        .card.error .dot { background: #F07A5F; }
      </style>
      <div class="card" hidden>
        <div class="head"><span class="dot"></span><span class="title">LocalLingo</span></div>
        <div class="body"></div>
        <div class="foot"><button data-act="copy">复制</button><button data-act="close">关闭</button></div>
      </div>
    `;

    const card = root.querySelector('.card');
    card.querySelector('[data-act="close"]').addEventListener('click', hideUi);
    card.querySelector('[data-act="copy"]').addEventListener('click', () => {
      navigator.clipboard.writeText(card.querySelector('.body').textContent || '').catch(() => {});
    });

    return root;
  }

  let uiTimer = null;

  function showUi(text, { error = false, at = null, loading = false, ttl = 0 } = {}) {
    const root = ensureUi();
    const card = root.querySelector('.card');

    card.hidden = false;
    card.classList.toggle('error', !!error);
    card.querySelector('.body').classList.toggle('error', !!error);
    card.querySelector('.body').textContent = text;

    const point = at || { x: window.innerWidth / 2, y: 120 };
    card.style.left = `${Math.min(Math.max(12, point.x), window.innerWidth - 380)}px`;
    card.style.top = `${Math.min(Math.max(12, point.y + 16), window.innerHeight - 200)}px`;

    if (uiTimer) clearTimeout(uiTimer);
    if (!loading) uiTimer = setTimeout(hideUi, ttl || (error ? 8000 : 12000));
  }

  function hideUi() {
    if (uiTimer) {
      clearTimeout(uiTimer);
      uiTimer = null;
    }
    if (!uiHost || !uiHost.shadowRoot) return;
    const card = uiHost.shadowRoot.querySelector('.card');
    if (card) card.hidden = true;
  }

  function notify(message, kind) {
    showUi(message, { error: kind === 'error' });
  }

  let lastMouse = { x: 0, y: 0 };
  document.addEventListener('mousedown', (event) => {
    lastMouse = { x: event.clientX, y: event.clientY };
  }, true);

  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') hideUi();
  }, true);

  async function translateSelection(text) {
    showUi('翻译中…', { at: lastMouse, loading: true });

    const response = await send({ type: 'translate.one', text });
    if (!response) {
      showUi('扩展后台没有响应，刷新页面再试', { error: true, at: lastMouse });
      return;
    }
    if (response.error) {
      showUi(response.hint || response.error, { error: true, at: lastMouse });
      return;
    }

    showUi(response.text, { at: lastMouse });
  }

  // ===================== 消息 =====================

  chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
    switch (message.type) {
      case 'translate.toggle':
        toggle().finally(() => sendResponse({ active }));
        return true;

      case 'translate.start':
        if (!active) toggle().finally(() => sendResponse({ active }));
        else sendResponse({ active });
        return true;

      case 'translate.restore':
        restore();
        sendResponse({ active: false });
        return false;

      case 'translate.selection':
        translateSelection(message.text);
        sendResponse({ ok: true });
        return false;

      case 'translate.mode':
        config.mode = message.mode === 'replace' ? 'replace' : 'bilingual';
        if (typeof message.mark === 'boolean') config.mark = message.mark;
        applyMode();
        sendResponse({ ok: true, mode: config.mode });
        return false;

      case 'status':
        sendResponse({ active, done: totalDone, planned: totalPlanned, queued: queue.length });
        return false;

      case 'ball.sync':
        void send({ type: 'config.get' }).then((cfg) => {
          if (cfg) config = { ...config, ...cfg };
          updateBall();
        });
        sendResponse({ ok: true });
        return false;

      case 'ping':
        sendResponse({ ok: true });
        return false;

      default:
        return false;
    }
  });

  // popup 里改了开关，页面这边实时跟上（不用刷新）
  try {
    chrome.storage.onChanged.addListener((changes, area) => {
      if (area !== 'local' || !changes.config) return;
      config = { ...config, ...(changes.config.newValue || {}) };
      applyMode();
      updateBall();
    });
  } catch {
    // 没有 storage 权限就只靠消息同步
  }

  // 悬浮球的开关先直接从 storage 读一次：不依赖后台，SW 没醒也能把球画出来
  loadBallPref();

  // 打开过就自动翻（设置里勾了才走这里）
  void send({ type: 'config.get' }).then((cfg) => {
    if (!cfg) return;
    config = { ...config, ...cfg };
    updateBall();

    if (config.autoTranslate && config.token) {
      setTimeout(() => {
        if (!active && document.body) void toggle();
      }, 700);
    }
  });
})();
