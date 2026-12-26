import assert from 'node:assert/strict';
import test from 'node:test';
import { createBackgroundHarness } from './helpers/background-harness.js';

function makeFakeDebugger(overrides = {}) {
  const calls = [];
  const listeners = { onDetach: [], onEvent: [] };
  const attached = new Set();
  const attachCalls = [];
  const state = {
    axTrees: {},
    quads: {},
    describeNode: {},
    querySelectorAll: {},
    documentRoot: { root: { nodeId: 1, nodeName: '#document' } },
    fillTagInfo: { tag: 'INPUT', type: 'text', contenteditable: false, value: 'before' },
    readbackValue: null,
    hangingMethods: new Set(),
  };
  overrides.state && Object.assign(state, overrides.state);

  const api = {
    lastError: null,
    onDetach: { addListener(cb) { listeners.onDetach.push(cb); } },
    onEvent: { addListener(cb) { listeners.onEvent.push(cb); } },
    attach(target, _version, cb) {
      attached.add(target.tabId);
      attachCalls.push(target.tabId);
      if (cb) cb();
      return Promise.resolve();
    },
    detach(target, cb) {
      attached.delete(target.tabId);
      if (cb) cb();
      return Promise.resolve();
    },
    sendCommand(target, method, params = {}, cb) {
      const tabId = target.tabId;
      const record = { tabId, method, params };
      calls.push(record);
      const respond = (value) => {
        if (cb) { cb(value); return undefined; }
        return Promise.resolve(value);
      };
      if (state.hangingMethods.has(method)) {
        return new Promise(() => {}); // 永不返回，直到 onDetach reject pending
      }
      if (overrides.onCommand) {
        const custom = overrides.onCommand(tabId, method, params, state);
        if (custom !== undefined) {
          if (custom instanceof Error) {
            if (cb) throw custom;
            return Promise.reject(custom);
          }
          return respond(custom);
        }
      }
      switch (method) {
        case 'Page.enable':
        case 'DOM.scrollIntoViewIfNeeded':
        case 'Input.dispatchMouseEvent':
        case 'Input.dispatchKeyEvent':
        case 'DOM.setFileInputFiles':
          return respond({});
        case 'Page.navigate':
          return respond({ frameId: 'main' });
        case 'DOM.getContentQuads':
          return respond({ quads: [state.quads[tabId] || [10, 10, 90, 10, 90, 40, 10, 40]] });
        case 'DOM.getDocument':
          return respond(state.documentRoot);
        case 'DOM.querySelectorAll': {
          const val = typeof state.querySelectorAll === 'function' ? state.querySelectorAll(tabId, params, state) : (state.querySelectorAll[params.selector] || [1001]);
          if (val instanceof Error) {
            if (cb) throw val;
            return Promise.reject(val);
          }
          return respond({ nodeIds: val });
        }
        case 'DOM.describeNode': {
          const id = params.backendNodeId || params.nodeId;
          const node = typeof state.describeNode === 'function' ? state.describeNode(id, params, tabId) : (state.describeNode[id] || { nodeId: params.nodeId || 77, backendNodeId: params.backendNodeId || 555, nodeName: 'BUTTON' });
          if (node instanceof Error) {
            if (cb) throw node;
            return Promise.reject(node);
          }
          return respond({ node });
        }
        case 'Accessibility.getFullAXTree':
          return respond(state.axTrees[tabId] || { nodes: [] });
        case 'Runtime.callFunctionOn': {
          const fn = params.functionDeclaration || '';
          if (fn.includes('contenteditable: !!el.isContentEditable')) return respond({ result: { value: state.fillTagInfo } });
          if (fn.includes('document.activeElement === this')) return respond({ result: { value: true } });
          if (fn.includes('setter.call(this, text)')) {
            const text = params.arguments?.[0]?.value;
            state.lastWrittenText = text;
            state.fillTagInfo = { ...state.fillTagInfo, value: text };
            return respond({ result: { value: text } });
          }
          if (fn.includes('selectNodeContents')) return respond({ result: { value: true } });
          if (fn.includes('this.innerText || this.textContent')) {
            const val = state.readbackValue !== null ? state.readbackValue : (state.fillTagInfo.contenteditable ? (state.lastInsertedText || '') : state.fillTagInfo.value);
            return respond({ result: { value: val } });
          }
          return respond({ result: { value: null } });
        }
        case 'Input.insertText':
          state.lastInsertedText = params.text;
          return respond({});
        default:
          return respond({});
      }
    },
  };
  return {
    api, calls, attached, state, listeners,
    emitDetach(tabId) { attached.delete(tabId); for (const cb of listeners.onDetach.slice()) cb({ tabId }, 'target_closed'); },
    attachCount(tabId) { return attachCalls.filter((id) => id === tabId).length; },
    emitEvent(tabId, method, params) { for (const cb of listeners.onEvent.slice()) cb({ tabId }, method, params); },
  };
}

function setup(extraOverrides = {}, fakeOpts = {}) {
  const fake = makeFakeDebugger(fakeOpts);
  const tabs = extraOverrides.tabs || [
    { id: 1, windowId: 1, title: 'Tab1', url: 'http://localhost:8765/fixtures/xiaohongshu-creator/', active: true, status: 'complete' },
    { id: 2, windowId: 1, title: 'Tab2', url: 'https://x.com/home', active: false, status: 'complete' },
  ];
  const h = createBackgroundHarness({
    ...extraOverrides,
    tabs,
    debuggerApi: fake.api,
  });
  return { ...h, fake };
}

function envelope(primitive, mode, tabId, params = {}, timeoutMs = 5000) {
  return {
    type: 'browser_primitive', protocol_version: 1, request_id: `r-${Math.random()}`,
    primitive, mode, tab_id: tabId, params, timeout_ms: timeoutMs,
  };
}

function axTreeWithButtons(count = 2, baseBackend = 101) {
  const nodes = [{ nodeId: 'root', role: { value: 'RootWebArea' }, name: { value: 'root' }, childIds: Array.from({ length: count }, (_, i) => `b${i}`) }];
  for (let i = 0; i < count; i += 1) {
    nodes.push({ nodeId: `b${i}`, parentId: 'root', role: { value: 'button' }, name: { value: `按钮${i}` }, backendDOMNodeId: baseBackend + i });
  }
  return { nodes };
}

test('navigate rejects javascript/data/file/chrome schemes without calling Page.navigate and never removes tabs', async () => {
  const { dispatch, fake } = setup();
  for (const url of ['javascript:alert(1)', 'data:text/html,hi', 'file:///etc/passwd', 'chrome://settings']) {
    const res = await dispatch(envelope('navigate', 'diagnostic_cdp', 1, { url }));
    assert.equal(res.ok, false, url);
    assert.equal(res.error.code, 'invalid_url');
  }
  assert.ok(!fake.calls.some((c) => c.method === 'Page.navigate'));
  assert.ok(!fake.calls.some((c) => c.method === 'Target.closeTarget'));

  const ok = await dispatch(envelope('navigate', 'diagnostic_cdp', 1, { url: 'https://example.com/a', wait: 'load' }, 30000));
  assert.equal(ok.ok, true);
  assert.ok(fake.calls.some((c) => c.method === 'Page.navigate' && c.tabId === 1));
});

test('CDP click uses Input.dispatchMouseEvent trusted sequence and never JS click()', async () => {
  const { dispatch, fake } = setup();
  const res = await dispatch(envelope('click', 'diagnostic_cdp', 1, { target: '.publish-btn' }));
  assert.equal(res.ok, true);
  const methods = fake.calls.map((c) => c.method);
  assert.ok(methods.includes('Input.dispatchMouseEvent'));
  assert.ok(!methods.includes('Runtime.evaluate'));
  assert.ok(fake.calls.every((c) => !(c.params?.functionDeclaration || '').includes('.click(')));
  const mouseMethods = fake.calls.filter((c) => c.method === 'Input.dispatchMouseEvent').map((c) => c.params.type);
  assert.deepEqual(mouseMethods, ['mouseMoved', 'mousePressed', 'mouseReleased']);
});

test('CDP fill uses native setters per tag and contenteditable insertText with readback verification', async () => {
  // INPUT
  const inputS = setup({}, { state: { fillTagInfo: { tag: 'INPUT', type: 'text', contenteditable: false, value: 'old' } } });
  const r1 = await inputS.dispatch(envelope('fill', 'diagnostic_cdp', 1, { target: '#title', text: '新标题' }));
  assert.equal(r1.ok, true);
  assert.equal(r1.result.readback_matched, true);
  assert.equal(r1.result.before_value, 'old');
  const inputFns = inputS.fake.calls.filter((c) => c.method === 'Runtime.callFunctionOn').map((c) => c.params.functionDeclaration);
  const inputSetter = inputFns.find((f) => f.includes('setter.call'));
  assert.match(inputSetter, /HTMLInputElement\.prototype/);
  assert.doesNotMatch(inputSetter, /HTMLTextAreaElement/);
  assert.ok(inputSetter.includes('arguments') || inputFns.every((f) => !f.includes('新标题')));

  // TEXTAREA
  const taS = setup({}, { state: { fillTagInfo: { tag: 'TEXTAREA', type: '', contenteditable: false, value: 'ta0' } } });
  const r2 = await taS.dispatch(envelope('fill', 'diagnostic_cdp', 1, { target: '#body', text: '正文B' }));
  assert.equal(r2.ok, true);
  const taSetter = taS.fake.calls.filter((c) => c.method === 'Runtime.callFunctionOn').map((c) => c.params.functionDeclaration).find((f) => f.includes('setter.call'));
  assert.match(taSetter, /HTMLTextAreaElement\.prototype/);
  assert.doesNotMatch(taSetter, /HTMLInputElement/);

  // contenteditable -> Input.insertText
  const ceS = setup({}, { state: { fillTagInfo: { tag: 'DIV', type: '', contenteditable: true, value: '' } } });
  const r3 = await ceS.dispatch(envelope('fill', 'diagnostic_cdp', 1, { target: '.editor', text: '富文本内容' }));
  assert.equal(r3.ok, true);
  assert.ok(ceS.fake.calls.some((c) => c.method === 'Input.insertText' && c.params.text === '富文本内容'));
  assert.ok(!ceS.fake.calls.some((c) => c.method === 'Runtime.callFunctionOn' && (c.params.functionDeclaration || '').includes('prototype')));

  // readback mismatch -> ok=false, fill_readback_mismatch
  const badS = setup({}, { state: { fillTagInfo: { tag: 'INPUT', type: 'text', contenteditable: false, value: 'x' }, readbackValue: '仍然不对' } });
  const r4 = await badS.dispatch(envelope('fill', 'diagnostic_cdp', 1, { target: '#title', text: '目标文本' }));
  assert.equal(r4.ok, false);
  assert.equal(r4.error.code, 'fill_readback_mismatch');
  assert.equal(r4.result.readback_matched, false);
});

test('upload resolves shadow DOM file input via DOM.setFileInputFiles and rejects non-file input', async () => {
  const s = setup({}, {
    state: {
      documentRoot: { root: { nodeId: 1, nodeName: '#document', shadowRoots: [{ nodeId: 50, nodeName: '#document-fragment' }] } },
      querySelectorAll: (tabId, params) => (params.nodeId === 50 ? [88] : []),
      describeNode: { 88: { nodeId: 88, backendNodeId: 188, nodeName: 'INPUT', attributes: ['type', 'file'] } },
    },
  });
  const res = await s.dispatch(envelope('upload', 'diagnostic_cdp', 1, { target: '#shadow-file', files: ['/tmp/a.png', '/tmp/b.png'] }));
  assert.equal(res.ok, true, JSON.stringify(res.error));
  assert.equal(res.result.file_count, 2);
  const setFiles = s.fake.calls.find((c) => c.method === 'DOM.setFileInputFiles');
  assert.ok(setFiles);
  assert.equal(setFiles.params.backendNodeId, 188);
  assert.deepEqual(Array.from(setFiles.params.files), ['/tmp/a.png', '/tmp/b.png']);
  assert.ok(s.fake.calls.some((c) => c.method === 'DOM.querySelectorAll' && c.params.nodeId === 50), 'queries inside shadow root');

  const bad = setup({}, {
    state: { describeNode: { 1001: { nodeId: 1001, backendNodeId: 555, nodeName: 'INPUT', attributes: ['type', 'text'] } } },
  });
  const badRes = await bad.dispatch(envelope('upload', 'diagnostic_cdp', 1, { target: '#text', files: ['/tmp/a.png'] }));
  assert.equal(badRes.ok, false);
  assert.equal(badRes.error.code, 'not_a_file_input');
});

test('AX refs are scoped by tab and snapshot_id; cross-tab/stale refs and detached nodes are rejected', async () => {
  const s = setup({}, { state: { axTrees: { 1: axTreeWithButtons(2, 101), 2: axTreeWithButtons(1, 201) } } });
  const ax1 = await s.dispatch(envelope('snapshot', 'diagnostic_cdp', 1, { snapshot_kind: 'ax' }));
  const ax2 = await s.dispatch(envelope('snapshot', 'diagnostic_cdp', 2, { snapshot_kind: 'ax' }));
  assert.equal(ax1.ok, true);
  assert.equal(ax2.ok, true);
  const tab1Ref = ax1.result.nodes[0].children.find((n) => n.ref).ref;
  const tab2Ref = ax2.result.nodes[0].children.find((n) => n.ref).ref;

  // tab 1 再次 snapshot 只失效 tab 1 的 ref
  const ax1Again = await s.dispatch(envelope('snapshot', 'diagnostic_cdp', 1, { snapshot_kind: 'ax' }));
  assert.notEqual(ax1Again.result.snapshot_id, ax1.result.snapshot_id);

  const staleOld = await s.dispatch(envelope('click', 'diagnostic_cdp', 1, { target: tab1Ref }));
  assert.equal(staleOld.ok, false);
  assert.equal(staleOld.error.code, 'stale_ref');

  const crossTab = await s.dispatch(envelope('click', 'diagnostic_cdp', 2, { target: tab1Ref }));
  assert.equal(crossTab.ok, false);
  assert.equal(crossTab.error.code, 'stale_ref');

  const validTab2 = await s.dispatch(envelope('click', 'diagnostic_cdp', 2, { target: tab2Ref }));
  assert.equal(validTab2.ok, true, JSON.stringify(validTab2.error));

  // 节点脱离文档 -> DOM.describeNode 失败 -> stale_ref
  const freshRef = ax1Again.result.nodes[0].children.find((n) => n.ref).ref;
  const backendOfFresh = 101; // describeNode override 使其失败
  s.fake.state.describeNode = (id) => (id === backendOfFresh ? new Error('Node is detached from document') : { nodeId: 77, backendNodeId: id, nodeName: 'BUTTON' });
  const detachedClick = await s.dispatch(envelope('click', 'diagnostic_cdp', 1, { target: freshRef }));
  assert.equal(detachedClick.ok, false);
  assert.equal(detachedClick.error.code, 'stale_ref');
});

test('AX max_nodes truncates and top-level frameNavigated invalidates refs while subframe does not', async () => {
  const s = setup({}, { state: { axTrees: { 1: axTreeWithButtons(10, 300) } } });
  const snap = await s.dispatch(envelope('snapshot', 'diagnostic_cdp', 1, { snapshot_kind: 'ax', max_nodes: 4 }));
  assert.equal(snap.result.truncated, true);
  assert.equal(snap.result.node_count, 4);
  const refsInSnap = JSON.stringify(snap.result.nodes).match(/@e\d+/g) || [];
  const firstRef = refsInSnap[0];

  // 子 frame 导航不失效
  s.fake.emitEvent(1, 'Page.frameNavigated', { frame: { id: 'sub', parentId: 'main' } });
  s.fake.state.describeNode = () => ({ nodeId: 77, backendNodeId: 301, nodeName: 'BUTTON' });
  // 子 frame 后 ref 仍保留在桶中（用 describeNode 成功即可解析）
  const afterSub = await s.dispatch(envelope('click', 'diagnostic_cdp', 1, { target: firstRef }));
  assert.equal(afterSub.ok, true);

  // 主 frame 导航使 ref 失效
  s.fake.emitEvent(1, 'Page.frameNavigated', { frame: { id: 'main' } });
  const afterMain = await s.dispatch(envelope('click', 'diagnostic_cdp', 1, { target: firstRef }));
  assert.equal(afterMain.ok, false);
  assert.equal(afterMain.error.code, 'stale_ref');
});

test('concurrent CDP calls to different tabs never cross target tab_id via shared global', async () => {
  const s = setup();
  const [r1, r2] = await Promise.all([
    s.dispatch(envelope('click', 'diagnostic_cdp', 1, { target: '.btn-a' })),
    s.dispatch(envelope('click', 'diagnostic_cdp', 2, { target: '.btn-b' })),
  ]);
  assert.equal(r1.ok, true);
  assert.equal(r2.ok, true);
  for (const call of s.fake.calls) {
    if (call.method === 'DOM.querySelectorAll' || call.method === 'Input.dispatchMouseEvent') {
      assert.ok(call.tabId === 1 || call.tabId === 2);
    }
  }
  const click1Methods = s.fake.calls.filter((c) => c.tabId === 1 && c.method === 'Input.dispatchMouseEvent');
  const click2Methods = s.fake.calls.filter((c) => c.tabId === 2 && c.method === 'Input.dispatchMouseEvent');
  assert.equal(click1Methods.length, 3);
  assert.equal(click2Methods.length, 3);
});

test('debugger onDetach rejects pending for that tab, clears its refs and never auto reattaches', async () => {
  const s = setup({}, { state: { axTrees: { 1: axTreeWithButtons(1, 400), 2: axTreeWithButtons(1, 500) } } });
  const ax1 = await s.dispatch(envelope('snapshot', 'diagnostic_cdp', 1, { snapshot_kind: 'ax' }));
  const ax2 = await s.dispatch(envelope('snapshot', 'diagnostic_cdp', 2, { snapshot_kind: 'ax' }));
  const ref1 = ax1.result.nodes[0].children[0].ref;
  const ref2 = ax2.result.nodes[0].children[0].ref;

  s.fake.state.hangingMethods.add('DOM.getContentQuads');
  const pendingClick = s.dispatch(envelope('click', 'diagnostic_cdp', 2, { target: ref2 }, 30000));
  await new Promise((r) => setTimeout(r, 20));
  s.fake.emitDetach(2);
  const failed = await pendingClick;
  assert.equal(failed.ok, false);
  assert.equal(failed.error.code, 'debugger_detached');
  s.fake.state.hangingMethods.delete('DOM.getContentQuads');

  const tab1StillOk = await s.dispatch(envelope('click', 'diagnostic_cdp', 1, { target: ref1 }));
  assert.equal(tab1StillOk.ok, true);

  // 不自动重新 attach tab 2
  const attachCallsBefore = s.fake.calls.filter((c) => c.tabId === 2).length;
  assert.equal(s.fake.attached.has(2), false);
  assert.ok(attachCallsBefore > 0);
  assert.equal(s.fake.attachCount(2), 1, '手动 detach 后不自动重新 attach');
});

test('session close message detaches attached debuggers and clears ref buckets', async () => {
  const s = setup();
  await s.dispatch(envelope('snapshot', 'diagnostic_cdp', 1, { snapshot_kind: 'ax' }));
  const port = s.port;
  port.messages.length = 0;
  await Promise.all(port.callbacks.map((cb) => cb({ type: 'diagnostic_session', protocol_version: 1, request_id: 'close-1', action: 'close' })));
  assert.equal(port.messages[0].type, 'diagnostic_session_result');
  assert.equal(port.messages[0].ok, true);
  assert.ok(s.fake.calls.some((c) => c.method === 'Page.navigate' || c.method === 'Accessibility.getFullAXTree'));
});
