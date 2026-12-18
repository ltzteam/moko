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

function snapshot(element, index) {
  const bounds = element.getBoundingClientRect();
  const style = window.getComputedStyle(element);
  const role = roleOf(element);
  const label = labelOf(element).trim().slice(0, 200);
  return {
    key: element.getAttribute('data-moko-key') || `${role || 'element'}:${label}:${index}`,
    role,
    text: label || null,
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
  };
}

function observe(requestId) {
  const elements = Array.from(document.querySelectorAll(OBSERVED_ELEMENTS));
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
      elements: elements.map(snapshot),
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
  sendResponse(observe(message.request_id));
  return false;
});
