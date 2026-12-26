// 诊断 CDP 原语模块：仅在 background service worker 中通过 importScripts 加载。
// 所有命令经过白名单 sendCdp 发出；不暴露任何泛化 cdp(method, params) 透传，也绝不执行脚本式点击。
/* global fitImageToBudget, isCssSelectorValid */

function createCdpTools(chrome, deps = {}) {
  const ALLOWED_METHODS = new Set([
    'Accessibility.getFullAXTree',
    'Page.enable',
    'Page.navigate',
    'Page.captureScreenshot',
    'Page.getLayoutMetrics',
    'Runtime.evaluate',
    'Runtime.callFunctionOn',
    'DOM.getDocument',
    'DOM.querySelectorAll',
    'DOM.describeNode',
    'DOM.scrollIntoViewIfNeeded',
    'DOM.getContentQuads',
    'DOM.setFileInputFiles',
    'Input.dispatchMouseEvent',
    'Input.dispatchKeyEvent',
    'Input.insertText',
    'Network.enable',
    'Network.disable',
    'Network.getResponseBody',
    'Network.setCacheDisabled',
  ]);

  const INTERACTIVE_ROLES = new Set([
    'button', 'link', 'textbox', 'searchbox', 'combobox', 'checkbox', 'radio', 'switch',
    'menuitem', 'option', 'tab', 'slider', 'spinbutton', 'menuitemcheckbox', 'menuitemradio',
  ]);

  const setTimeoutFn = deps.setTimeout || setTimeout;
  const clearTimeoutFn = deps.clearTimeout || clearTimeout;
  const nowFn = deps.now || (() => Date.now());

  const attachedByExtension = new Map(); // tabId -> { attachedAt, ownerToken }
  const attachingInFlight = new Map(); // tabId -> Promise
  const refBuckets = new Map(); // tabId -> { snapshotId, createdAt, refs: Map<ref, info> }
  const pendingByTab = new Map(); // tabId -> Set<{ reject, timer }>
  const loadWaiters = new Map(); // tabId -> Set<() => void>
  let refSequence = 0;
  let snapshotSequence = 0;
  let currentOwnerToken = null;
  let networkStateHandler = deps.networkStateHandler || null;

  function codedError(code, message, retryable = false, details) {
    const err = new Error(message || code);
    err.code = code;
    err.retryable = retryable;
    if (details !== undefined) err.details = details;
    return err;
  }

  function sendCommandRaw(tabId, method, params) {
    return new Promise((resolve, reject) => {
      let settled = false;
      const ok = (value) => { if (!settled) { settled = true; resolve(value); } };
      const fail = (error) => {
        if (!settled) {
          settled = true;
          const msg = error && error.message ? error.message : String(error);
          reject(codedError('cdp_command_failed', msg, true));
        }
      };
      try {
        const maybe = chrome.debugger.sendCommand({ tabId }, method, params || {}, (result) => {
          const lastError = chrome.debugger && chrome.debugger.lastError;
          if (lastError) fail(lastError);
          else ok(result);
        });
        if (maybe && typeof maybe.then === 'function') maybe.then(ok, fail);
        else if (maybe !== undefined && chrome.debugger.sendCommand.length < 4) ok(maybe);
      } catch (error) {
        fail(error);
      }
    });
  }

  function sendCdp(tabId, method, params = {}, timeoutMs = 15000) {
    if (!ALLOWED_METHODS.has(method)) {
      return Promise.reject(codedError('cdp_method_not_allowed', `CDP 方法不在白名单：${method}`, false));
    }
    const budget = Math.min(60000, Math.max(50, Number(timeoutMs) || 15000));
    return new Promise((resolve, reject) => {
      const entry = { reject: null, timer: null };
      let settled = false;
      const cleanup = () => {
        if (entry.timer) clearTimeoutFn(entry.timer);
        const bucket = pendingByTab.get(tabId);
        if (bucket) {
          bucket.delete(entry);
          if (bucket.size === 0) pendingByTab.delete(tabId);
        }
      };
      entry.reject = (err) => {
        if (settled) return;
        settled = true;
        cleanup();
        reject(err);
      };
      entry.timer = setTimeoutFn(() => {
        if (settled) return;
        settled = true;
        cleanup();
        reject(codedError('cdp_timeout', `CDP 命令 ${method} 超时`, true));
      }, budget);
      if (!pendingByTab.has(tabId)) pendingByTab.set(tabId, new Set());
      pendingByTab.get(tabId).add(entry);

      sendCommandRaw(tabId, method, params).then(
        (value) => {
          if (settled) return;
          settled = true;
          cleanup();
          resolve(value);
        },
        (error) => {
          if (settled) return;
          settled = true;
          cleanup();
          reject(error);
        },
      );
    });
  }

  function rejectPendingForTab(tabId, error) {
    const bucket = pendingByTab.get(tabId);
    if (!bucket) return;
    pendingByTab.delete(tabId);
    for (const entry of Array.from(bucket)) {
      try { entry.reject(error); } catch { /* ignore */ }
    }
  }

  function isRestrictedUrlLocal(rawUrl) {
    try {
      const u = new URL(rawUrl || '');
      if (u.protocol !== 'http:' && u.protocol !== 'https:') return true;
      if (u.hostname === 'chrome.google.com' || u.hostname === 'chromewebstore.google.com') return true;
      return false;
    } catch {
      return true;
    }
  }

  async function ensureAttached(tabId, ownerToken, timeoutMs = 10000) {
    if (!Number.isFinite(tabId) || tabId <= 0) throw codedError('tab_id_required', '必须提供有效 tab_id');
    let tab;
    try {
      tab = await chrome.tabs.get(tabId);
    } catch (error) {
      throw codedError('target_tab_closed', '目标标签页已关闭或不存在');
    }
    if (isRestrictedUrlLocal(tab?.url || '')) throw codedError('restricted_tab', '受限标签页不能附加调试器', false);

    if (attachedByExtension.has(tabId)) return attachedByExtension.get(tabId);
    if (attachingInFlight.has(tabId)) return attachingInFlight.get(tabId);

    const promise = new Promise((resolve, reject) => {
      let settled = false;
      const timer = setTimeoutFn(() => {
        if (!settled) { settled = true; reject(codedError('debugger_attach_timeout', '附加调试器超时', true)); }
      }, Math.min(20000, Math.max(1000, timeoutMs)));
      const ok = () => {
        if (settled) return;
        settled = true;
        clearTimeoutFn(timer);
        const info = { attachedAt: nowFn(), ownerToken: ownerToken || 'default' };
        attachedByExtension.set(tabId, info);
        sendCdp(tabId, 'Page.enable', {}, 3000).catch(() => {});
        resolve(info);
      };
      const fail = (err) => {
        if (settled) return;
        settled = true;
        clearTimeoutFn(timer);
        reject(codedError('debugger_attach_failed', `附加调试器失败：${err?.message || err}`, false));
      };
      try {
        const maybe = chrome.debugger.attach({ tabId }, '1.3', () => {
          const lastError = chrome.debugger && chrome.debugger.lastError;
          if (lastError) fail(lastError);
          else ok();
        });
        if (maybe && typeof maybe.then === 'function') maybe.then(ok, fail);
        else if (chrome.debugger.attach.length < 3) ok();
      } catch (error) {
        fail(error);
      }
    }).finally(() => {
      attachingInFlight.delete(tabId);
    });
    attachingInFlight.set(tabId, promise);
    return promise;
  }

  function detachRaw(tabId) {
    return new Promise((resolve) => {
      try {
        const maybe = chrome.debugger.detach({ tabId }, () => { void chrome.debugger.lastError; resolve(true); });
        if (maybe && typeof maybe.then === 'function') maybe.then(() => resolve(true), () => resolve(false));
        else if (chrome.debugger.detach.length < 2) resolve(true);
      } catch {
        resolve(false);
      }
    });
  }

  function clearTabLocalState(tabId) {
    refBuckets.delete(tabId);
    if (networkStateHandler && typeof networkStateHandler.clearForTab === 'function') {
      networkStateHandler.clearForTab(tabId, { restoreCache: false });
    }
  }

  function cleanupDetachedTab(tabId) {
    attachedByExtension.delete(tabId);
    clearTabLocalState(tabId);
    rejectPendingForTab(tabId, codedError('debugger_detached', '调试器已断开（可能用户手动关闭了调试提示条）', false));
  }

  if (chrome.debugger?.onDetach?.addListener) {
    chrome.debugger.onDetach.addListener((source) => {
      if (source && typeof source.tabId === 'number') cleanupDetachedTab(source.tabId);
    });
  }
  if (chrome.tabs?.onRemoved?.addListener) {
    chrome.tabs.onRemoved.addListener((tabId) => {
      clearTabLocalState(tabId);
      attachedByExtension.delete(tabId);
      rejectPendingForTab(tabId, codedError('target_tab_closed', '目标标签页已关闭'));
    });
  }
  if (chrome.debugger?.onEvent?.addListener) {
    chrome.debugger.onEvent.addListener((source, method, params) => {
      const tabId = source && source.tabId;
      if (typeof tabId !== 'number') return;
      if (method === 'Page.frameNavigated' && params && params.frame && !params.frame.parentId) {
        refBuckets.delete(tabId);
        const waiters = loadWaiters.get(tabId);
        if (waiters) for (const fn of Array.from(waiters)) { try { fn(); } catch { } }
      }
      if (method === 'Page.loadEventFired') {
        const waiters = loadWaiters.get(tabId);
        if (waiters) for (const fn of Array.from(waiters)) { try { fn(); } catch { } }
      }
      if (networkStateHandler && typeof networkStateHandler.onEvent === 'function') {
        networkStateHandler.onEvent(tabId, method, params || {});
      }
    });
  }

  async function closeSession(ownerToken = null) {
    const targets = [];
    for (const [tabId, info] of Array.from(attachedByExtension.entries())) {
      if (ownerToken === null || info.ownerToken === ownerToken) targets.push(tabId);
    }
    const summary = { detached_tabs: [], count: 0 };
    for (const tabId of targets) {
      const tid = tabId; // 局部捕获，避免跨 await 串台
      if (networkStateHandler && typeof networkStateHandler.stopForTab === 'function') {
        try { await networkStateHandler.stopForTab(tid, { restoreCache: true }); } catch { }
      } else {
        clearTabLocalState(tid);
      }
      rejectPendingForTab(tid, codedError('debugger_detached', '诊断会话已关闭', false));
      await detachRaw(tid);
      attachedByExtension.delete(tid);
      summary.detached_tabs.push(tid);
    }
    if (ownerToken === null && networkStateHandler && typeof networkStateHandler.activeTabs === 'function') {
      for (const tid of networkStateHandler.activeTabs()) {
        try { await networkStateHandler.stopForTab(tid); } catch { }
      }
    }
    if (ownerToken === null) {
      refBuckets.clear();
      currentOwnerToken = null;
    }
    summary.count = summary.detached_tabs.length;
    return summary;
  }

  async function switchOwnerIfNeeded(nextOwnerToken) {
    const normalized = nextOwnerToken || 'default';
    if (currentOwnerToken === null) {
      currentOwnerToken = normalized;
      return;
    }
    if (currentOwnerToken !== normalized) {
      for (const [tabId, info] of Array.from(attachedByExtension.entries())) {
        if (info.ownerToken !== normalized) {
          if (networkStateHandler && typeof networkStateHandler.stopForTab === 'function') {
            try { await networkStateHandler.stopForTab(tabId, { restoreCache: true }); } catch { }
          }
          refBuckets.delete(tabId);
          await detachRaw(tabId);
          attachedByExtension.delete(tabId);
        }
      }
      currentOwnerToken = normalized;
    }
  }

  function collectSearchRootNodeIds(root) {
    const ids = [];
    const seen = new Set();
    function visit(node) {
      if (!node || typeof node !== 'object') return;
      if (typeof node.nodeId === 'number' && !seen.has(node.nodeId)) {
        seen.add(node.nodeId);
        ids.push(node.nodeId);
      }
      if (Array.isArray(node.shadowRoots)) for (const sr of node.shadowRoots) visit(sr);
      if (node.contentDocument) visit(node.contentDocument);
      if (Array.isArray(node.children)) for (const child of node.children) {
        // querySelectorAll 已覆盖 light DOM 子树，无需逐个 light DOM 子节点重复查询
        if (Array.isArray(child.shadowRoots) && child.shadowRoots.length > 0) visit(child);
        if (child.contentDocument) visit(child.contentDocument);
      }
    }
    visit(root);
    return ids;
  }

  async function querySelectorAllPierce(tabId, selector, timeoutMs = 15000) {
    if (typeof selector !== 'string' || selector.trim().length === 0 || selector.length > 4096) {
      throw codedError('invalid_selector', 'CSS selector 为空或格式非法');
    }
    let doc;
    try {
      doc = await sendCdp(tabId, 'DOM.getDocument', { depth: -1, pierce: true }, timeoutMs);
    } catch (error) {
      if (error && error.code) throw error;
      throw codedError('invalid_selector', 'DOM 查询失败：' + (error?.message || error));
    }
    const root = doc && doc.root;
    if (!root || typeof root.nodeId !== 'number') throw codedError('cdp_dom_unavailable', 'DOM.getDocument 未返回根节点', true);
    const searchRoots = collectSearchRootNodeIds(root);
    const resultIds = [];
    const seenIds = new Set();
    for (const nodeId of searchRoots) {
      try {
        const r = await sendCdp(tabId, 'DOM.querySelectorAll', { nodeId, selector }, timeoutMs);
        for (const id of r?.nodeIds || []) {
          if (!seenIds.has(id)) { seenIds.add(id); resultIds.push(id); }
        }
      } catch (error) {
        const msg = String(error?.message || error || '');
        if (/selector|SyntaxError|not a valid selector/i.test(msg)) throw codedError('invalid_selector', `非法 CSS selector：${selector.slice(0, 80)}`);
      }
    }
    return resultIds;
  }

  async function resolveTarget(tabId, target, timeoutMs = 15000) {
    if (typeof target !== 'string' || target.trim().length === 0) throw codedError('target_required', '缺少 target（CSS selector 或 @e ref）');
    if (target.startsWith('@e')) {
      const bucket = refBuckets.get(tabId);
      const info = bucket?.refs.get(target);
      if (!bucket || !info || info.snapshotId !== bucket.snapshotId || nowFn() - info.createdAt > 5 * 60 * 1000) {
        throw codedError('stale_ref', `ref ${target} 已失效或不属于该标签页当前快照，请重新 snapshot`);
      }
      let desc;
      try {
        desc = await sendCdp(tabId, 'DOM.describeNode', { backendNodeId: info.backendDOMNodeId }, timeoutMs);
      } catch {
        throw codedError('stale_ref', `ref ${target} 对应节点已脱离文档，请重新 snapshot`);
      }
      if (!desc?.node || !desc.node.nodeName) throw codedError('stale_ref', `ref ${target} 节点已失效`);
      return { backendNodeId: info.backendDOMNodeId, nodeId: desc.node.nodeId, node: desc.node, ref: target };
    }
    const ids = await querySelectorAllPierce(tabId, target, timeoutMs);
    if (ids.length === 0) throw codedError('target_not_found', `未找到目标节点：${target.slice(0, 120)}`, true);
    const nodeId = ids[0];
    const desc = await sendCdp(tabId, 'DOM.describeNode', { nodeId }, timeoutMs);
    const backendNodeId = desc?.node?.backendNodeId;
    if (!backendNodeId) throw codedError('target_not_found', '目标节点缺少 backendNodeId');
    return { backendNodeId, nodeId, node: desc.node };
  }

  async function nodeCenter(tabId, backendNodeId, timeoutMs = 10000) {
    try { await sendCdp(tabId, 'DOM.scrollIntoViewIfNeeded', { backendNodeId }, timeoutMs).catch(() => {}); } catch { }
    const quadsResult = await sendCdp(tabId, 'DOM.getContentQuads', { backendNodeId }, timeoutMs);
    const quads = quadsResult?.quads || [];
    const quad = quads.find((q) => Array.isArray(q) && q.length >= 8 && Math.abs(q[4] - q[0]) + Math.abs(q[5] - q[1]) > 0);
    if (!quad) throw codedError('target_not_visible', '目标元素没有可见几何区域');
    let sx = 0; let sy = 0;
    for (let i = 0; i < 8; i += 2) { sx += Number(quad[i]); sy += Number(quad[i + 1]); }
    return { x: sx / 4, y: sy / 4 };
  }

  async function mouseClickSequence(tabId, x, y, timeoutMs = 10000) {
    await sendCdp(tabId, 'Input.dispatchMouseEvent', { type: 'mouseMoved', x, y }, timeoutMs);
    await sendCdp(tabId, 'Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1, buttons: 1 }, timeoutMs);
    await sendCdp(tabId, 'Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1, buttons: 0 }, timeoutMs);
  }

  async function clickPrimitive(tabId, params, ctx) {
    const target = params.target || params.selector;
    const resolved = await resolveTarget(tabId, target, ctx.cmdTimeout);
    const center = await nodeCenter(tabId, resolved.backendNodeId, ctx.cmdTimeout);
    const beforeSummary = params.include_summary === true ? await lightSummary(tabId, ctx.cmdTimeout) : undefined;
    await mouseClickSequence(tabId, center.x, center.y, ctx.cmdTimeout);
    const afterSummary = params.include_summary === true ? await lightSummary(tabId, ctx.cmdTimeout) : undefined;
    return {
      clicked: true, x: center.x, y: center.y, tab_id: tabId,
      target_kind: target.startsWith('@e') ? 'ref' : 'selector',
      ...(beforeSummary ? { before_summary: beforeSummary } : {}),
      ...(afterSummary ? { after_summary: afterSummary } : {}),
    };
  }

  const INSPECT_NODE_FN = "function() { const el = this; return { tag: (el.tagName || '').toUpperCase(), type: (el.getAttribute && el.getAttribute('type') || '').toLowerCase(), contenteditable: !!el.isContentEditable, value: typeof el.value === 'string' ? el.value : (el.innerText || el.textContent || '') }; }";
  const READ_VALUE_FN = "function() { return typeof this.value === 'string' ? this.value : (this.innerText || this.textContent || ''); }";
  const FOCUS_CHECK_FN = "function() { return document.activeElement === this; }";
  // 分支函数体保持独立字面量，明确区分 HTMLInputElement.prototype 与 HTMLTextAreaElement.prototype setter。
  const FILL_INPUT_FN = "function(text) { const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set; setter.call(this, text); this.dispatchEvent(new Event('input', { bubbles: true })); this.dispatchEvent(new Event('change', { bubbles: true })); return this.value; }";
  const FILL_TEXTAREA_FN = "function(text) { const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set; setter.call(this, text); this.dispatchEvent(new Event('input', { bubbles: true })); this.dispatchEvent(new Event('change', { bubbles: true })); return this.value; }";
  const SELECT_CONTENT_FN = "function() { const r = document.createRange(); r.selectNodeContents(this); const s = window.getSelection(); s.removeAllRanges(); s.addRange(r); return true; }";

  function callOnNode(tabId, backendNodeId, fnSource, args, timeoutMs) {
    return sendCdp(tabId, 'Runtime.callFunctionOn', {
      backendNodeId,
      functionDeclaration: fnSource,
      arguments: (args || []).map((v) => ({ value: v })),
      returnByValue: true,
      awaitPromise: true,
    }, timeoutMs);
  }

  function functionResultValue(resp) {
    if (resp && resp.result && resp.result.subtype === 'error') throw codedError('fill_eval_failed', resp.result.description || 'JS 调用异常');
    if (resp && resp.exceptionDetails) throw codedError('fill_eval_failed', resp.exceptionDetails.text || 'JS 执行异常');
    return resp?.result?.value;
  }

  async function fillPrimitive(tabId, params, ctx) {
    const target = params.target || params.selector;
    const text = typeof params.text === 'string' ? params.text : '';
    const resolved = await resolveTarget(tabId, target, ctx.cmdTimeout);
    const info = functionResultValue(await callOnNode(tabId, resolved.backendNodeId, INSPECT_NODE_FN, [], ctx.cmdTimeout)) || {};
    const tag = String(info.tag || '').toUpperCase();
    if (tag === 'INPUT' && info.type === 'file') throw codedError('unsupported_fill_target', 'input[type=file] 请使用 upload 原语');
    if (tag === 'INPUT' && info.type === 'password') throw codedError('unsupported_fill_target', '安全起见拒绝填充 password 密码输入框');
    if (tag !== 'INPUT' && tag !== 'TEXTAREA' && info.contenteditable !== true) throw codedError('unsupported_fill_target', `不支持填充的目标元素类型：${tag}`);

    // 真实鼠标点击聚焦
    const center = await nodeCenter(tabId, resolved.backendNodeId, ctx.cmdTimeout);
    await mouseClickSequence(tabId, center.x, center.y, ctx.cmdTimeout);
    const focused = functionResultValue(await callOnNode(tabId, resolved.backendNodeId, FOCUS_CHECK_FN, [], ctx.cmdTimeout));
    if (focused !== true) throw codedError('focus_failed', '点击后目标未获得焦点（document.activeElement 校验失败），已中止填充', true);

    const beforeValue = typeof info.value === 'string' ? info.value : '';
    let afterValue = '';

    if (tag === 'INPUT') {
      await callOnNode(tabId, resolved.backendNodeId, FILL_INPUT_FN, [text], ctx.cmdTimeout);
    } else if (tag === 'TEXTAREA') {
      await callOnNode(tabId, resolved.backendNodeId, FILL_TEXTAREA_FN, [text], ctx.cmdTimeout);
    } else {
      await callOnNode(tabId, resolved.backendNodeId, SELECT_CONTENT_FN, [], ctx.cmdTimeout);
      await sendCdp(tabId, 'Input.insertText', { text }, ctx.cmdTimeout);
    }

    afterValue = String(functionResultValue(await callOnNode(tabId, resolved.backendNodeId, READ_VALUE_FN, [], ctx.cmdTimeout)) ?? '');
    const normalize = (v) => String(v ?? '').replace(/\r\n/g, '\n');
    const readbackMatched = normalize(afterValue) === normalize(text);
    const summary = {
      before_value: beforeValue.slice(0, 500),
      after_value: afterValue.slice(0, 500),
      readback_matched: readbackMatched,
      focused: focused !== false,
    };
    if (!readbackMatched) {
      return {
        __failed: true,
        code: 'fill_readback_mismatch',
        message: 'fill 回读值与预期文本不一致（可能是框架受控值覆盖或焦点未生效）',
        retryable: true,
        result: summary,
        details: summary,
      };
    }
    return summary;
  }

  async function uploadPrimitive(tabId, params, ctx) {
    const target = params.target || params.selector || params.file_selector;
    const files = Array.isArray(params.files) ? params.files.map(String) : [];
    if (files.length < 1 || files.length > 50 || files.some((f) => f.length === 0)) {
      throw codedError('invalid_files', 'upload 需要 1..50 个非空文件路径');
    }
    const resolved = await resolveTarget(tabId, target, ctx.cmdTimeout);
    let isFileInput = resolved.node?.nodeName === 'INPUT';
    if (isFileInput && Array.isArray(resolved.node.attributes) && resolved.node.attributes.length > 0) {
      const attrs = {};
      for (let i = 0; i + 1 < resolved.node.attributes.length; i += 2) attrs[resolved.node.attributes[i]] = resolved.node.attributes[i + 1];
      if ('type' in attrs && String(attrs.type).toLowerCase() !== 'file') isFileInput = false;
    }
    if (!isFileInput) throw codedError('not_a_file_input', 'upload 目标不是 input[type=file]');
    await sendCdp(tabId, 'DOM.setFileInputFiles', { backendNodeId: resolved.backendNodeId, files }, ctx.cmdTimeout);
    return { file_count: files.length, files, tab_id: tabId };
  }

  function modifierMask(params) {
    if (typeof params.modifiers === 'number') return params.modifiers;
    let mask = 0;
    const list = Array.isArray(params.modifiers) ? params.modifiers : [];
    const flags = new Set(list.map((s) => String(s).toLowerCase()));
    if (flags.has('alt') || params.alt_key) mask |= 1;
    if (flags.has('ctrl') || flags.has('control') || params.ctrl_key) mask |= 2;
    if (flags.has('meta') || flags.has('cmd') || params.meta_key) mask |= 4;
    if (flags.has('shift') || params.shift_key) mask |= 8;
    return mask;
  }

  async function keyPressPrimitive(tabId, params, ctx) {
    const key = String(params.key || '');
    if (!key) throw codedError('key_required', 'key_press 缺少 key');
    const repeat = Math.min(20, Math.max(1, Number(params.repeat) || 1));
    const modifiers = modifierMask(params);
    const keyMap = {
      Enter: { windowsVirtualKeyCode: 13, code: 'Enter', text: '\r' },
      Escape: { windowsVirtualKeyCode: 27, code: 'Escape' },
      Backspace: { windowsVirtualKeyCode: 8, code: 'Backspace' },
      Tab: { windowsVirtualKeyCode: 9, code: 'Tab' },
      ArrowUp: { windowsVirtualKeyCode: 38, code: 'ArrowUp' },
      ArrowDown: { windowsVirtualKeyCode: 40, code: 'ArrowDown' },
      ArrowLeft: { windowsVirtualKeyCode: 37, code: 'ArrowLeft' },
      ArrowRight: { windowsVirtualKeyCode: 39, code: 'ArrowRight' },
      Space: { windowsVirtualKeyCode: 32, code: 'Space', text: ' ' },
    };
    for (let i = 0; i < repeat; i += 1) {
      const mapped = keyMap[key] || { windowsVirtualKeyCode: key.length === 1 ? key.toUpperCase().charCodeAt(0) : 0, code: key, text: key.length === 1 ? key : undefined };
      const base = { key, code: mapped.code, windowsVirtualKeyCode: mapped.windowsVirtualKeyCode, nativeVirtualKeyCode: mapped.windowsVirtualKeyCode, modifiers };
      if (key.length === 1 && modifiers === 0) {
        // 可打印单字符：rawKeyDown 不带 text + 单次 char 事件，避免 keyDown.text 与 char 各输入一次。
        await sendCdp(tabId, 'Input.dispatchKeyEvent', { type: 'rawKeyDown', ...base }, ctx.cmdTimeout);
        await sendCdp(tabId, 'Input.dispatchKeyEvent', { type: 'char', text: key, key, unmodifiedText: key }, ctx.cmdTimeout);
      } else {
        await sendCdp(tabId, 'Input.dispatchKeyEvent', { type: 'keyDown', ...base, ...(mapped.text !== undefined && modifiers === 0 ? { text: mapped.text } : {}) }, ctx.cmdTimeout);
      }
      await sendCdp(tabId, 'Input.dispatchKeyEvent', { type: 'keyUp', ...base }, ctx.cmdTimeout);
    }
    return { pressed: true, key, repeat, modifiers, tab_id: tabId };
  }

  async function scrollPrimitive(tabId, params, ctx) {
    const deltaY = Number(params.delta_y ?? params.deltaY ?? 0);
    const deltaX = Number(params.delta_x ?? params.deltaX ?? 0);
    let x = Number(params.x ?? 500);
    let y = Number(params.y ?? 400);
    if (params.target) {
      const resolved = await resolveTarget(tabId, params.target, ctx.cmdTimeout);
      const center = await nodeCenter(tabId, resolved.backendNodeId, ctx.cmdTimeout);
      x = center.x; y = center.y;
    }
    await sendCdp(tabId, 'Input.dispatchMouseEvent', { type: 'mouseMoved', x, y }, ctx.cmdTimeout);
    await sendCdp(tabId, 'Input.dispatchMouseEvent', { type: 'mouseWheel', x, y, deltaX, deltaY }, ctx.cmdTimeout);
    return { scrolled: true, x, y, delta_x: deltaX, delta_y: deltaY, tab_id: tabId };
  }

  async function navigatePrimitive(tabId, params, ctx) {
    const url = String(params.url || '');
    let parsed;
    try { parsed = new URL(url); } catch { throw codedError('invalid_url', `非法导航 URL：${url.slice(0, 120)}`); }
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
      throw codedError('invalid_url', `navigate 只允许 http/https URL，拒绝 ${parsed.protocol}`);
    }
    const newTab = params.new_tab === true;
    let targetTabId = tabId;
    if (newTab) {
      const created = await new Promise((resolve, reject) => {
        try {
          const maybe = chrome.tabs.create({ url, active: params.active !== false }, (t) => {
            const lastError = chrome.runtime && chrome.runtime.lastError;
            if (lastError) reject(lastError); else resolve(t);
          });
          if (maybe && typeof maybe.then === 'function') maybe.then(resolve, reject);
          else if (maybe && typeof maybe === 'object') resolve(maybe);
        } catch (error) { reject(error); }
      });
      if (!created || typeof created.id !== 'number') throw codedError('navigate_failed', '新建标签页失败');
      targetTabId = created.id;
      await ensureAttached(targetTabId, ctx.ownerToken, ctx.cmdTimeout);
      // 新 tab 由 chrome.tabs.create 直接加载目标 URL，无需再 Page.navigate
    } else {
      await ensureAttached(targetTabId, ctx.ownerToken, ctx.cmdTimeout);
      const navResult = await sendCdp(targetTabId, 'Page.navigate', { url }, ctx.cmdTimeout);
      if (navResult?.errorText) throw codedError('navigate_failed', `导航失败：${navResult.errorText}`, true);
    }

    const waitMode = params.wait ?? 'load';
    const timeoutRaw = Number(params.timeout_ms ?? ctx.timeoutMs ?? 30000);
    const waitTimeout = Math.min(60000, Math.max(100, Number.isFinite(timeoutRaw) ? timeoutRaw : 30000));
    let loadCompleted = true;
    if (waitMode === 'load') {
      loadCompleted = await waitForLoadComplete(targetTabId, waitTimeout);
    } else if (waitMode !== 'none') {
      let selector = null;
      if (typeof waitMode === 'string') {
        if (waitMode.trim().startsWith('{')) {
          try { const o = JSON.parse(waitMode); selector = o.selector || o.condition?.selector || null; } catch { selector = waitMode; }
        } else selector = waitMode;
      } else if (waitMode && typeof waitMode === 'object') {
        selector = waitMode.selector || waitMode.condition?.selector || null;
      }
      if (selector) {
        const started = nowFn();
        for (;;) {
          const remaining = waitTimeout - (nowFn() - started);
          const ids = await querySelectorAllPierce(targetTabId, String(selector), Math.min(Math.max(200, remaining), 5000)).catch(() => []);
          if (ids.length > 0) break;
          if (remaining <= 0) {
            throw codedError('wait_timeout', `navigate 后等待 selector 超时：${String(selector).slice(0, 120)}`, true, { selector: String(selector), last_observation: { match_count: 0 } });
          }
          await new Promise((resolve) => setTimeoutFn(resolve, Math.min(150, remaining)));
        }
      }
    }
    return { tab_id: targetTabId, url, new_tab: newTab, load_completed: loadCompleted };
  }

  async function waitForLoadComplete(tabId, timeoutMs) {
    const started = nowFn();
    // 先检查是否已 complete，避免事件在注册前已触发而永久等待
    for (;;) {
      try {
        const tab = await chrome.tabs.get(tabId);
        if (tab && tab.status === 'complete') return true;
      } catch {
        return false;
      }
      const remaining = timeoutMs - (nowFn() - started);
      if (remaining <= 0) return false;
      await new Promise((resolve) => setTimeoutFn(resolve, Math.min(100, remaining)));
    }
  }

  function propValue(props, name) {
    if (!Array.isArray(props)) return undefined;
    const item = props.find((p) => p.name === name);
    return item?.value?.value;
  }

  function axName(node) {
    return node?.name?.value !== undefined && node?.name?.value !== null ? String(node.name.value) : undefined;
  }

  async function axSnapshot(tabId, params, ctx) {
    await ensureAttached(tabId, ctx.ownerToken, ctx.cmdTimeout);
    const resp = await sendCdp(tabId, 'Accessibility.getFullAXTree', {}, ctx.cmdTimeout);
    const rawNodes = resp?.nodes || [];
    const byId = new Map(rawNodes.map((n) => [n.nodeId, n]));

    let rootNodes = [];
    if (params.scope_ref) {
      const bucket = refBuckets.get(tabId);
      const info = bucket?.refs.get(String(params.scope_ref));
      if (!info) throw codedError('stale_ref', 'scope_ref 不属于当前标签页快照');
      const matched = rawNodes.filter((n) => n.backendDOMNodeId === info.backendDOMNodeId);
      rootNodes = matched.length > 0 ? matched : rawNodes.filter((n) => !n.parentId || !byId.has(n.parentId));
    } else {
      rootNodes = rawNodes.filter((n) => !n.parentId || !byId.has(n.parentId));
      if (rootNodes.length === 0 && rawNodes.length > 0) rootNodes = [rawNodes[0]];
    }

    const snapshotId = `ax-${++snapshotSequence}-${nowFn()}`;
    const refs = new Map();
    const maxNodesRaw = Number(params.max_nodes ?? 400);
    const maxNodes = Math.min(5000, Math.max(1, Number.isFinite(maxNodesRaw) ? maxNodesRaw : 400));
    const maxDepth = params.max_depth !== undefined && params.max_depth !== null ? Number(params.max_depth) : Infinity;
    let emitted = 0;
    let truncated = false;

    function transform(childrenRaw, depth) {
      const out = [];
      for (const rawChild of childrenRaw) {
        if (emitted >= maxNodes || depth > maxDepth) {
          truncated = true;
          break;
        }
        const node = byId.get(rawChild.nodeId);
        if (!node || node.ignored === true) {
          if (Array.isArray(rawChild.childIds)) out.push(...transform(rawChild.childIds.map((id) => ({ nodeId: id })), depth));
          continue;
        }
        const role = String(node.role?.value || '').toLowerCase();
        const nameVal = axName(node);
        const valueVal = node.value?.value !== undefined && node.value?.value !== null ? String(node.value.value) : undefined;
        const childItems = Array.isArray(node.childIds)
          ? node.childIds.map((id) => byId.get(id)).filter(Boolean)
          : [];
        const focusable = propValue(node.properties, 'focusable') === true;
        const isInteractive = INTERACTIVE_ROLES.has(role) || (focusable && role !== 'RootWebArea');

        // none/generic 空包装不输出自身，子节点直接上提；StaticText 等有语义节点保留
        if ((role === 'none' || role === 'generic') && !nameVal && valueVal === undefined) {
          out.push(...transform(childItems, depth));
          continue;
        }

        if (emitted >= maxNodes || depth > maxDepth) { truncated = true; break; }
        emitted += 1;
        const item = { role: role || 'unknown' };
        if (nameVal !== undefined && nameVal !== '') item.name = nameVal.slice(0, 300);
        if (valueVal !== undefined) item.value = valueVal.slice(0, 300);
        if (node.description?.value !== undefined && node.description?.value !== null && node.description.value !== '') {
          item.description = String(node.description.value).slice(0, 200);
        }
        const interestingProps = {};
        for (const p of node.properties || []) {
          if (['checked', 'disabled', 'expanded', 'selected', 'focused', 'required', 'readonly', 'multiline', 'level'].includes(p.name)) {
            interestingProps[p.name] = p.value?.value;
          }
        }
        if (Object.keys(interestingProps).length > 0) item.properties = interestingProps;

        if (isInteractive && typeof node.backendDOMNodeId === 'number') {
          const ref = `@e${++refSequence}`;
          item.ref = ref;
          refs.set(ref, { backendDOMNodeId: node.backendDOMNodeId, role, name: nameVal || '', snapshotId, createdAt: nowFn() });
        }

        if (Array.isArray(node.childIds) && node.childIds.length > 0) {
          item.children = transform(childItems, depth + 1);
          if (item.children.length === 0) delete item.children;
        }
        out.push(item);
      }
      return out;
    }

    const rootPseudo = rootNodes.map((n) => byId.get(n.nodeId)).filter(Boolean);
    const nodesOut = rootPseudo.flatMap((rootNode) => {
      const role = String(rootNode.role?.value || '').toLowerCase();
      if ((role === 'none' || role === 'generic') && !axName(rootNode)) {
        return transform(Array.isArray(rootNode.childIds) ? rootNode.childIds.map((id) => byId.get(id)).filter(Boolean) : [], 0);
      }
      return transform([rootNode], 0);
    });

    refBuckets.set(tabId, { snapshotId, createdAt: nowFn(), refs });
    return { snapshot_kind: 'ax', snapshot_id: snapshotId, nodes: nodesOut, node_count: emitted, truncated, tab_id: tabId };
  }

  async function cdpScreenshot(tabId, params, ctx) {
    await ensureAttached(tabId, ctx.ownerToken, ctx.cmdTimeout);
    const format = params.format === 'png' ? 'png' : 'jpeg';
    const qualityRaw = Number(params.quality ?? 75);
    const quality = Math.min(95, Math.max(20, Number.isFinite(qualityRaw) ? qualityRaw : 75));
    const cdpParams = { format, ...(format === 'jpeg' ? { quality } : {}) };
    if (params.target) {
      const resolved = await resolveTarget(tabId, params.target, ctx.cmdTimeout);
      const center = await nodeCenter(tabId, resolved.backendNodeId, ctx.cmdTimeout);
      const quadsResult = await sendCdp(tabId, 'DOM.getContentQuads', { backendNodeId: resolved.backendNodeId }, ctx.cmdTimeout);
      const q = (quadsResult?.quads || [])[0];
      if (q && q.length >= 6) {
        const xs = [q[0], q[2], q[4], q[6]].map(Number);
        const ys = [q[1], q[3], q[5], q[7]].map(Number);
        const minX = Math.max(0, Math.min(...xs));
        const minY = Math.max(0, Math.min(...ys));
        const width = Math.max(1, Math.max(...xs) - minX);
        const height = Math.max(1, Math.max(...ys) - minY);
        cdpParams.clip = { x: minX, y: minY, width, height, scale: 1 };
      } else if (center) {
        void center;
      }
    }
    const shot = await sendCdp(tabId, 'Page.captureScreenshot', cdpParams, ctx.cmdTimeout);
    const rawB64 = String(shot?.data || '').replace(/^data:[^,]+,/, '');
    const mime = format === 'png' ? 'image/png' : 'image/jpeg';
    const fitter = deps.fitImageToBudget || (typeof fitImageToBudget === 'function' ? fitImageToBudget : null);
    let fitted;
    if (fitter) {
      fitted = await fitter(rawB64, mime, quality, 700000, params.max_width ?? 1440);
    } else if (rawB64.length <= 700000) {
      fitted = { ok: true, data_base64: rawB64, mime_type: mime };
    } else {
      fitted = { ok: false };
    }
    if (!fitted || !fitted.ok) throw codedError('screenshot_too_large', 'CDP 截图压缩后仍超过单帧预算');
    return {
      ...fitted,
      format,
      tab_id: tabId,
      width: fitted.width ?? null,
      height: fitted.height ?? null,
      captured_at: new Date().toISOString(),
      mode: 'diagnostic_cdp',
    };
  }

  const GUARD_MATCH_FN = "function(selectors) { const el = this; if (!el || typeof el.matches !== 'function') return false; for (let i = 0; i < selectors.length; i++) { try { if (el.matches(selectors[i])) return true; } catch (e) {} } return false; }";
  const ELEMENT_READ_FN = "function(attrs, readRule) { const el = this; const r = el.getBoundingClientRect(); const st = window.getComputedStyle(el); const attr = {}; for (const a of attrs) { const v = el.getAttribute(a); if (v !== null) attr[a] = v; } let val = ''; if (readRule === 'text') val = el.innerText || ''; else if (typeof el.value === 'string') val = el.value; else val = el.innerText || ''; const role = el.getAttribute('role') || (el.tagName === 'BUTTON' ? 'button' : (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA' ? 'textbox' : null)); return { role, text: el.getAttribute('aria-label') || el.innerText || '', value: val, bounds: { x: r.x, y: r.y, width: r.width, height: r.height }, visible: st.display !== 'none' && st.visibility !== 'hidden' && r.width > 0 && r.height > 0, enabled: !el.disabled && el.getAttribute('aria-disabled') !== 'true', focused: document.activeElement === el, attributes: attr }; }";

  async function targetGuardCheck(tabId, check, ctx) {
    await ensureAttached(tabId, ctx.ownerToken, ctx.cmdTimeout);
    const target = String(check.target || '');
    const selectors = Array.isArray(check.protected_selectors) ? check.protected_selectors.map(String).slice(0, 64) : [];
    const resolved = await resolveTarget(tabId, target, ctx.cmdTimeout);
    if (selectors.length === 0) return { matches: false, backend_node_id: resolved.backendNodeId };
    const resp = await callOnNode(tabId, resolved.backendNodeId, GUARD_MATCH_FN, [selectors], ctx.cmdTimeout);
    const value = resp && resp.result ? resp.result.value : false;
    return { matches: value === true, backend_node_id: resolved.backendNodeId };
  }

  async function cdpSelectorSnapshot(tabId, params, ctx) {
    await ensureAttached(tabId, ctx.ownerToken, ctx.cmdTimeout);
    const rawQuery = params.query && typeof params.query === 'object' ? params.query : {};
    const selectors = Array.isArray(rawQuery.selectors) ? rawQuery.selectors : (Array.isArray(params.selectors) ? params.selectors : []);
    const elements = [];
    for (const item of selectors) {
      const key = String(item?.key || item?.selector || '');
      const selector = String(item?.selector || '');
      const attrs = Array.isArray(item?.attributes) ? item.attributes.map(String) : [];
      const readRule = item?.read || 'auto';
      let ids = [];
      try {
        ids = await querySelectorAllPierce(tabId, selector, ctx.cmdTimeout);
      } catch (error) {
        if (error && error.code === 'invalid_selector') throw error;
        continue;
      }
      for (const nodeId of ids.slice(0, 50)) {
        try {
          const desc = await sendCdp(tabId, 'DOM.describeNode', { nodeId }, ctx.cmdTimeout);
          const backendNodeId = desc?.node?.backendNodeId;
          if (!backendNodeId) continue;
          const snap = await sendCdp(tabId, 'Runtime.callFunctionOn', {
            backendNodeId, functionDeclaration: ELEMENT_READ_FN,
            arguments: [{ value: attrs }, { value: readRule }], returnByValue: true,
          }, ctx.cmdTimeout);
          const val = snap?.result?.value;
          if (val) elements.push({ key, safe: true, ...val });
        } catch { /* skip vanished nodes */ }
      }
    }
    const tab = await chrome.tabs.get(tabId);
    const nowIso = new Date().toISOString();
    const observation = {
      url: tab?.url || '', title: tab?.title || '', captured_at: nowIso, tab_id: tabId,
      elements, page_state: {}, storage: {}, query: rawQuery,
    };
    return { snapshot_kind: 'selectors', tab_id: tabId, url: observation.url, captured_at: nowIso, elements, observation };
  }

  async function lightSummary(tabId, timeoutMs) {
    try {
      const quads = await sendCdp(tabId, 'DOM.getContentQuads', {}, timeoutMs).catch(() => null);
      void quads;
      return { captured_at: new Date().toISOString(), tab_id: tabId };
    } catch {
      return { captured_at: new Date().toISOString() };
    }
  }

  async function evaluatePrimitive(tabId, params, ctx) {
    const expression = typeof params.expression === 'string' ? params.expression : (typeof params.script === 'string' ? params.script : '');
    if (!expression.trim()) throw codedError('invalid_script', 'evaluate 需要非空 expression 字符串');
    if (expression.length > 65536) throw codedError('invalid_script', 'expression 长度超过 64 KiB 上限');
    if (typeof params.diagnostic_confirmation_token !== 'string' || params.diagnostic_confirmation_token.length === 0) {
      throw codedError('developer_script_not_allowed', 'evaluate 缺少服务端确认令牌标记');
    }
    await ensureAttached(tabId, ctx.ownerToken, ctx.cmdTimeout);
    const budget = Math.min(10000, Math.max(100, Number(ctx.timeoutMs) || 10000)); // 超时上限 10s
    const resp = await sendCdp(tabId, 'Runtime.evaluate', {
      expression, returnByValue: true, awaitPromise: true,
    }, budget);
    if (resp && resp.exceptionDetails) {
      const detail = resp.exceptionDetails;
      const exDesc = detail.exception ? (detail.exception.description || detail.exception.value || '') : '';
      throw codedError('js_exception', (String(detail.text || 'JavaScript 异常') + (exDesc ? ': ' + String(exDesc) : '')).slice(0, 500));
    }
    const value = resp?.result ? resp.result.value : null;
    let serialized = '';
    try { serialized = JSON.stringify(value === undefined ? null : value); } catch { serialized = String(value); }
    const maxChars = 256 * 1024;
    const truncated = serialized.length > maxChars;
    return {
      value: truncated ? serialized.slice(0, maxChars) : value,
      truncated,
      serialized_length: serialized.length,
    };
  }

  if (!networkStateHandler && typeof createNetworkObserver === 'function') {
    networkStateHandler = createNetworkObserver(chrome, {
      ensureAttached,
      sendCdp,
      sendRaw: (tid, m, p) => sendCommandRaw(tid, m, p).catch(() => {}),
    });
  }

  async function invoke(primitive, tabId, params = {}, options = {}) {
    const timeoutMs = Math.min(60000, Math.max(100, Number(options.timeoutMs || params.timeout_ms || 30000)));
    const cmdTimeout = Math.min(60000, Math.max(50, timeoutMs));
    const ctx = { timeoutMs, cmdTimeout, ownerToken: options.ownerToken || params.owner_token || 'default' };

    if (primitive === 'navigate' || primitive === 'snapshot' || primitive === 'click' || primitive === 'fill' ||
        primitive === 'upload' || primitive === 'key_press' || primitive === 'scroll' || primitive === 'screenshot' ||
        primitive === 'network' || primitive === 'evaluate') {
      await switchOwnerIfNeeded(ctx.ownerToken);
    }

    try {
      switch (primitive) {
        case 'snapshot': {
          if (params.target_check && typeof params.target_check === 'object') {
            const res = await targetGuardCheck(tabId, params.target_check, ctx);
            return { ok: true, result: res };
          }
          if ((params.snapshot_kind || 'ax') === 'selectors') {
            const res = await cdpSelectorSnapshot(tabId, params, ctx);
            return { ok: true, result: res };
          }
          const res = await axSnapshot(tabId, params, ctx);
          return { ok: true, result: res };
        }
        case 'click':
          return { ok: true, result: await clickPrimitive(tabId, params, ctx) };
        case 'fill': {
          const res = await fillPrimitive(tabId, params, ctx);
          if (res && res.__failed) {
            return { ok: false, result: res.result, error: { code: res.code, message: res.message, retryable: res.retryable, details: res.details } };
          }
          return { ok: true, result: res };
        }
        case 'upload':
          return { ok: true, result: await uploadPrimitive(tabId, params, ctx) };
        case 'key_press':
          return { ok: true, result: await keyPressPrimitive(tabId, params, ctx) };
        case 'scroll':
          return { ok: true, result: await scrollPrimitive(tabId, params, ctx) };
        case 'navigate': {
          if (!params.new_tab) await ensureAttached(tabId, ctx.ownerToken, cmdTimeout);
          return { ok: true, result: await navigatePrimitive(tabId, params, ctx) };
        }
        case 'screenshot':
          return { ok: true, result: await cdpScreenshot(tabId, params, ctx) };
        case 'network': {
          if (!networkStateHandler || typeof networkStateHandler.handle !== 'function') {
            return { ok: false, error: { code: 'unsupported_primitive', message: '网络观察模块未加载' } };
          }
          return { ok: true, result: await networkStateHandler.handle(tabId, params, ctx) };
        }
        case 'evaluate':
          return { ok: true, result: await evaluatePrimitive(tabId, params, ctx) };
        default:
          return { ok: false, error: { code: 'unsupported_primitive', message: `CDP 模块不支持原语 ${primitive}` } };
      }
    } catch (error) {
      const code = error?.code || (String(error?.message || '').includes('stale') ? 'stale_ref' : 'primitive_error');
      return {
        ok: false,
        error: {
          code,
          message: String(error?.message || error),
          ...(error?.retryable !== undefined ? { retryable: error.retryable } : {}),
          ...(error?.details !== undefined ? { details: error.details } : {}),
        },
      };
    }
  }

  return {
    invoke,
    closeSession,
    allowedCdpMethods: Array.from(ALLOWED_METHODS),
    ensureAttached,
    // 供测试与状态面板只读检查内部统计
    diagnosticsState() {
      return {
        attached_tabs: Array.from(attachedByExtension.keys()),
        ref_buckets: Array.from(refBuckets.entries()).map(([tid, b]) => ({ tab_id: tid, count: b.refs.size, snapshot_id: b.snapshotId })),
        current_owner_token: currentOwnerToken,
      };
    },
    setNetworkHandler(handler) { networkStateHandler = handler; },
    activeNetworkTabs() { return networkStateHandler && typeof networkStateHandler.activeTabs === 'function' ? networkStateHandler.activeTabs() : []; },
    async probeSelector(tabId, selector, timeoutMs = 8000, ownerToken = 'default') {
      await ensureAttached(tabId, ownerToken, timeoutMs);
      const ids = await querySelectorAllPierce(tabId, selector, timeoutMs);
      let visibleCount = 0;
      let enabledCount = 0;
      for (const id of ids.slice(0, 50)) {
        try {
          const desc = await sendCdp(tabId, 'DOM.describeNode', { nodeId: id }, timeoutMs);
          const backendNodeId = desc?.node?.backendNodeId;
          if (!backendNodeId) continue;
          const state = await sendCdp(tabId, 'Runtime.callFunctionOn', {
            backendNodeId, returnByValue: true,
            functionDeclaration: "function() { const r = this.getBoundingClientRect(); const st = window.getComputedStyle(this); return { v: st.display !== 'none' && st.visibility !== 'hidden' && r.width > 0 && r.height > 0, e: !this.disabled && this.getAttribute('aria-disabled') !== 'true' }; }",
          }, timeoutMs);
          const val = state?.result?.value || {};
          if (val.v) visibleCount += 1;
          if (val.e) enabledCount += 1;
        } catch { /* ignore individual node failures */ }
      }
      return { match_count: ids.length, visible_count: visibleCount, enabled_count: enabledCount };
    },
  };
}
