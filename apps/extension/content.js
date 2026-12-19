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

function readValue(element, rule) {
  if (rule === 'text') return element.innerText;
  if (rule === 'value' || (rule === 'auto' && element.matches('input,textarea'))) {
    return element.value ?? '';
  }
  if (element.matches('[contenteditable="true"]')) {
    if (element.children.length > 0) {
      return Array.from(element.children).map((child) => child.innerText).join('\n');
    }
    return element.innerText;
  }
  return element.innerText || '';
}

function snapshot(element, index, query) {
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
    multiple: element.matches('input[type="file"]') ? element.multiple : null,
    safe: element.isConnected && (!query?.exclude || !element.closest(query.exclude)),
    attributes,
  };
}

function queryElements(selectors) {
  return selectors.flatMap((query) => {
    try {
      return Array.from(document.querySelectorAll(query.selector))
        .map((element, index) => snapshot(element, index, query));
    } catch {
      return [];
    }
  });
}

function readStorage(keys) {
  const values = {};
  for (const key of keys || []) {
    try { values[key] = localStorage.getItem(key) || ''; } catch { values[key] = ''; }
  }
  return values;
}

function observe(requestId, query) {
  const effectiveQuery = query || { selectors: [], storage_keys: [] };
  const elements = effectiveQuery.selectors?.length
    ? queryElements(effectiveQuery.selectors)
    : Array.from(document.querySelectorAll(OBSERVED_ELEMENTS)).map((element, index) => snapshot(element, index));
  const dialogText = Array.from(document.querySelectorAll('dialog,[role="dialog"]'))
    .map((dialog) => dialog.innerText.trim()).filter(Boolean).join('\n').slice(0, 2000);
  const alert = document.querySelector('[role="alert"]');
  const alertText = alert ? alert.innerText.trim().slice(0, 500) : '';
  const submissionSucceeded = document.body.dataset.mokoSubmissionSucceeded === 'true' ||
    /发布成功|提交成功|post was sent|posted successfully/i.test(alertText);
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
  if (message.type !== 'moko.observe') return false;
  sendResponse(observe(message.request_id, message.query));
  return false;
});
