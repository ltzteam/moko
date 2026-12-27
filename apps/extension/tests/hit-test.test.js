import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';

const source = await readFile(new URL('../content.js', import.meta.url), 'utf8');

test('hit-test accepts only the unique element under the target point', () => {
  const button = {
    innerText: '发布',
    disabled: false,
    isConnected: true,
    children: [],
    labels: [],
    getAttribute() { return null; },
    matches(selector) { return selector === 'button'; },
    closest() { return null; },
    getBoundingClientRect() { return { x: 100, y: 100, width: 80, height: 40, top: 100, left: 100, right: 180, bottom: 140 }; },
  };
  let listener;
  const rootDoc = {};
  const document = {
    activeElement: null,
    body: { dataset: {} },
    querySelectorAll(selector) { return selector === '.publish' ? [button] : []; },
    querySelector() { return null; },
    elementFromPoint(x, y) { return x >= 100 && x <= 180 && y >= 100 && y <= 140 ? button : null; },
  };
  vm.runInNewContext(source, {
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://creator.xiaohongshu.com/publish/publish' },
    window: {
      innerWidth: 800,
      innerHeight: 600,
      getComputedStyle() { return { display: 'block', visibility: 'visible' }; },
    },
  });
  let response;
  listener({
    type: 'moko.hit_test', request_id: 'request-1', target: 'xhs.publish', point: { x: 140, y: 120 },
    query: { selectors: [{ key: 'xhs.publish', selector: '.publish', read: 'text' }] },
  }, null, (value) => { response = value; });
  assert.equal(response.hit, true);

  listener({
    type: 'moko.hit_test', request_id: 'request-2', target: 'xhs.publish', point: { x: 110, y: 130 },
    query: { selectors: [{ key: 'xhs.publish', selector: '.publish', read: 'text' }] },
  }, null, (value) => { response = value; });
  assert.equal(response.hit, true, 'off-center points inside the element are valid');

  listener({
    type: 'moko.hit_test', request_id: 'request-3', target: 'xhs.publish', point: { x: 99, y: 130 },
    query: { selectors: [{ key: 'xhs.publish', selector: '.publish', read: 'text' }] },
  }, null, (value) => { response = value; });
  assert.equal(response.hit, false, 'points outside the element are rejected');
});

test('hit-test tolerates flat-index drift for a unique key while rejecting covered points', () => {
  function makeEl(keyAttr, x, y, w, h) {
    return {
      innerText: '', disabled: false, isConnected: true, children: [], labels: [],
      getAttribute() { return null; },
      matches(s) { return s === keyAttr; },
      closest() { return null; },
      parentElement: null,
      getRootNode() { return rootDoc; },
      getBoundingClientRect() { return { x, y, width: w, height: h, top: y, left: x, right: x + w, bottom: y + h }; },
    };
  }
  const container = makeEl('#noteContainer', 0, 0, 800, 800);
  const input = makeEl('#content-textarea', 500, 600, 200, 40);
  const overlay = makeEl('.floating-overlay', 500, 600, 200, 40);
  container.contains = (n) => n === container || n === input || n.parentNode === container;
  input.parentElement = container;
  let overlaying = false;
  let listener;
  const rootDoc = {};
  const document = {
    activeElement: null,
    body: { dataset: {} },
    querySelectorAll(selector) {
      if (selector.includes('noteContainer') && !selector.includes('content-textarea')) return [container];
      if (selector.includes('content-textarea')) return [input];
      return [];
    },
    querySelector() { return null; },
    elementFromPoint(x, y) {
      if (x < 500 || x > 700 || y < 600 || y > 640) return container;
      return overlaying ? overlay : input;
    },
  };
  vm.runInNewContext(source, {
    ShadowRoot: function ShadowRoot() {},
    chrome: { runtime: { onMessage: { addListener(callback) { listener = callback; } } } },
    document,
    location: { href: 'https://www.xiaohongshu.com/explore/abc' },
    window: {
      innerWidth: 1440, innerHeight: 900,
      getComputedStyle() { return { display: 'block', visibility: 'visible' }; },
    },
  });

  const selectors = [
    { key: 'xhs.other', selector: '#noteContainer' },
    { key: 'xhs.input', selector: '#content-textarea' },
  ];
  // 传入 #0（原 flat index），虽然 #0 现在对应另一个 selector 的元素，但该 key 只有唯一可用元素且命中点在内部 -> 应通过
  let response;
  listener({ type: 'moko.hit_test', request_id: 'r1', target: 'xhs.input#0', point: { x: 600, y: 620 }, query: { selectors } }, null, (v) => { response = v; });
  assert.equal(response.hit, true, 'unique key falls back to unique candidate despite flat index drift');

  // 有浮层覆盖在点击点上（elementFromPoint 返回非子元素的 overlay）-> 必须拒绝，绝不点错
  overlaying = true;
  listener({ type: 'moko.hit_test', request_id: 'r2', target: 'xhs.input#0', point: { x: 600, y: 620 }, query: { selectors } }, null, (v) => { response = v; });
  assert.equal(response.hit, false, 'covered point is still rejected by elementFromPoint containment');
});
