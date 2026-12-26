import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';
import { createBackgroundHarness } from './helpers/background-harness.js';
import { makeFakeDebugger } from './helpers/fake-debugger.js';

function setupNetwork(extra = {}, fakeOpts = {}) {
  const fake = makeFakeDebugger(fakeOpts);
  const tabs = [
    { id: 1, windowId: 1, title: 'T1', url: 'http://localhost:8765/fixtures/twitter/', active: true, status: 'complete' },
    { id: 2, windowId: 1, title: 'T2', url: 'https://x.com/home', active: false, status: 'complete' },
  ];
  const h = createBackgroundHarness({ ...extra, tabs, debuggerApi: fake.api });
  return { ...h, fake };
}

function env(primitive, tabId, params, mode = 'diagnostic_cdp') {
  return { type: 'browser_primitive', protocol_version: 1, request_id: 'r-' + Math.random(), primitive, mode, tab_id: tabId, params, timeout_ms: 5000 };
}

function reqEvent(requestId, url, method = 'GET', type = 'XHR') {
  return {
    requestId, timestamp: Date.now() / 1000, type,
    request: { url, method, headers: { Cookie: 'session_cookie_SUPER_SECRET', Authorization: 'Bearer TOKEN_SUPER_SECRET' } },
  };
}

test('network start/list isolates tabs, filters URLs/methods and redacts query values and headers', async () => {
  const s = setupNetwork();
  const start = await s.dispatch(env('network', 1, { cmd: 'start', url_includes: ['/api/'], methods: ['GET'] }));
  assert.equal(start.ok, true, JSON.stringify(start.error));

  s.fake.emitEvent(1, 'Network.requestWillBeSent', reqEvent('req1', 'https://api.example.com/api/feed?token=secret-token-123&uid=42'));
  s.fake.emitEvent(1, 'Network.requestWillBeSent', reqEvent('req2', 'https://api.example.com/api/write', 'POST'));
  s.fake.emitEvent(1, 'Network.requestWillBeSent', reqEvent('req3', 'https://static.example.com/app.js'));
  s.fake.emitEvent(2, 'Network.requestWillBeSent', reqEvent('req-t2', 'https://api.example.com/api/other'));
  s.fake.emitEvent(1, 'Network.responseReceived', { requestId: 'req1', timestamp: Date.now() / 1000, type: 'XHR', response: { status: 200, mimeType: 'application/json', headers: { 'Set-Cookie': 'x=1' } } });

  const list1 = await s.dispatch(env('network', 1, { cmd: 'list' }));
  assert.equal(list1.ok, true);
  assert.equal(list1.result.active, true);
  assert.equal(list1.result.entries.length, 1);
  const item = list1.result.entries[0];
  assert.equal(item.request_id, 'req1');
  assert.equal(item.status, 200);
  assert.ok(item.path.includes('token=<redacted>') && item.path.includes('uid=<redacted>'));
  const rawJson = JSON.stringify(list1.result);
  assert.ok(!rawJson.includes('secret-token-123'));
  assert.ok(!rawJson.includes('Cookie'));
  assert.ok(!rawJson.includes('cookie'));
  assert.ok(!rawJson.includes('Authorization'));
  assert.ok(!rawJson.includes('Set-Cookie'));

  // tab 2 不能看到 tab 1 的请求，也不能用 tab 2 detail tab 1 的 request_id
  const list2 = await s.dispatch(env('network', 2, { cmd: 'list' }));
  assert.equal(list2.result.entries.length, 0);
  const crossDetail = await s.dispatch(env('network', 2, { cmd: 'detail', request_id: 'req1', include_body: true }));
  assert.equal(crossDetail.ok, false);
  assert.equal(crossDetail.error.code, 'network_request_not_found');

  // detail 默认不取 body
  const detailMeta = await s.dispatch(env('network', 1, { cmd: 'detail', request_id: 'req1' }));
  assert.equal(detailMeta.result.include_body, false);
  assert.ok(!s.fake.calls.some((c) => c.method === 'Network.getResponseBody'));
});

test('network ring buffer max_entries, dropped_count and 15min TTL', async () => {
  const s = setupNetwork();
  await s.dispatch(env('network', 1, { cmd: 'start', url_includes: [], max_entries: 3 }));
  for (let i = 0; i < 5; i += 1) {
    s.fake.emitEvent(1, 'Network.requestWillBeSent', reqEvent(`r${i}`, `http://localhost:8765/api/${i}`, 'GET', 'Fetch'));
  }
  const list = await s.dispatch(env('network', 1, { cmd: 'list' }));
  assert.equal(list.result.entries.length, 3);
  assert.equal(list.result.dropped_count, 2);
  assert.ok(!list.result.entries.some((e) => e.request_id === 'r0'));

  // 直接在模块工厂注入可控 now 时钟验证 15 分钟 TTL
  let clock = 1_000_000;
  const netSource = readFileSync(new URL('../cdp-network.js', import.meta.url), 'utf8');
  const sandbox = {};
  vm.runInNewContext(netSource, sandbox);
  const sentMethods = [];
  const observer = sandbox.createNetworkObserver({}, {
    ensureAttached: async () => ({}),
    now: () => clock,
    sendCdp: async (_tid, method) => { sentMethods.push(method); return {}; },
  });
  await observer.handle(9, { cmd: 'start' }, {});
  observer.onEvent(9, 'Network.requestWillBeSent', { requestId: 't0', timestamp: 1, request: { url: 'http://localhost/api/a', method: 'GET' }, type: 'XHR' });
  clock += 16 * 60 * 1000;
  const afterTtl = await observer.handle(9, { cmd: 'list' }, {});
  assert.equal(afterTtl.entries.length, 0);
});

test('network cache settings default off and restore on stop and simulated onDetach', async () => {
  const s = setupNetwork();
  await s.dispatch(env('network', 1, { cmd: 'start', url_includes: ['/api'] }));
  assert.ok(!s.fake.calls.some((c) => c.method === 'Network.setCacheDisabled' && c.params.cacheDisabled === true));

  await s.dispatch(env('network', 2, { cmd: 'start', url_includes: ['/api'], disable_cache: true }));
  assert.ok(s.fake.calls.some((c) => c.method === 'Network.setCacheDisabled' && c.tabId === 2 && c.params.cacheDisabled === true));

  const stop = await s.dispatch(env('network', 2, { cmd: 'stop' }));
  assert.equal(stop.ok, true);
  assert.equal(stop.result.stopped, true);
  assert.ok(s.fake.calls.some((c) => c.method === 'Network.setCacheDisabled' && c.tabId === 2 && c.params.cacheDisabled === false));
  assert.ok(s.fake.calls.some((c) => c.method === 'Network.disable' && c.tabId === 2));

  // tab 1 重新带 disable_cache 抓包 -> onDetach 模拟 detach 恢复 false 并清理缓冲
  await s.dispatch(env('network', 1, { cmd: 'start', disable_cache: true }));
  s.fake.calls.length = 0;
  s.fake.emitDetach(1);
  await new Promise((r) => setTimeout(r, 20));
  assert.ok(s.fake.calls.some((c) => c.method === 'Network.setCacheDisabled' && c.tabId === 1 && c.params.cacheDisabled === false), 'detach 后恢复 cacheDisabled=false');
  const afterList = await s.dispatch(env('network', 1, { cmd: 'list' }));
  assert.equal(afterList.result.active, false);
  assert.equal(afterList.result.entries.length, 0);

  // 拒绝非法 cmd 与 network 在非 CDP 模式
  const badCmd = await s.dispatch(env('network', 2, { cmd: 'intercept', rules: [] }));
  assert.equal(badCmd.ok, false);
  assert.equal(badCmd.error.code, 'invalid_network_cmd');
  const stdMode = await s.dispatch(env('network', 2, { cmd: 'start' }, 'standard'));
  assert.equal(stdMode.ok, false);
  assert.equal(stdMode.error.code, 'unsupported_mode');
  assert.ok(!s.fake.calls.some((c) => c.method.startsWith('Fetch.')));
});

test('network detail truncates text body, masks sensitive JSON top-level keys and omits binary bodies', async () => {
  const fakeOpts = {
    onCommand: (tabId, method, params, state) => {
      if (method !== 'Network.getResponseBody') return undefined;
      if (params.requestId === 'img') return { body: 'iVBORw0KGgoAAAAA', base64Encoded: true };
      if (params.requestId === 'long') return { body: 'x'.repeat(5000), base64Encoded: false };
      return {
        body: JSON.stringify({ token: 'tok-SECRET', session_id: 'sess-SECRET', user: 'alice', nested: { token: 'inner-kept-only-top-level-mask' } }),
        base64Encoded: false,
      };
    },
  };
  const s = setupNetwork({}, fakeOpts);
  await s.dispatch(env('network', 1, { cmd: 'start', url_includes: [], max_body_bytes: 1024 }));
  for (const id of ['json1', 'long', 'img']) {
    s.fake.emitEvent(1, 'Network.requestWillBeSent', reqEvent(id, `http://localhost/api/${id}`));
    s.fake.emitEvent(1, 'Network.responseReceived', { requestId: id, timestamp: Date.now() / 1000, type: 'XHR', response: { status: 200, mimeType: id === 'img' ? 'image/png' : 'application/json' } });
  }

  const detail = await s.dispatch(env('network', 1, { cmd: 'detail', request_id: 'json1', include_body: true }));
  assert.equal(detail.ok, true, JSON.stringify(detail));
  assert.ok(detail.result.body.includes('<redacted>'));
  assert.ok(!detail.result.body.includes('tok-SECRET'));
  assert.ok(!detail.result.body.includes('sess-SECRET'));

  const longDetail = await s.dispatch(env('network', 1, { cmd: 'detail', request_id: 'long', include_body: true }));
  assert.ok(longDetail.result.body.length <= 1024);
  assert.equal(longDetail.result.truncated, true);

  const imgDetail = await s.dispatch(env('network', 1, { cmd: 'detail', request_id: 'img', include_body: true }));
  assert.equal(imgDetail.result.body_omitted, true);
  assert.equal(imgDetail.result.body, undefined);
  assert.ok(imgDetail.result.byte_size > 0);
});

test('CDP evaluate uses Runtime.evaluate returnByValue/awaitPromise, truncates at 256 KiB and reports exceptions', async () => {
  const s = setupNetwork({}, {
    onCommand: (tabId, method, params) => {
      if (method !== 'Runtime.evaluate') return undefined;
      if (params.expression.includes('throw')) return { exceptionDetails: { text: 'Uncaught', exception: { description: 'Error: boom' } } };
      if (params.expression.includes('big')) return { result: { value: 'a'.repeat(300 * 1024) } };
      return { result: { value: { answer: 42 } } };
    },
  });
  const noToken = await s.dispatch(env('evaluate', 1, { expression: '1+41' }));
  assert.equal(noToken.ok, false);
  assert.equal(noToken.error.code, 'developer_script_not_allowed');
  const ok = await s.dispatch(env('evaluate', 1, { expression: '1+41', diagnostic_confirmation_token: 'server-tok' }));
  assert.equal(ok.ok, true);
  assert.deepEqual(ok.result.value, { answer: 42 });
  const call = s.fake.calls.find((c) => c.method === 'Runtime.evaluate');
  assert.equal(call.params.returnByValue, true);
  assert.equal(call.params.awaitPromise, true);

  const big = await s.dispatch(env('evaluate', 1, { expression: 'big()', diagnostic_confirmation_token: 'server-tok' }));
  assert.equal(big.ok, true);
  assert.equal(big.result.truncated, true);
  assert.ok(big.result.value.length <= 256 * 1024);

  const err = await s.dispatch(env('evaluate', 1, { expression: 'throw new Error()', diagnostic_confirmation_token: 'server-tok' }));
  assert.equal(err.ok, false);
  assert.equal(err.error.code, 'js_exception');
  assert.ok(err.error.message.includes('boom'));

  const stdEval = await s.dispatch(env('evaluate', 1, { expression: '1' }, 'standard'));
  assert.equal(stdEval.ok, false);
  assert.equal(stdEval.error.code, 'unsupported_mode');

  // 白名单验证：绝不包含 Fetch 拦截方法
  const tools = s.context.createCdpTools(s.chrome);
  assert.ok(!tools.allowedCdpMethods.some((m) => m.startsWith('Fetch.')));
  assert.ok(tools.allowedCdpMethods.includes('Network.getResponseBody'));
});
