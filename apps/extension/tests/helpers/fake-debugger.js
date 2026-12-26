export function makeFakeDebugger(overrides = {}) {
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
    focusedValue: true,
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
          if (fn.includes('document.activeElement === this')) return respond({ result: { value: state.focusedValue } });
          if (fn.includes('setter.call(this, text)')) {
            const text = params.arguments?.[0]?.value;
            state.lastWrittenText = text;
            state.fillTagInfo = { ...state.fillTagInfo, value: text };
            return respond({ result: { value: text } });
          }
          if (fn.includes('selectNodeContents')) return respond({ result: { value: true } });
          if (fn.includes('typeof el.matches')) {
            const val = typeof state.guardMatch === 'function' ? state.guardMatch(params.backendNodeId, params.arguments?.[0]?.value) : state.guardMatch !== false;
            return respond({ result: { value: val } });
          }
          if (fn.includes('this.innerText || this.textContent')) {
            const val = state.readbackValue !== null ? state.readbackValue : (state.fillTagInfo.contenteditable ? (state.lastInsertedText || '') : state.fillTagInfo.value);
            return respond({ result: { value: val } });
          }
          if (fn.includes('window.getComputedStyle(el)')) {
            return respond({ result: { value: { role: 'button', text: 'btn', value: '', bounds: { x: 1, y: 2, width: 60, height: 24 }, visible: true, enabled: true, focused: false, attributes: {} } } });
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

