# 扩展的端到端自测

不用手点，直接驱动一个无头 Chrome：装扩展、写配置、翻测试页、比对 DOM、出截图。
跑完会打印每段的原文/译文对照，以及「仅译文」模式与「还原」的检查结果。

## 前置

1. LocalLingo 在跑（接口默认 5180，令牌在设置 → 浏览器接口里）；
2. 起一个静态服务把测试页发出来；Chrome 与 Node 22+（脚本用了全局 `WebSocket`）。

## 跑

```bash
# 1. 起测试页（换到本目录）
python -m http.server 8765 --bind 127.0.0.1

# 2. 起无头 Chrome。注意 Chrome 137+ 已经忽略 --load-extension，
#    所以这里靠 CDP 的 Extensions.loadUnpacked 装扩展，必须带 --enable-unsafe-extension-debugging
"/c/Program Files/Google/Chrome/Application/chrome.exe" \
  --headless=new --disable-gpu --enable-unsafe-extension-debugging \
  --user-data-dir=/tmp/lling-profile --remote-debugging-port=9224 \
  http://127.0.0.1:8765/index.html

# 3. 装扩展（返回扩展 id）
CDP_PORT=9224 node load-extension.mjs

# 4. 跑测试（EXT_ID 用上一步返回的 id，令牌从设置里复制）
CDP_PORT=9224 EXT_ID=<id> LLING_TOKEN=<token> node e2e.mjs

# 5. 关掉测试浏览器
CDP_PORT=9224 node close-browser.mjs
```

`e2e.mjs` 期望的结果：译文 ≥ 18 条、5 个容器的**宽度零变化**、flex/grid 里没有译文、
`pre` / `button` 未被翻译、3 个药丸各一条译文、`li` 里译文排在嵌套列表之前、
「只看译文」高度接近原始高度且 `.lling-src` 为 `display:none`、还原后 DOM 零残留。

宽度差超过 1.5px、flex/grid 被塞译文、pre/button 被动过，脚本会直接 `exit 1`。

## 行内标签还原的回归测试（不依赖真实模型）

```bash
node extension/test/markup.mjs
```

自带一切：一个假翻译接口（占 5180，返回「每个词换成『译』、占位符原样保留、连代码内容也照翻」
的伪译文，模拟真实模型最常见的两种毛病）、一个 fixture 页面、自己起无头 Chrome 装扩展。

断言的是**结构**，不是文案：译文里 `<code>` 必须是原文、`<a href>` 一个不少且顺序对得上、
`<strong>` 还在、占位符不能漏进 DOM、代码不能被顶到段首、横排标题里不能多出一份链接、
模型吞掉占位符时退回纯文本、`<pre>` 不动、还原后 `innerHTML` 与原文逐字节一致。
跑完出 `shot-markup.png`。

## 两个坑

- **content script 在隔离世界**：页面主世界的 `window` 上看不到它的变量，只能看共享的 DOM
  （`.lling-tr`），或者从 service worker 侧 `chrome.tabs.sendMessage` 探活。
- **MV3 service worker 空闲 30 秒会被回收**：目标从 `/json/list` 里消失。要接着测就重新 `load-extension.mjs`。
- 没有 `tabs` 权限时 `tab.url` 是空的，拿标签页 id 要用 `chrome.tabs.query({active:true,currentWindow:true})`
  并先把页面提到前台。
