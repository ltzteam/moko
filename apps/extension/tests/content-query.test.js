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
