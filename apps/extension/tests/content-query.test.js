import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';

const source = await readFile(new URL('../content.js', import.meta.url), 'utf8');

test('hidden dialogs do not trigger guards while visible verification still does', () => {
  const hidden = {
    innerText: '安全验证', style: { display: 'none', visibility: 'visible' },
    getBoundingClientRect() { return { width: 0, height: 0 }; },
  };
  const visible = {
    innerText: '安全验证', style: { display: 'grid', visibility: 'visible' },
    getBoundingClientRect() { return { width: 400, height: 300 }; },
  };
  let listener;
  const document = {
    activeElement: null,
    body: { dataset: {} },
    querySelectorAll(selector) { return selector === 'dialog,[role="dialog"]' ? [hidden] : []; },
    querySelector() { return null; },
  };
  const context = {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'http://localhost/mock' },
    localStorage: { getItem() { return ''; } },
    window: {
      innerWidth: 800, innerHeight: 600,
      getComputedStyle(element) { return element.style; },
      getSelection() { return { rangeCount: 0 }; },
    },
  };
  vm.runInNewContext(source, context);
  let response;
  listener({ type: 'moko.observe', request_id: 'hidden', query: {} }, null, value => { response = value; });
  assert.equal(response.observation.page_state.dialog_text, '');
  assert.equal(response.observation.page_state.challenge, false);

  document.querySelectorAll = selector => selector === 'dialog,[role="dialog"]' ? [visible] : [];
  listener({ type: 'moko.observe', request_id: 'visible', query: {} }, null, value => { response = value; });
  assert.equal(response.observation.page_state.dialog_text, '安全验证');
  assert.equal(response.observation.page_state.challenge, true);
});

test('contenteditable empty paragraphs preserve blank lines without extra readback newlines', () => {
  const body = {
    innerText: '第一段\n\n第二段',
    children: [
      { innerText: '第一段', textContent: '第一段' },
      { innerText: '\n', textContent: '' },
      { innerText: '第二段', textContent: '第二段' },
    ],
    disabled: false,
    isConnected: true,
    labels: [],
    getAttribute(name) { return name === 'role' ? 'textbox' : null; },
    matches(selector) { return selector === '[contenteditable="true"]'; },
    closest() { return null; },
    getBoundingClientRect() { return { x: 10, y: 10, width: 400, height: 200, top: 10, left: 10, right: 410, bottom: 210 }; },
  };
  let listener;
  const document = {
    activeElement: null,
    body: { dataset: {} },
    querySelectorAll(selector) { return selector === '.body' ? [body] : []; },
    querySelector() { return null; },
  };
  vm.runInNewContext(source, {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://creator.xiaohongshu.com/publish/publish' },
    localStorage: { getItem() { return ''; } },
    window: {
      innerWidth: 800,
      innerHeight: 600,
      getComputedStyle() { return { display: 'block', visibility: 'visible' }; },
      getSelection() { return { rangeCount: 0 }; },
    },
  });
  let response;
  listener({
    type: 'moko.observe',
    request_id: 'request-body',
    query: { selectors: [{ key: 'xhs.body', selector: '.body', read: 'paragraphs' }] },
  }, null, (value) => { response = value; });

  assert.equal(response.observation.elements[0].value, '第一段\n\n第二段');
});

test('selector exclusions include disabled shadow hosts', () => {
  const host = { matches(selector) { return selector === '[submit-disabled="true"]'; } };
  const root = { host };
  const button = {
    innerText: '发布', textContent: '发布', children: [], labels: [],
    disabled: false, isConnected: true, parentElement: null,
    getRootNode() { return root; },
    getAttribute(name) { return name === 'role' ? 'button' : null; },
    matches(selector) { return selector === 'button'; },
    closest() { return null; },
    getBoundingClientRect() { return { x: 10, y: 10, width: 100, height: 40, top: 10, left: 10, right: 110, bottom: 50 }; },
  };
  let listener;
  const document = {
    activeElement: null,
    body: { dataset: {} },
    querySelectorAll(selector) { return selector === '.publish' ? [button] : []; },
    querySelector() { return null; },
  };
  vm.runInNewContext(source, {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://creator.xiaohongshu.com/publish/publish' },
    localStorage: { getItem() { return ''; } },
    window: {
      innerWidth: 800, innerHeight: 600,
      getComputedStyle() { return { display: 'block', visibility: 'visible' }; },
      getSelection() { return { rangeCount: 0 }; },
    },
  });
  let response;
  listener({
    type: 'moko.observe', request_id: 'disabled-host',
    query: { selectors: [{ key: 'xhs.publish', selector: '.publish', read: 'text', exclude: '[submit-disabled="true"]' }] },
  }, null, (value) => { response = value; });

  assert.equal(response.observation.elements[0].safe, false);
});

test('contenteditable observation includes the actual caret bounds', () => {
  const caret = { endContainer: null, endOffset: 1 };
  const body = {
    innerText: '正文', textContent: '正文', children: [], labels: [],
    disabled: false, isConnected: true,
    getAttribute(name) { return name === 'role' ? 'textbox' : null; },
    matches(selector) { return selector === '[contenteditable="true"]'; },
    closest() { return null; },
    contains() { return true; },
    getBoundingClientRect() { return { x: 253, y: 291.5, width: 632, height: 486, top: 291.5, left: 253, right: 885, bottom: 777.5 }; },
  };
  caret.endContainer = body;
  let listener;
  let caretRect = { x: 253, y: 762, width: 0, height: 21 };
  const document = {
    activeElement: body,
    body: { dataset: {} },
    querySelectorAll(selector) { return selector === '.body' ? [body] : []; },
    querySelector() { return null; },
    createRange() {
      return {
        selectNodeContents() {}, setStart() {}, setEnd() {},
        toString() { return ''; },
        getBoundingClientRect() { return caretRect; },
      };
    },
  };
  vm.runInNewContext(source, {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://creator.xiaohongshu.com/publish/publish' },
    localStorage: { getItem() { return ''; } },
    window: {
      innerWidth: 1200, innerHeight: 788,
      getComputedStyle() { return { display: 'block', visibility: 'visible' }; },
      getSelection() { return { rangeCount: 1, getRangeAt() { return caret; } }; },
    },
  });
  let response;
  listener({
    type: 'moko.observe', request_id: 'caret-bounds',
    query: { selectors: [{ key: 'xhs.body', selector: '.body', read: 'paragraphs' }] },
  }, null, (value) => { response = value; });

  const element = response.observation.elements[0];
  assert.equal(element.caret_at_end, true);
  assert.equal(element.caret_bounds.y, 762);
  assert.equal(element.caret_bounds.height, 21);

  caretRect = { x: 0, y: 0, width: 0, height: 0 };
  listener({
    type: 'moko.observe', request_id: 'empty-caret-bounds',
    query: { selectors: [{ key: 'xhs.body', selector: '.body', read: 'paragraphs' }] },
  }, null, (value) => { response = value; });
  assert.equal(response.observation.elements[0].caret_bounds, null);
});

test('declarative query reads only requested fields and storage keys', () => {
  const title = {
    value: '已填写标题',
    innerText: '',
    disabled: false,
    isConnected: true,
    children: [],
    labels: [],
    getAttribute(name) { return name === 'maxlength' ? '20' : null; },
    matches(selector) { return selector === 'input'; },
    closest() { return null; },
    getBoundingClientRect() { return { x: 10, y: 10, width: 200, height: 30, top: 10, left: 10, right: 210, bottom: 40 }; },
  };
  let listener;
  const document = {
    activeElement: title,
    body: { dataset: {} },
    querySelectorAll(selector) { return selector === '.title' ? [title] : []; },
    querySelector() { return null; },
  };
  const context = {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://creator.xiaohongshu.com/publish/publish' },
    localStorage: { getItem(key) { return key === 'USER_INFO_FOR_BIZ' ? '{"userId":"test"}' : ''; } },
    window: {
      innerWidth: 800,
      innerHeight: 600,
      getComputedStyle() { return { display: 'block', visibility: 'visible' }; },
      getSelection() { return { rangeCount: 0 }; },
    },
  };
  vm.runInNewContext(source, context);
  let response;
  listener({
    type: 'moko.observe',
    request_id: 'request-1',
    query: {
      selectors: [{ key: 'xhs.title', selector: '.title', attributes: ['maxlength'], read: 'value' }],
      storage_keys: ['USER_INFO_FOR_BIZ'],
    },
  }, null, (value) => { response = value; });

  const observation = response.observation;
  assert.equal(observation.elements[0].key, 'xhs.title');
  assert.equal(observation.elements[0].value, '已填写标题');
  assert.equal(observation.elements[0].attributes.maxlength, '20');
  assert.equal(observation.storage.USER_INFO_FOR_BIZ, '{"userId":"test"}');
  assert.equal(observation.query.selectors[0].selector, '.title');
});

test('Twitter composer dialog content does not trigger dialog guards while blocking dialogs do', () => {
  const composerDialog = {
    innerText: 'verify 我的草稿正文',
    style: { display: 'block', visibility: 'visible' },
    getBoundingClientRect() { return { width: 600, height: 400 }; },
    querySelector(selector) { return selector === '[data-testid="tweetTextarea_0"]' ? {} : null; },
  };
  const blockingDialog = {
    innerText: '安全验证',
    style: { display: 'block', visibility: 'visible' },
    getBoundingClientRect() { return { width: 400, height: 300 }; },
    querySelector() { return null; },
  };
  let listener;
  const document = {
    activeElement: null,
    body: { dataset: {} },
    querySelectorAll(selector) { return selector === 'dialog,[role="dialog"]' ? [composerDialog] : []; },
    querySelector() { return null; },
  };
  const context = {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://x.com/compose/post' },
    localStorage: { getItem() { return ''; } },
    window: {
      innerWidth: 800, innerHeight: 600,
      getComputedStyle(element) { return element.style; },
      getSelection() { return { rangeCount: 0 }; },
    },
  };
  vm.runInNewContext(source, context);
  let response;
  listener({ type: 'moko.observe', request_id: 'compose', query: {} }, null, value => { response = value; });
  assert.equal(response.observation.page_state.dialog_text, '');
  assert.equal(response.observation.page_state.challenge, false);

  document.querySelectorAll = selector => selector === 'dialog,[role="dialog"]' ? [composerDialog, blockingDialog] : [];
  listener({ type: 'moko.observe', request_id: 'both', query: {} }, null, value => { response = value; });
  assert.equal(response.observation.page_state.dialog_text, '安全验证');
  assert.equal(response.observation.page_state.challenge, true);
});

test('Twitter toast provides success evidence without being reported as an error alert', () => {
  const toast = { innerText: 'Your post was sent. View', closest() { return this; } };
  const alert = { innerText: 'Your post was sent. View', closest() { return toast; } };
  let listener;
  const document = {
    activeElement: null,
    body: { dataset: {} },
    querySelectorAll(selector) {
      if (selector === '[role="alert"]') return [alert];
      if (selector === '[data-testid="toast"]') return [toast];
      return [];
    },
    querySelector() { return null; },
  };
  const context = {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://x.com/compose/post' },
    localStorage: { getItem() { return ''; } },
    window: {
      innerWidth: 800, innerHeight: 600,
      getComputedStyle() { return { display: 'block', visibility: 'visible' }; },
      getSelection() { return { rangeCount: 0 }; },
    },
  };
  vm.runInNewContext(source, context);
  let response;
  listener({ type: 'moko.observe', request_id: 'toast', query: {} }, null, value => { response = value; });
  assert.equal(response.observation.page_state.submission_succeeded, true);
  assert.equal(response.observation.page_state.error, '');
  assert.equal(response.observation.page_state.dialog_text, '');
});

test('screen-reader-only tiny alerts are ignored while visible on-screen error alerts are reported', () => {
  const hiddenAlert = {
    innerText: 'Something went wrong',
    style: { display: 'block', visibility: 'visible' },
    getBoundingClientRect() { return { width: 1, height: 1, top: 0, bottom: 1, left: -10000, right: -9999 }; },
    closest() { return null; },
  };
  const visibleAlert = {
    innerText: 'Visible error banner',
    style: { display: 'block', visibility: 'visible' },
    getBoundingClientRect() { return { width: 420, height: 50, top: 10, bottom: 60, left: 40, right: 460 }; },
    closest() { return null; },
  };
  let alerts = [hiddenAlert];
  let listener;
  const document = {
    activeElement: null,
    body: { dataset: {} },
    querySelectorAll(selector) { return selector === '[role="alert"]' ? alerts : []; },
    querySelector() { return null; },
  };
  const context = {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://x.com/home' },
    localStorage: { getItem() { return ''; } },
    window: {
      innerWidth: 1200, innerHeight: 800,
      getComputedStyle(element) { return element.style; },
      getSelection() { return { rangeCount: 0 }; },
    },
  };
  vm.runInNewContext(source, context);
  let response;
  listener({ type: 'moko.observe', request_id: 'sr', query: {} }, null, value => { response = value; });
  assert.equal(response.observation.page_state.error, '');
  assert.equal(response.observation.page_state.submission_succeeded, false);

  alerts = [hiddenAlert, visibleAlert];
  listener({ type: 'moko.observe', request_id: 'vis', query: {} }, null, value => { response = value; });
  assert.equal(response.observation.page_state.error, 'Visible error banner');
});


test('Draft.js paragraph readback reads data-block children instead of data-contents wrapper', () => {
  const wrapper = { innerText: 'WRONG-FLAT-WRAPPER-VALUE', textContent: 'wrong', children: [] };
  const blocks = [
    { textContent: '第一行', innerText: '第一行' },
    { textContent: '', innerText: '\n' }, // 空段落 <span><br data-text="true"></span>
    { textContent: '#Moko', innerText: '#Moko' },
  ];
  const editor = {
    innerText: 'IGNORED', textContent: '第一行#Moko',
    children: [wrapper], // Draft.js 的 contenteditable 直接子节点只有 data-contents 包裹层
    querySelectorAll(selector) { return selector === 'div[data-block="true"]' ? blocks : []; },
    disabled: false, isConnected: true, labels: [],
    getAttribute(name) { return name === 'contenteditable' ? 'true' : null; },
    matches(selector) { return selector === '[contenteditable="true"]'; },
    getBoundingClientRect() { return { x: 10, y: 10, width: 400, height: 200, top: 10, left: 10, right: 410, bottom: 210 }; },
  };
  let listener;
  const document = {
    activeElement: editor,
    body: { dataset: {} },
    querySelectorAll(selector) { return selector === '[data-testid="tweetTextarea_0"]' ? [editor] : []; },
    querySelector() { return null; },
  };
  vm.runInNewContext(source, {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://x.com/home' },
    localStorage: { getItem() { return ''; } },
    window: {
      innerWidth: 800, innerHeight: 600,
      getComputedStyle() { return { display: 'block', visibility: 'visible' }; },
      getSelection() { return { rangeCount: 0 }; },
    },
  });
  let response;
  listener({
    type: 'moko.observe', request_id: 'draftjs',
    query: { selectors: [{ key: 'twitter.body', selector: '[data-testid="tweetTextarea_0"]', read: 'paragraphs' }] },
  }, null, (value) => { response = value; });

  assert.equal(response.observation.elements[0].value, '第一行\n\n#Moko');
});


test('opacity-0 dialogs do not trigger dialog_text or challenge guards', () => {
  const fadingOut = {
    innerText: '安全验证', style: { display: 'block', visibility: 'visible', opacity: '0' },
    getBoundingClientRect() { return { width: 400, height: 300 }; },
    querySelector() { return null; },
  };
  let listener;
  const document = {
    activeElement: null, body: { dataset: {} },
    querySelectorAll(selector) { return selector === 'dialog,[role="dialog"]' ? [fadingOut] : []; },
    querySelector() { return null; },
  };
  vm.runInNewContext(source, {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document, location: { href: 'https://x.com/home' },
    localStorage: { getItem() { return ''; } },
    window: {
      innerWidth: 800, innerHeight: 600,
      getComputedStyle(element) { return element.style; },
      getSelection() { return { rangeCount: 0 }; },
    },
  });
  let response;
  listener({ type: 'moko.observe', request_id: 'fade', query: {} }, null, value => { response = value; });
  assert.equal(response.observation.page_state.dialog_text, '');
  assert.equal(response.observation.page_state.challenge, false);
});
