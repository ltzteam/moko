const PROTOCOL_VERSION = 1;
const HOST_NAME = 'com.moko.native_host';
const OBSERVER_BUILD_ID = 'observer-primitives-1';
const SUPPORTED_PRIMITIVES = [
  'extension_info', 'list_tabs', 'snapshot', 'navigate', 'click', 'fill', 'upload',
  'key_press', 'scroll', 'screenshot', 'network', 'wait_for', 'evaluate',
];

function errorResponse(requestId, error) {
  return {
    type: 'error',
    protocol_version: PROTOCOL_VERSION,
    request_id: requestId || null,
    error: String(error),
  };
}

function primitiveFailure(requestId, primitive, code, message, tabId, retryable = false, details = undefined) {
  return {
    type: 'browser_primitive_result',
    protocol_version: PROTOCOL_VERSION,
    request_id: requestId || null,
    ok: false,
    primitive: primitive || null,
    ...(tabId !== undefined && tabId !== null ? { tab_id: tabId } : {}),
    error: { code, message: String(message || code), ...(retryable ? { retryable: true } : {}), ...(details ? { details } : {}) },
  };
}

function primitiveSuccess(requestId, primitive, result, tabId) {
  return {
    type: 'browser_primitive_result',
    protocol_version: PROTOCOL_VERSION,
    request_id: requestId || null,
    ok: true,
    primitive,
    ...(tabId !== undefined && tabId !== null ? { tab_id: tabId } : {}),
    result: result ?? {},
  };
}

async function sendMessageWhenReady(tabId, message, maxAttempts = 80) {
  let lastError;
  const attempts = Number.isInteger(maxAttempts) && maxAttempts > 0 ? Math.min(maxAttempts, 80) : 80;
  for (let attempt = 0; attempt < attempts; attempt += 1) {
    try {
      return await chrome.tabs.sendMessage(tabId, message);
    } catch (error) {
      lastError = error;
      if (attempt + 1 < attempts) await new Promise((resolve) => setTimeout(resolve, 250));
    }
  }
  throw lastError || new Error('content script unavailable');
}

function safeUrlInfo(rawUrl) {
  try {
    const parsed = new URL(rawUrl || '');
    return {
      protocol: parsed.protocol,
      host: parsed.hostname.toLowerCase(),
      origin: parsed.protocol === 'http:' || parsed.protocol === 'https:' ? parsed.origin : '',
      path: parsed.pathname,
    };
  } catch {
    return { protocol: '', host: '', origin: '', path: '' };
  }
}

function isRestrictedTabUrl(rawUrl) {
  const info = safeUrlInfo(rawUrl);
  if (info.protocol !== 'http:' && info.protocol !== 'https:') return true;
  if (info.host === 'chrome.google.com' || info.host === 'chromewebstore.google.com') return true;
  return false;
}

function patternToRegExp(pattern) {
  let escaped = String(pattern).replace(/[.+?^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*');
  return new RegExp(`^${escaped}$`, 'i');
}

function contentScriptMatchesUrl(rawUrl) {
  const matches = [];
  try {
    const contentScripts = chrome.runtime.getManifest?.().content_scripts || [];
    for (const script of contentScripts) {
      for (const pattern of script.matches || []) matches.push(pattern);
    }
  } catch {
    return false;
  }
  if (isRestrictedTabUrl(rawUrl)) return false;
  let url;
  try { url = new URL(rawUrl); } catch { return false; }
  const hostPath = `${url.hostname}${url.pathname}${url.search}`.replace(/\*$/, '');
  return matches.some((pattern) => {
    if (pattern === '<all_urls>') return true;
    const match = /^(\*|http|https):\/\/([^/]+)(\/.*)$/.exec(pattern);
    if (!match) return false;
    const [, scheme, hostPattern, pathPattern] = match;
    if (scheme !== '*' && `${scheme}:` !== url.protocol) return false;
    const hostMatches = hostPattern.startsWith('*.')
      ? url.hostname.toLowerCase() === hostPattern.slice(2).toLowerCase() || url.hostname.toLowerCase().endsWith(`.${hostPattern.slice(2).toLowerCase()}`)
      : patternToRegExp(hostPattern.replace(/:\d+$/, '')).test(url.hostname.toLowerCase());
    return hostMatches && patternToRegExp(pathPattern).test(url.pathname || '/');
  });
}

async function listTabsResult() {
  const tabs = await chrome.tabs.query({});
  const sorted = tabs
    .slice()
    .sort((a, b) => Number(b.active === true) - Number(a.active === true) || Number(a.id || 0) - Number(b.id || 0))
    .slice(0, 100);
  return {
    tabs: sorted.map((tab) => {
      const rawUrl = tab.url || '';
      const info = safeUrlInfo(rawUrl);
      return {
        tab_id: tab.id,
        window_id: tab.windowId,
        title: tab.title || '',
        origin: info.origin,
        url: rawUrl,
        active: tab.active === true,
        status: tab.status || 'complete',
        observable_by_content_script: contentScriptMatchesUrl(rawUrl),
        restricted: isRestrictedTabUrl(rawUrl),
      };
    }),
  };
}

function extensionInfoResult() {
  const manifest = chrome.runtime.getManifest?.() || {};
  return {
    extension_version: manifest.version || '0.1.0',
    protocol_version: PROTOCOL_VERSION,
    supported_primitives: ['extension_info', 'list_tabs'],
    cdp_available: false,
    build_id: OBSERVER_BUILD_ID,
  };
}

async function handleBrowserPrimitive(message) {
  const requestId = message.request_id;
  const primitive = message.primitive;
  const mode = message.mode || 'standard';
  const tabId = message.tab_id;

  if (typeof primitive !== 'string' || !SUPPORTED_PRIMITIVES.includes(primitive)) {
    return primitiveFailure(requestId, typeof primitive === 'string' ? primitive : null, 'unsupported_primitive', `不支持的浏览器原语：${primitive}`, undefined);
  }
  if (mode !== 'standard' && mode !== 'diagnostic_cdp') {
    return primitiveFailure(requestId, primitive, 'unsupported_mode', `不支持的执行模式：${mode}`, tabId);
  }
  if (primitive !== 'list_tabs' && primitive !== 'extension_info' && (typeof tabId !== 'number' || !Number.isFinite(tabId) || tabId <= 0)) {
    return primitiveFailure(requestId, primitive, 'tab_id_required', '该原语必须提供有效的 tab_id', undefined);
  }

  try {
    if (primitive === 'extension_info') {
      return primitiveSuccess(requestId, primitive, extensionInfoResult());
    }
    if (primitive === 'list_tabs') {
      return primitiveSuccess(requestId, primitive, await listTabsResult());
    }
    return primitiveFailure(requestId, primitive, 'unsupported_primitive', `原语 ${primitive} 暂未在当前构建实现`, tabId);
  } catch (error) {
    return primitiveFailure(requestId, primitive, 'primitive_error', error?.message || String(error), tabId, true);
  }
}

function connect() {
  const port = chrome.runtime.connectNative(HOST_NAME);

  port.onMessage.addListener(async (message) => {
    if (message.protocol_version !== PROTOCOL_VERSION) {
      port.postMessage(errorResponse(message.request_id, 'Unsupported protocol version'));
      return;
    }
    if (message.type === 'browser_primitive') {
      port.postMessage(await handleBrowserPrimitive(message));
      return;
    }
    if (!['observe', 'hit_test'].includes(message.type)) {
      port.postMessage(errorResponse(message.request_id, 'Unsupported request'));
      return;
    }

    try {
      const [activeTab] = await chrome.tabs.query({ active: true, currentWindow: true });
      const tab = message.query?.tab_id
        ? await chrome.tabs.get(message.query.tab_id)
        : activeTab;
      if (!tab || !tab.id) throw new Error('No target Chrome tab');
      const response = await sendMessageWhenReady(tab.id, {
        type: message.type === 'hit_test' ? 'moko.hit_test' : 'moko.observe',
        request_id: message.request_id,
        query: message.query,
        target: message.target,
        point: message.point,
      }, Number.isInteger(message.query?.max_attempts) ? message.query.max_attempts : 80);
      if (response?.observation) response.observation.tab_id = tab.id;
      port.postMessage(response);
    } catch (error) {
      port.postMessage(errorResponse(message.request_id, error));
    }
  });

  port.onDisconnect.addListener(() => {
    console.warn('Moko native host disconnected; retrying in 3s', chrome.runtime.lastError);
    setTimeout(connect, 3000);
  });
}

connect();
