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
      const text = normalize(group.parts.join(' '));
      if (text.length < 2 || !hasLetter(text)) continue;
      if (looksLikeTarget(text, config.target)) continue;

      const plan = { nodes: group.nodes, kind: group.kind, text };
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
  function wrapNodes(nodes) {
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
  function insertInlineAfterLast(nodes, translation, anchor) {
    wrapNodes(nodes);

    const inline = document.createElement('font');
    inline.className = 'lling-tr';
    inline.textContent = translation;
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

  function insertInlineInPlace(textNode, translation, anchor) {
    const parent = textNode.parentNode;
    if (!parent) return;

    const pair = document.createElement('font');
    pair.className = 'lling-pair';

    const orig = document.createElement('span');
    orig.className = 'lling-orig';

    const tr = document.createElement('font');
    tr.className = 'lling-tr';
    tr.textContent = translation;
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

    // 模型原样返回（"C#"、"MIT"、网址这类）就别插了，
    // 否则双语模式下会变成 "C# C#"，纯属噪音
    if (translation.trim() === target.text.trim()) return;

    // 「文字 + 一串头像」的标签（GitHub 的 Built by）：译文要裹着头像，
    // 变成「由 ●●●● 构成」。模型没给省略号占位就整段跳过——
    // 翻成「由……构建 ●●●●」或者让译文独占一行，都不如不翻。
    const media = anchor.querySelectorAll('img, svg, canvas');
    if (kind === 'inline' && media.length >= 2 && target.text.length <= 40) {
      const parts = splitPlaceholder(translation);
      if (!parts) return;

      wrapNodes(nodes);
      insertAround(anchor, parts[0], outermostChild(anchor, media[0]), 'before');
      insertAround(anchor, parts[1], outermostChild(anchor, media[media.length - 1]), 'after');
      return;
    }

    // 模型用省略号占位、但这里没有头像可裹（头像在锚点外面），
    // 插进去就是「由...构建」——这种残句不如不翻，和沉浸式翻译的处理一致
    if (kind === 'inline' && target.text.length <= 40 && splitPlaceholder(translation)) return;

    // 文字整个落在链接里（`📖 Readme` 这种图标 + 标题、整段就是一个链接的提交信息）：
    // 译文要插进链接内部并保持行内，否则块级译文会在链接后面另起一行，
    // 图标被单独留在上一行。插在链接里也顺带解决了「译文不可点」的问题。
    const linkOwner = nodes.length > 0 && nodes[0].parentElement
      ? nodes[0].parentElement.closest('a[href]')
      : null;

    if (linkOwner && anchor.contains(linkOwner) && nodes.every((n) => linkOwner.contains(n))) {
      if (nodes.length === 1) {
        insertInlineInPlace(nodes[0], translation, anchor);
        return;
      }

      // 链接里有多个文本节点（图标是文字而非 svg 时会这样）：
      // 行内插在最后一个原文节点后面，仍然留在链接内部
      insertInlineAfterLast(nodes, translation, anchor);
      return;
    }

    // 「图标 + 数字 + 单词」这种短标签（GitHub 侧栏的 `33.9k stars`）：
    // 文本都躺在行内元素里、整体很短，块级译文会另起一行、把图标单独留在上一行。
    if (nodes.length > 0 && nodes.every((n) => n.parentElement !== anchor) && target.text.length <= 40) {
      insertInlineAfterLast(nodes, translation, anchor);
      return;
    }

    // 行内语境：原地包一层，把「原文 + 译文」塞进同一个盒子。
    // 关键是不要在 flex 容器里凑出第二个条目——GitHub 那行是 flex-wrap，
    // 多一个 item 就会把头像挤到下一行，译文自己顶到上面。
    if (kind === 'inline' && nodes.length === 1 && nodes[0].parentNode) {
      const inlineNode = insertInlineInPlace(nodes[0], translation, anchor);
      if (inlineNode) {
        const label = usableLinks(anchor).map(linkLabel).find((t) => t && translation.includes(t));
        if (label) buildLinkedContent(inlineNode, translation, [{ find: label, link: usableLinks(anchor).find((a) => linkLabel(a) === label) }]);
      }
      return;
    }

    wrapNodes(nodes);

    const node = document.createElement('font');
    node.className = 'lling-tr';
    // 行内译文不加前导空格：空格的宽度也会撑宽标题（flex-wrap 的头部会因此换行），
    // 间距交给 CSS 的 margin-left，原文被隐藏时那个 margin 也会一并去掉
    node.textContent = translation;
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

    // 段落里的链接：让译文自己带上链接，而不是在旁边另起一段文字
    const links = usableLinks(anchor);
    if (links.length > 0) {
      const verbatim = links
        .map((a) => ({ find: linkLabel(a), link: a }))
        .filter((c) => c.find && translation.includes(c.find));

      if (verbatim.length > 0) buildLinkedContent(node, translation, verbatim);

      const missing = links.filter((a) => !translation.includes(linkLabel(a)));
      if (missing.length > 0) {
        // 整段就是这条链接（提交信息那种）：整句译文直接做成链接
        if (links.length === 1 && missing.length === 1 && target.text.trim() === linkLabel(links[0])) {
          buildLinkedContent(node, translation, [{ find: translation, link: links[0] }]);
        } else {
          void refineLinks(node, anchor, translation, verbatim);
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

  function loadBallPos() {
    try {
      chrome.storage.local.get('ballPos', (stored) => {
        const pos = stored && stored.ballPos;
        if (pos && Number.isFinite(pos.left) && Number.isFinite(pos.top)) {
          ballPos = pos;
          applyBallPos();
        }
      });
    } catch {
      // storage 不可用就待在默认位置
    }
  }

  function applyBallPos() {
    if (!ballHost) return;

    if (ballPos) {
      ballHost.style.left = `${ballPos.left}px`;
      ballHost.style.top = `${ballPos.top}px`;
      ballHost.style.right = 'auto';
      ballHost.style.bottom = 'auto';
    } else {
      ballHost.style.left = 'auto';
      ballHost.style.top = 'auto';
      ballHost.style.right = '16px';
      ballHost.style.bottom = '16px';
    }
  }

  function ensureBall() {
    if (ballHost && ballHost.isConnected) return ballRoot;

    ballHost = document.createElement('div');
    ballHost.className = 'lling-ui lling-ball';
    ballHost.style.cssText = 'all:initial;position:fixed;z-index:2147483645;width:36px;height:36px;';
    document.documentElement.appendChild(ballHost);

    ballRoot = ballHost.attachShadow({ mode: 'open' });
    ballRoot.innerHTML = `
      <style>
        :host { all: initial; }
        .ball {
          position: relative; width: 100%; height: 100%; box-sizing: border-box; border-radius: 50%;
          display: grid; place-items: center; cursor: pointer;
          background: #26262a; color: #EDEDED; border: 1px solid #3f3f46;
          box-shadow: 0 6px 18px rgba(0, 0, 0, .28);
          font: 600 13px/1 "Microsoft YaHei UI", "Segoe UI", sans-serif;
          user-select: none; touch-action: none;
        }
        .ball:hover { border-color: #6b6b74; }
        .ball.done { background: #1d6f47; border-color: #2ED47A; }
        .ball.busy { border-color: #2ED47A; box-shadow: 0 0 0 2px rgba(46, 212, 122, .18); }
        .ball.busy .label { animation: lling-spin 1.1s linear infinite; }
        @keyframes lling-spin { to { transform: rotate(360deg); } }
      </style>
      <div class="ball" role="button" tabindex="0" title="Alt+T 也可以">
        <span class="label">译</span>
      </div>
    `;

    const ball = ballRoot.querySelector('.ball');
    applyBallPos();

    let dragging = false;
    let moved = false;
    let startX = 0;
    let startY = 0;
    let originX = 0;
    let originY = 0;

    ball.addEventListener('pointerdown', (event) => {
      dragging = true;
      moved = false;
      startX = event.clientX;
      startY = event.clientY;

      const rect = ball.getBoundingClientRect();
      originX = rect.left;
      originY = rect.top;

      ball.setPointerCapture(event.pointerId);
    });

    ball.addEventListener('pointermove', (event) => {
      if (!dragging) return;

      const dx = event.clientX - startX;
      const dy = event.clientY - startY;
      if (Math.abs(dx) > 3 || Math.abs(dy) > 3) moved = true;
      if (!moved) return;

      const left = Math.min(Math.max(4, originX + dx), window.innerWidth - 44);
      const top = Math.min(Math.max(4, originY + dy), window.innerHeight - 44);
      ballPos = { left: Math.round(left), top: Math.round(top) };
      applyBallPos();
    });

    ball.addEventListener('pointerup', (event) => {
      if (!dragging) return;
      dragging = false;
      ball.releasePointerCapture(event.pointerId);

      if (moved) {
        try {
          chrome.storage.local.set({ ballPos });
        } catch {
          // 存不下就算了
        }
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

  // 悬浮球状态跟翻译状态绑定：译 → 原，进行中带一点转圈
  function updateBall() {
    if (!config.floatingBall) {
      if (ballHost) ballHost.style.display = 'none';
      return;
    }

    const root = ensureBall();
    ballHost.style.display = '';

    const ball = root.querySelector('.ball');
    ball.classList.toggle('done', active);
    ball.classList.toggle('busy', ballBusy && active);
    root.querySelector('.label').textContent = active ? '原' : '译';
    ball.title = active ? '点击还原原文（Alt+T）' : '点击翻译此页（Alt+T）';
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

  function showUi(text, { error = false, at = null, loading = false } = {}) {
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
    if (!loading) uiTimer = setTimeout(hideUi, error ? 8000 : 12000);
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
