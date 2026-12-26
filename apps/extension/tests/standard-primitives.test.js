import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';
import { createBackgroundHarness } from './helpers/background-harness.js';

function envelope(primitive, overrides = {}) {
  return {
    type: 'browser_primitive', protocol_version: 1, request_id: 'p-1',
    primitive, mode: 'standard', tab_id: 1, params: {}, timeout_ms: 5000, ...overrides,
  };
}

test('selector snapshot passes include_hit and Shadow DOM query through content script and returns structured errors', async () => {
  const sent = [];
  const h = createBackgroundHarness({
    tabsSendMessage: async (tabId, msg) => {
      sent.push({ tabId, msg });
      return {
        type: 'observation', protocol_version: 1, request_id: msg.request_id,
        observation: { url: 'http://localhost:8765/fixtures/local-editor.html', title: 'fixture', elements: [{ key: 'fixture.title', visible: true, enabled: true, safe: true, hit: true }], page_state: {} },
      };
    },
  });
  const ok = await h.dispatch(envelope('snapshot', {
    params: { snapshot_kind: 'selectors', query: { selectors: [{ key: 'fixture.title', selector: '[data-moko-key="title"]' }] } },
  }));
  assert.equal(ok.ok, true);
  assert.equal(sent[0].tabId, 1);
  assert.equal(sent[0].msg.query.include_hit, true);
  assert.equal(ok.result.snapshot_kind, 'selectors');
  assert.equal(ok.result.elements[0].hit, true);

  const badCss = await h.dispatch(envelope('snapshot', {
    extra: 1,
    params: { query: { selectors: [{ key: 'bad', selector: '' }] } },
    extraGlobals: undefined,
  }));
  assert.equal(badCss.ok, false);
  assert.equal(badCss.error.code, 'invalid_selector');

  const axInStandard = await h.dispatch(envelope('snapshot', { params: { snapshot_kind: 'ax' } }));
  assert.equal(axInStandard.ok, false);
  assert.equal(axInStandard.error.code, 'unsupported_mode');

  const disconnectedScript = createBackgroundHarness({
    tabsSendMessage: async () => { throw new Error('Could not establish connection. Receiving end does not exist.'); },
  });
  const csMissing = await disconnectedScript.dispatch(envelope('snapshot', {
    params: { query: { selectors: [{ key: 'k', selector: 'body' }] } },
  }));
  assert.equal(csMissing.ok, false);
  assert.equal(csMissing.error.code, 'content_script_unavailable');
  assert.ok(csMissing.error.message.length > 0);
});

test('content.js include_hit computes read-only elementFromPoint containment without moving mouse or mutating DOM', async () => {
  const contentSource = await readFile(new URL('../content.js', import.meta.url), 'utf8');
  let listener;
  const target = {
    tagName: 'DIV', id: 'ok-btn', innerText: '确定', textContent: '确定', value: undefined, disabled: false, isConnected: true, labels: [],
    style: { display: 'block', visibility: 'visible' },
    getAttribute(name) { return name === 'id' ? 'ok-btn' : null; },
    matches(sel) { return sel.includes('button') || sel.includes('div'); },
    getBoundingClientRect() { return { x: 10, y: 20, width: 80, height: 30, top: 20, left: 10, bottom: 50, right: 90 }; },
    contains(el) { return el === this; },
    getRootNode() { return documentObj; },
  };
  const documentObj = {
    activeElement: null,
    body: { dataset: {} },
    querySelectorAll() { return [target]; },
    querySelector() { return null; },
    elementFromPoint() { return target; },
    contains() { return true; },
  };
  const windowObj = {
    innerWidth: 800, innerHeight: 600,
    getComputedStyle() { return target.style; },
    getSelection() { return { rangeCount: 0 }; },
  };
  vm.runInNewContext(contentSource, {
    chrome: { runtime: { onMessage: { addListener(cb) { listener = cb; } } } },
    document: documentObj, window: windowObj, location: { href: 'http://localhost/test' },
    localStorage: { getItem() { return ''; } },
    ShadowRoot: function ShadowRoot() {},
  });
  let legacyResp;
  listener({ type: 'moko.observe', request_id: '1', query: { selectors: [{ key: 'k', selector: 'button' }] } }, null, (r) => { legacyResp = r; });
  assert.equal(legacyResp.observation.elements[0].hit, undefined, 'legacy observe must not add hit field unless requested');

  let resp;
  listener({ type: 'moko.observe', request_id: '2', query: { selectors: [{ key: 'k', selector: 'button' }], include_hit: true } }, null, (r) => { resp = r; });
  assert.equal(resp.observation.elements[0].hit, true);
});

test('wait_for returns matched on 3rd poll and timeout includes last observation summary', async () => {
  let calls = 0;
  const h = createBackgroundHarness({
    tabsSendMessage: async (tabId, msg) => {
      calls += 1;
      const visible = calls >= 3;
      return {
        observation: {
          url: 'http://localhost:8765/fixtures/xiaohongshu-creator/',
          page_state: {},
          elements: [{ key: '__wf_probe', visible, enabled: true, safe: true, text: visible ? '出现啦' : '' }],
        },
      };
    },
  });
  const ok = await h.dispatch(envelope('wait_for', {
    params: { condition: { kind: 'selector', selector: '.ready', state: 'visible' }, timeout_ms: 2000, poll_interval_ms: 10 },
  }));
  assert.equal(ok.ok, true);
  assert.equal(ok.result.matched, true);
  assert.ok(calls >= 3);
  assert.equal(typeof ok.result.elapsed_ms, 'number');

  calls = 0;
  const timeoutHarness = createBackgroundHarness({
    tabsSendMessage: async () => ({
      observation: { url: 'http://localhost/page', page_state: { challenge: true }, elements: [] },
    }),
  });
  const timeout = await timeoutHarness.dispatch(envelope('wait_for', {
    params: { condition: { kind: 'selector', selector: '.never', state: 'exists' }, timeout_ms: 80, poll_interval_ms: 20 },
  }));
  assert.equal(timeout.ok, false);
  assert.equal(timeout.error.code, 'wait_timeout');
  assert.ok(timeout.error.details);
  assert.equal(timeout.error.details.match_count, 0);
  assert.equal(timeout.error.details.last_observation.url_path, '/page');
});

test('standard screenshot enforces budget, saves payload or reports permission error', async () => {
  const hugeBase64 = 'A'.repeat(950000);
  const h = createBackgroundHarness({
    extraGlobals: {
      __mokoReencodeImage: async (b64, _mime, scale) => ({ base64: 'B'.repeat(Math.floor(700000 * scale * scale)), width: Math.round(1200 * scale), height: Math.round(800 * scale) }),
    },
  });
  h.chrome.tabs.captureVisibleTab = async () => `data:image/jpeg;base64,${hugeBase64}`;
  const ok = await h.dispatch(envelope('screenshot', { params: { format: 'jpeg', quality: 75 } }));
  assert.equal(ok.ok, true);
  assert.ok(ok.result.data_base64.length <= 700000);
  assert.ok(ok.result.byte_count > 0);

  const failH = createBackgroundHarness({
    extraGlobals: { __mokoReencodeImage: async () => ({ base64: hugeBase64, width: 1200, height: 800 }) },
  });
  failH.chrome.tabs.captureVisibleTab = async () => `data:image/jpeg;base64,${hugeBase64}`;
  const tooBig = await failH.dispatch(envelope('screenshot', { params: {} }));
  assert.equal(tooBig.ok, false);
  assert.equal(tooBig.error.code, 'screenshot_too_large');
  assert.ok(hugeBase64.length < 1024 * 1024);

  const permH = createBackgroundHarness();
  permH.chrome.tabs.captureVisibleTab = async () => { throw new Error('Either the "<all_urls>" or "activeTab" permission is required.'); };
  const perm = await permH.dispatch(envelope('screenshot', { params: {} }));
  assert.equal(perm.ok, false);
  assert.equal(perm.error.code, 'screenshot_permission_unavailable');
  assert.match(perm.error.message, /CDP/);
});
