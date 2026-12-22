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
