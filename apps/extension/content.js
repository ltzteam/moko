const OBSERVED_ELEMENTS = [
  '[data-moko-key]',
  'input',
  'textarea',
  'button',
  '[contenteditable="true"]',
  '[role="button"]',
  '[role="textbox"]',
  'dialog',
  '[role="dialog"]',
  '[role="alert"]',
].join(',');

function roleOf(element) {
  if (element.getAttribute('role')) return element.getAttribute('role');
  if (element.matches('textarea')) return 'textbox';
  if (element.matches('input')) return element.type === 'file' ? 'file' : 'textbox';
  if (element.matches('button')) return 'button';
  if (element.matches('[contenteditable="true"]')) return 'textbox';
  return null;
}

function labelOf(element) {
  const aria = element.getAttribute('aria-label');
  if (aria) return aria;
  if (element.labels && element.labels.length > 0) {
    return Array.from(element.labels).map((label) => label.innerText).join(' ');
  }
  return element.getAttribute('placeholder') || element.innerText || '';
}

function isFocused(element) {
  return document.activeElement === element;
}

function caretAtEnd(element) {
  if (!isFocused(element)) return false;
  const selection = window.getSelection();
  if (!selection || selection.rangeCount === 0) return false;
  const caret = selection.getRangeAt(0);
  if (!element.contains(caret.endContainer)) return false;
  const remainder = document.createRange();
  remainder.selectNodeContents(element);
  remainder.setStart(caret.endContainer, caret.endOffset);
  return remainder.toString().length === 0;
}

function caretBounds(element) {
  if (!isFocused(element)) return null;
  const selection = window.getSelection();
  if (!selection || selection.rangeCount === 0) return null;
  const caret = selection.getRangeAt(0);
  if (!element.contains(caret.endContainer)) return null;
  const range = document.createRange();
  range.setStart(caret.endContainer, caret.endOffset);
  range.setEnd(caret.endContainer, caret.endOffset);
  const rect = range.getBoundingClientRect();
  if (rect.width === 0 && rect.height === 0) return null;
  return { x: rect.x, y: rect.y, width: rect.width, height: rect.height };
}

function readValue(element, rule) {
  if (rule === 'text') return element.innerText;
  if (rule === 'value' || (rule === 'auto' && element.matches('input,textarea'))) {
    return element.value ?? '';
  }
  if (element.matches('[contenteditable="true"]')) {
    // Twitter Draft.js 的 contenteditable 直接子节点只有一个 <div data-contents="true"> 包裹层，
    // 真实段落块在 div[data-block="true"] 上；空块含 <br> 时 textContent 为空字符串，统一返回 '' 由段落间 \n 拼接。
    const draftBlocks = element.querySelectorAll
      ? Array.from(element.querySelectorAll('div[data-block="true"]'))
      : [];
    if (draftBlocks.length > 0) {
      return draftBlocks.map((block) => block.textContent === '' ? '' : block.innerText).join('\n');
    }
    if (element.children.length > 0) {
      // ProseMirror 的空段落通过 <br> 撑高，innerText 会额外读出一个换行；
      // 段落之间已经由 join('\n') 分隔，空段落本身不应再贡献换行。
      return Array.from(element.children).map((child) => child.textContent === '' ? '' : child.innerText).join('\n');
    }
    return element.innerText;
  }
  return element.innerText || '';
}

function composedClosest(element, selector) {
  for (let node = element; node;) {
    if (node.matches?.(selector)) return node;
    const root = node.getRootNode?.();
    node = node.parentElement || root?.host || null;
  }
  return null;
}

function snapshot(element, index, query, includeHit = false) {
  const bounds = element.getBoundingClientRect();
  const style = window.getComputedStyle(element);
  const role = roleOf(element);
  const label = labelOf(element).trim().slice(0, 200);
  const attributes = {};
  for (const name of query?.attributes || []) {
    const value = element.getAttribute(name);
    if (value !== null) attributes[name] = value;
  }
  return {
    key: query?.key || element.getAttribute('data-moko-key') || `${role || 'element'}:${label}:${index}`,
    role,
    text: label || null,
    value: readValue(element, query?.read || 'auto'),
    bounds: {
      x: bounds.x,
      y: bounds.y,
      width: bounds.width,
      height: bounds.height,
    },
    visible:
      style.display !== 'none' &&
      style.visibility !== 'hidden' &&
      bounds.width > 0 &&
      bounds.height > 0 &&
      bounds.bottom > 0 &&
      bounds.right > 0 &&
      bounds.top < window.innerHeight &&
      bounds.left < window.innerWidth,
    enabled:
      !element.disabled &&
      element.getAttribute('aria-disabled') !== 'true',
    focused: isFocused(element),
    caret_at_end: caretAtEnd(element),
    caret_bounds: caretBounds(element),
    multiple: element.matches('input[type="file"]') ? element.multiple : null,
    safe: element.isConnected && (!query?.exclude || !composedClosest(element, query.exclude)),
    attributes,
    ...(includeHit ? { hit: readOnlyCenterHit(element, bounds) } : {}),
  };
}

function querySelectorAllDeep(selector, root = document) {
  const elements = Array.from(root.querySelectorAll(selector));
  for (const element of Array.from(root.querySelectorAll('*'))) {
    if (element.shadowRoot) elements.push(...querySelectorAllDeep(selector, element.shadowRoot));
  }
  return elements;
}

function rawQueryElements(selectors) {
  return selectors.flatMap((query) => {
    try {
      return querySelectorAllDeep(query.selector).map((element) => ({ element, query }));
    } catch {
      return [];
    }
  });
}

function queryElements(selectors, includeHit = false) {
  return rawQueryElements(selectors)
    .map(({ element, query }, index) => snapshot(element, index, query, includeHit));
}

// 只读命中判定：不移动鼠标、不修改 DOM，仅检查候选中心点的 elementFromPoint 包含关系。
function readOnlyCenterHit(element, bounds) {
  const x = bounds.x + bounds.width / 2;
  const y = bounds.y + bounds.height / 2;
  if (bounds.width <= 0 || bounds.height <= 0) return false;
  const hit = deepElementFromPoint(x, y);
  return hit ? composedContains(element, hit) : false;
}

function composedContains(parent, child) {
  for (let node = child; node;) {
    if (node === parent) return true;
    const root = node.getRootNode();
    node = node.parentElement || (root instanceof ShadowRoot ? root.host : null);
  }
  return false;
}

function deepElementFromPoint(x, y) {
  let root = document;
  for (;;) {
    const hit = root.elementFromPoint(x, y);
    if (!hit) return null;
    if (!hit.shadowRoot) return hit;
    root = hit.shadowRoot;
  }
}

function hitTest(message) {
  const [target, rawIndex] = String(message.target).split('#');
  const indexed = rawIndex === undefined ? null : Number(rawIndex);
  let candidates = rawQueryElements(message.query?.selectors || [])
    .map((entry, index) => ({ ...entry, index }))
    .filter(({ query }) => query.key === target)
    .filter(({ element, query }) => {
      const item = snapshot(element, 0, query);
      return item.visible && item.enabled && item.safe;
    });
  const exact = indexed === null ? candidates : candidates.filter(({ index }) => index === indexed);
  // 同一查询里其他 selector 匹配数变化会挪动扁平 index；若该 key 恰好只有一个可用元素则兜底到唯一候选，
  // 最终仍严格通过下方 bounds 与 elementFromPoint 包含关系校验，不会点错元素。
  const chosen = exact.length === 1 ? exact : (candidates.length === 1 ? candidates : []);
  if (chosen.length !== 1) return false;
  const { element, query } = chosen[0];
  const item = snapshot(element, 0, query);
  const x = Number(message.point?.x);
  const y = Number(message.point?.y);
  if (!Number.isFinite(x) || !Number.isFinite(y) ||
      x < item.bounds.x - 1 || x > item.bounds.x + item.bounds.width + 1 ||
      y < item.bounds.y - 1 || y > item.bounds.y + item.bounds.height + 1) return false;
  const hit = deepElementFromPoint(x, y);
  return hit ? composedContains(element, hit) : false;
}

function readStorage(keys) {
  const values = {};
  for (const key of keys || []) {
    try { values[key] = localStorage.getItem(key) || ''; } catch { values[key] = ''; }
  }
  return values;
}

function isVisibleDialog(element) {
  const bounds = element.getBoundingClientRect();
  const style = window.getComputedStyle(element);
  return style.display !== 'none' && style.visibility !== 'hidden' && style.opacity !== '0' && bounds.width > 0 && bounds.height > 0;
}

function observe(requestId, query) {
  const effectiveQuery = query || { selectors: [], storage_keys: [] };
  const elements = effectiveQuery.selectors?.length
    ? queryElements(effectiveQuery.selectors, effectiveQuery.include_hit === true)
    : Array.from(document.querySelectorAll(OBSERVED_ELEMENTS)).map((element, index) => snapshot(element, index));
  const isComposerDialog = (dialog) =>
    typeof dialog.querySelector === 'function' &&
    (Boolean(dialog.querySelector('[data-testid="tweetTextarea_0"]')) ||
      Boolean(dialog.querySelector('[data-testid="app-bar-close"]')));
  const dialogText = Array.from(document.querySelectorAll('dialog,[role="dialog"]'))
    .filter(isVisibleDialog)
    .filter((dialog) => !isComposerDialog(dialog))
    .map((dialog) => dialog.innerText.trim()).filter(Boolean).join('\n').slice(0, 2000);
  const isVisibleNotice = (element) => {
    if (typeof element.getBoundingClientRect !== 'function') return true;
    const bounds = element.getBoundingClientRect();
    const style = window.getComputedStyle(element);
    return style.display !== 'none' && style.visibility !== 'hidden' &&
      bounds.width > 2 && bounds.height > 2 && bounds.bottom > 0 && bounds.right > 0 &&
      bounds.top < window.innerHeight && bounds.left < window.innerWidth;
  };
  const alertText = Array.from(document.querySelectorAll('[role="alert"]'))
    .filter(isVisibleNotice)
    .filter((element) => typeof element.closest !== 'function' || !element.closest('[data-testid="toast"]'))
    .map((element) => (element.innerText || '').trim()).filter(Boolean).join('\n').slice(0, 500);
  const toastText = Array.from(document.querySelectorAll('[data-testid="toast"]'))
    .filter(isVisibleNotice)
    .map((element) => (element.innerText || '').trim()).filter(Boolean).join('\n');
  const submissionSucceeded = document.body.dataset.mokoSubmissionSucceeded === 'true' ||
    /发布成功|提交成功|post was sent|posted successfully/i.test(alertText + '\n' + toastText);
  return {
    type: 'observation',
    protocol_version: 1,
    request_id: requestId,
    observation: {
      url: location.href,
      title: document.title,
      captured_at: new Date().toISOString(),
      elements,
      query: effectiveQuery,
      storage: readStorage(effectiveQuery.storage_keys),
      page_state: {
        published: document.body.dataset.mokoPublished === 'true',
        submission_succeeded: submissionSucceeded,
        dialog_text: dialogText,
        error: submissionSucceeded ? '' : alertText,
        challenge: /验证码|安全验证|verify|captcha/i.test(dialogText),
      },
      viewport: {
        width: window.innerWidth,
        height: window.innerHeight,
      },
      window: {
        screen_x: window.screenX,
        screen_y: window.screenY,
        outer_width: window.outerWidth,
        outer_height: window.outerHeight,
        inner_width: window.innerWidth,
        inner_height: window.innerHeight,
        device_pixel_ratio: window.devicePixelRatio,
      },
    },
  };
}

chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  if (message.type === 'moko.hit_test') {
    sendResponse({
      type: 'hit_test',
      protocol_version: 1,
      request_id: message.request_id,
      hit: hitTest(message),
    });
    return false;
  }
  if (message.type !== 'moko.observe') return false;
  sendResponse(observe(message.request_id, message.query));
  return false;
});
