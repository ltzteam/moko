const PROTOCOL_VERSION = 1;
const HOST_NAME = 'com.moko.native_host';
const OBSERVER_BUILD_ID = 'observer-cdp-primitives-1';

if (typeof createCdpTools !== 'function' && typeof importScripts === 'function') {
  try {
    importScripts('cdp-tools.js', 'cdp-network.js');
  } catch (error) {
    console.warn('Moko CDP diagnostic module failed to load', error);
  }
}

let cdpToolsInstance = null;
function getCdpTools() {
  if (!cdpToolsInstance && typeof createCdpTools === 'function') {
    try {
      cdpToolsInstance = createCdpTools(chrome, { fitImageToBudget });
    } catch (error) {
      console.warn('Moko CDP module init failed', error);
      return null;
    }
  }
  return cdpToolsInstance;
}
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
  const cdpReady = getCdpTools() !== null;
  const standardList = ['extension_info', 'list_tabs', 'snapshot', 'wait_for', 'screenshot'];
  const cdpList = ['snapshot', 'navigate', 'click', 'fill', 'upload', 'key_press', 'scroll', 'screenshot', 'wait_for', 'network', 'evaluate'];
  const combined = Array.from(new Set(cdpReady ? [...standardList, ...cdpList] : standardList));
  return {
    extension_version: manifest.version || '0.1.0',
    protocol_version: PROTOCOL_VERSION,
    supported_primitives: combined,
    cdp_available: cdpReady,
    build_id: OBSERVER_BUILD_ID,
  };
}


function base64LengthFromString(b64) {
  const clean = String(b64 || '').replace(/^data:[^,]+,/, '').replace(/\s+/g, '');
  const padding = clean.endsWith('==') ? 2 : clean.endsWith('=') ? 1 : 0;
  return Math.max(0, Math.floor(clean.length * 3 / 4) - padding);
}

function decodeBase64Bytes(base64) {
  const clean = String(base64 || '').replace(/\s+/g, '');
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
  const out = [];
  let bits = 0;
  let value = 0;
  for (let i = 0; i < clean.length; i += 1) {
    const ch = clean[i];
    if (ch === '=') break;
    const idx = alphabet.indexOf(ch);
    if (idx < 0) continue;
    value = (value << 6) | idx;
    bits += 6;
    if (bits >= 8) {
      bits -= 8;
      out.push((value >> bits) & 0xff);
    }
  }
  return new Uint8Array(out);
}

// 只读解析 PNG IHDR 或 JPEG SOF 尺寸，无需 DOM/canvas 也能给出准确图片宽高。
function readImageDimensions(base64) {
  try {
    const b = decodeBase64Bytes(base64);
    if (b.length >= 24 && b[0] === 0x89 && b[1] === 0x50 && b[2] === 0x4e && b[3] === 0x47) {
      const w = ((b[16] << 24) >>> 0) + (b[17] << 16) + (b[18] << 8) + b[19];
      const h = ((b[20] << 24) >>> 0) + (b[21] << 16) + (b[22] << 8) + b[23];
      return { width: w, height: h };
    }
    if (b.length >= 4 && b[0] === 0xff && b[1] === 0xd8) {
      let offset = 2;
      while (offset + 9 < b.length) {
        if (b[offset] !== 0xff) { offset += 1; continue; }
        const marker = b[offset + 1];
        if (marker === 0xff) { offset += 1; continue; }
        if (marker === 0xd8 || marker === 0x01 || (marker >= 0xd0 && marker <= 0xd7)) { offset += 2; continue; }
        const segLen = (b[offset + 2] << 8) + b[offset + 3];
        if (segLen < 2) break;
        const isSof = marker >= 0xc0 && marker <= 0xcf && marker !== 0xc4 && marker !== 0xc8 && marker !== 0xcc;
        if (isSof && offset + 9 < b.length) {
          const height = (b[offset + 5] << 8) + b[offset + 6];
          const width = (b[offset + 7] << 8) + b[offset + 8];
          return { width, height };
        }
        offset += 2 + segLen;
      }
    }
  } catch { /* 无法解析头时回退 canvas 尺寸 */ }
  return null;
}

async function reencodeImageWithCanvas(base64, mimeType, scale, quality) {
  if (typeof globalThis !== 'undefined' && typeof globalThis.__mokoReencodeImage === 'function') {
    return globalThis.__mokoReencodeImage(base64, mimeType, scale, quality);
  }
  if (typeof OffscreenCanvas === 'undefined' || typeof createImageBitmap === 'undefined') return null;
  const bytes = decodeBase64Bytes(base64);
  const blob = new Blob([bytes], { type: mimeType });
  const bitmap = await createImageBitmap(blob);
  const width = Math.max(1, Math.round(bitmap.width * scale));
  const height = Math.max(1, Math.round(bitmap.height * scale));
  const canvas = new OffscreenCanvas(width, height);
  const ctx = canvas.getContext('2d');
  ctx.drawImage(bitmap, 0, 0, width, height);
  const outType = mimeType === 'image/png' ? 'image/png' : 'image/jpeg';
  const outBlob = await canvas.convertToBlob({ type: outType, quality: quality / 100 });
  const buffer = new Uint8Array(await outBlob.arrayBuffer());
  let binaryOut = '';
  for (let i = 0; i < buffer.length; i += 0x8000) {
    binaryOut += String.fromCharCode.apply(null, buffer.subarray(i, i + 0x8000));
  }
  return { base64: btoa(binaryOut), width, height };
}

async function fitImageToBudget(rawDataUrlOrBase64, mimeType, quality, budgetChars = 700000, maxWidth = 1440) {
  const base64 = String(rawDataUrlOrBase64 || '').replace(/^data:[^,]+,/, '');
  const dims = readImageDimensions(base64);
  const mwRaw = Number(maxWidth ?? 1440);
  const maxTargetWidth = Math.min(2560, Math.max(1, Number.isFinite(mwRaw) ? mwRaw : 1440));
  const baseScale = dims && dims.width > maxTargetWidth ? maxTargetWidth / dims.width : 1;
  const mimeOut = mimeType === 'image/png' && baseScale === 1 ? 'image/png' : (mimeType === 'image/png' ? 'image/png' : 'image/jpeg');

  if (baseScale === 1 && base64.length <= budgetChars) {
    return {
      ok: true,
      data_base64: base64,
      mime_type: mimeType,
      byte_count: base64LengthFromString(base64),
      width: dims ? dims.width : null,
      height: dims ? dims.height : null,
    };
  }

  const qualities = [Math.min(quality, 70), 55, 40, 30];
  const factors = [1, 0.85, 0.7, 0.5, 0.35];
  let lastRe = null;
  for (const q of qualities) {
    for (const factor of factors) {
      const scale = baseScale * factor;
      try {
        const re = await reencodeImageWithCanvas(base64, mimeType, scale, q);
        if (!re || typeof re.base64 !== 'string') break;
        lastRe = { re, scale };
        if (re.base64.length <= budgetChars) {
          const outW = re.width || (dims ? Math.round(dims.width * scale) : null);
          const outH = re.height || (dims ? Math.round(dims.height * scale) : null);
          return {
            ok: true, data_base64: re.base64, mime_type: mimeType === 'image/png' ? 'image/png' : 'image/jpeg',
            byte_count: base64LengthFromString(re.base64), width: outW, height: outH,
          };
        }
      } catch {
        break;
      }
    }
  }
  void lastRe;
  void mimeOut;
  return { ok: false, code: 'screenshot_too_large', message: '截图压缩后仍超过单帧预算限制' };
}

function isCssSelectorValid(selector) {
  if (typeof selector !== 'string' || selector.trim().length === 0 || selector.length > 4096) return false;
  try {
    if (typeof CSS !== 'undefined' && typeof CSS.supports === 'function') {
      return CSS.supports(`selector(${selector})`);
    }
  } catch {
    return false;
  }
  const pairs = [['[', ']'], ['(', ')']];
  for (const [open, close] of pairs) {
    if (selector.split(open).length !== selector.split(close).length) return false;
  }
  return true;
}

function safePathFromUrl(rawUrl) {
  try { return new URL(rawUrl || '').pathname; } catch { return ''; }
}

function mapContentScriptError(error) {
  const msg = String(error?.message || error || '');
  if (/Receiving end|Could not establish connection|message port closed|Extension context invalidated/i.test(msg)) {
    return { code: 'content_script_unavailable', message: '当前标签页未注入 content script，无法通过 standard 通道读取 DOM。', retryable: true };
  }
  if (/No tab with id|tab.*closed/i.test(msg)) {
    return { code: 'target_tab_closed', message: '目标标签页已关闭。', retryable: false };
  }
  return { code: 'snapshot_failed', message: msg || '观察失败', retryable: true };
}

async function observeTabSelectors(tabId, query, attempts = 2) {
  try {
    const response = await sendMessageWhenReady(tabId, {
      type: 'moko.observe',
      request_id: `snap-${Date.now()}-${Math.random().toString(16).slice(2)}`,
      query,
    }, attempts);
    if (response?.observation) {
      response.observation.tab_id = tabId;
      return response.observation;
    }
    return response;
  } catch (error) {
    throw error;
  }
}

async function runSelectorSnapshot(tabId, params) {
  const rawQuery = params.query && typeof params.query === 'object' ? params.query : {};
  const selectors = Array.isArray(rawQuery.selectors) ? rawQuery.selectors : (Array.isArray(params.selectors) ? params.selectors : []);
  for (const item of selectors) {
    const selector = item?.selector;
    if (!isCssSelectorValid(selector)) {
      return { error: { code: 'invalid_selector', message: `非法或不受支持的 CSS selector：${String(selector).slice(0, 80)}`, retryable: false } };
    }
  }
  const query = {
    selectors: selectors.map((item) => ({
      key: String(item.key || item.selector || ''),
      selector: item.selector,
      attributes: Array.isArray(item.attributes) ? item.attributes : [],
      read: item.read || 'auto',
      ...(item.exclude ? { exclude: item.exclude } : {}),
    })),
    storage_keys: Array.isArray(rawQuery.storage_keys) ? rawQuery.storage_keys.slice(0, 32) : [],
    include_hit: params.include_hit !== false,
  };
  try {
    const observation = await observeTabSelectors(tabId, query, 2);
    return {
      result: {
        snapshot_kind: 'selectors',
        tab_id: tabId,
        url: observation.url || '',
        captured_at: observation.captured_at || new Date().toISOString(),
        elements: observation.elements || [],
        observation,
      },
    };
  } catch (error) {
    const mapped = mapContentScriptError(error);
    return { error: mapped };
  }
}

function urlPatternMatches(pattern, rawUrl) {
  if (typeof pattern !== 'string' || pattern.length === 0 || pattern.length > 256) return false;
  if (!pattern.includes('*')) return String(rawUrl || '').includes(pattern);
  try {
    const regex = new RegExp(`^${pattern.replace(/[.+?^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*')}$`, 'i');
    return regex.test(rawUrl || '') || regex.test(safePathFromUrl(rawUrl));
  } catch {
    return false;
  }
}

async function evaluateWaitCondition(tabId, mode, condition, depth = 0) {
  if (!condition || typeof condition !== 'object' || depth > 4) {
    return { matched: false, summary: { guard_state: 'invalid_condition' } };
  }
  const kind = condition.kind || condition.type;
  if (kind === 'all_of') {
    const children = Array.isArray(condition.conditions) ? condition.conditions.slice(0, 8) : [];
    const results = [];
    for (const child of children) results.push(await evaluateWaitCondition(tabId, mode, child, depth + 1));
    return {
      matched: children.length > 0 && results.every((r) => r.matched),
      summary: { condition_kind: 'all_of', child_summaries: results.map((r) => r.summary) },
    };
  }
  if (kind === 'url') {
    const tab = await chrome.tabs.get(tabId);
    const currentUrl = tab?.url || '';
    const pattern = condition.pattern || condition.url_includes || condition.includes || condition.url || '';
    return {
      matched: urlPatternMatches(pattern, currentUrl),
      summary: { url_path: safePathFromUrl(currentUrl), guard_state: 'url_checked', url_matched: urlPatternMatches(pattern, currentUrl) },
    };
  }
  let selector = null;
  let selectorState = 'exists';
  if (kind === 'selector') {
    selector = condition.selector || '';
    selectorState = condition.state || condition.condition || 'exists';
    if (!isCssSelectorValid(selector)) return { matched: false, errorCode: 'invalid_selector', summary: { guard_state: 'invalid_selector' } };
  } else if (kind === 'text') {
    selector = condition.selector || '[role="dialog"], dialog, [role="alert"]';
  } else {
    return { matched: false, summary: { guard_state: 'unknown_condition' } };
  }

  let observation = null;
  try {
    observation = await observeTabSelectors(tabId, { selectors: [{ key: '__wf_probe', selector, read: 'text' }], storage_keys: [] }, 1);
  } catch (error) {
    if (mode !== 'diagnostic_cdp' || !(error?.message && /Receiving end|Could not establish|content script|tab/i.test(String(error.message)))) throw error;
    const tools = getCdpTools();
    if (!tools || typeof tools.probeSelector !== 'function') throw error;
    const counts = await tools.probeSelector(tabId, selector, 8000, params.owner_token || 'default');
    const urlPath = safePathFromUrl((await chrome.tabs.get(tabId))?.url || '');
    return {
      matched: kind === 'selector'
        ? (selectorState === 'visible' ? counts.visible_count > 0 : selectorState === 'enabled' ? counts.enabled_count > 0 : counts.match_count > 0)
        : false,
      summary: { ...counts, url_path: urlPath, guard_state: 'cdp_dom_probe' },
    };
  }
  const elements = (observation?.elements || []).filter((e) => e.key === '__wf_probe' && e.safe !== false);
  const matchCount = elements.length;
  const visibleCount = elements.filter((e) => e.visible).length;
  const enabledCount = elements.filter((e) => e.enabled && e.visible !== undefined).length;
  let matched = false;
  if (kind === 'selector') {
    matched = selectorState === 'visible' ? visibleCount > 0 : selectorState === 'enabled' ? enabledCount > 0 : matchCount > 0;
  } else {
    const wanted = String(condition.text || condition.includes || '');
    matched = wanted.length > 0 && elements.some((e) => String(e.value || e.text || '').includes(wanted));
  }
  return {
    matched,
    summary: {
      url_path: safePathFromUrl(observation?.url),
      match_count: matchCount,
      visible_count: visibleCount,
      enabled_count: enabledCount,
      guard_state: observation?.page_state?.challenge ? 'challenge' : observation?.page_state?.dialog_text ? 'dialog' : 'clear',
    },
  };
}

function sleepMs(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

async function runWaitFor(tabId, mode, params, envelopeTimeoutMs) {
  const condition = params.condition && typeof params.condition === 'object' ? params.condition : params;
  const timeoutRaw = Number(params.timeout_ms ?? envelopeTimeoutMs ?? 10000);
  const timeoutMs = Math.min(60000, Math.max(100, Number.isFinite(timeoutRaw) ? timeoutRaw : 10000));
  const pollRaw = Number(params.poll_interval_ms ?? 250);
  const pollMs = Math.min(2000, Math.max(25, Number.isFinite(pollRaw) ? pollRaw : 250));
  const started = Date.now();
  let lastSummary = {};

  while (Date.now() - started <= timeoutMs) {
    try {
      const probe = await evaluateWaitCondition(tabId, mode, condition);
      if (probe.summary) lastSummary = probe.summary;
      if (probe.errorCode === 'invalid_selector') {
        return { error: { code: 'invalid_selector', message: '等待条件的 CSS selector 非法', retryable: false } };
      }
      if (probe.matched) {
        return { result: { matched: true, elapsed_ms: Date.now() - started, observation_summary: lastSummary } };
      }
    } catch (error) {
      const mapped = mapContentScriptError(error);
      lastSummary = { ...lastSummary, guard_state: mapped.code };
      if (mapped.code !== 'content_script_unavailable') {
        return { error: mapped };
      }
    }
    if (Date.now() - started >= timeoutMs) break;
    await sleepMs(Math.min(pollMs, Math.max(1, timeoutMs - (Date.now() - started))));
  }
  return {
    error: {
      code: 'wait_timeout',
      message: `等待条件在 ${timeoutMs}ms 内未满足`,
      retryable: true,
      details: { ...lastSummary, last_observation: lastSummary, condition_kind: condition.kind || condition.type || 'unknown' },
    },
  };
}

async function callTabsCaptureVisibleTab(windowId, options) {
  return new Promise((resolve, reject) => {
    let settled = false;
    const finish = (value) => { if (!settled) { settled = true; resolve(value); } };
    const fail = (error) => { if (!settled) { settled = true; reject(error); } };
    try {
      const maybe = chrome.tabs.captureVisibleTab(windowId, options, (value) => {
        const lastError = chrome.runtime?.lastError;
        if (lastError) fail(new Error(lastError.message || String(lastError)));
        else finish(value);
      });
      if (maybe && typeof maybe.then === 'function') maybe.then(finish, fail);
      else if (typeof maybe === 'string') finish(maybe);
    } catch (error) {
      fail(error);
    }
  });
}

async function runStandardScreenshot(tabId, params) {
  const format = params.format === 'png' ? 'png' : 'jpeg';
  const qualityRaw = Number(params.quality ?? 75);
  const quality = Math.min(95, Math.max(20, Number.isFinite(qualityRaw) ? qualityRaw : 75));
  let tab;
  try {
    tab = await chrome.tabs.get(tabId);
  } catch {
    return { error: { code: 'target_tab_closed', message: '目标标签页已关闭', retryable: false } };
  }
  if (tab && (isRestrictedTabUrl(tab.url || '') || !safeUrlInfo(tab.url || '').protocol)) {
    return { error: { code: 'restricted_tab', message: '受限页面不可截图', retryable: false } };
  }
  if (tab && tab.active === false) {
    return { error: { code: 'screenshot_target_not_active', message: 'standard 截图使用 captureVisibleTab，仅能截取窗口当前活动标签页；请激活目标页或开启 CDP 诊断模式。', retryable: true } };
  }
  try {
    const dataUrl = await callTabsCaptureVisibleTab(tab?.windowId, { format, quality });
    if (typeof dataUrl !== 'string' || dataUrl.length === 0) throw new Error('captureVisibleTab 未返回图片数据');
    const maxWidth = Number(params.max_width ?? 1440);
    const fitted = await fitImageToBudget(dataUrl, format === 'png' ? 'image/png' : 'image/jpeg', quality, 700000, maxWidth);
    if (!fitted.ok) return { error: { code: fitted.code, message: fitted.message, retryable: false } };
    return {
      result: {
        ...fitted,
        format,
        tab_id: tabId,
        url_path: safePathFromUrl(tab?.url || ''),
        captured_at: new Date().toISOString(),
      },
    };
  } catch (error) {
    return { error: { code: 'screenshot_permission_unavailable', message: '标准模式截图权限不足（扩展未申请 <all_urls> 权限）。可在诊断页显式开启会话级 CDP 诊断模式后重试。', retryable: true } };
  }
}

async function handleBrowserPrimitive(message) {
  const requestId = message.request_id;
  const primitive = message.primitive;
  const mode = message.mode || 'standard';
  const tabId = message.tab_id;
  const params = message.params && typeof message.params === 'object' ? message.params : {};

  if (typeof primitive !== 'string' || !SUPPORTED_PRIMITIVES.includes(primitive)) {
    return primitiveFailure(requestId, typeof primitive === 'string' ? primitive : null, 'unsupported_primitive', `不支持的浏览器原语：${primitive}`, undefined);
  }
  if (mode !== 'standard' && mode !== 'diagnostic_cdp') {
    return primitiveFailure(requestId, primitive, 'unsupported_mode', `不支持的执行模式：${mode}`, tabId);
  }
  const allowsMissingTab = primitive === 'list_tabs' || primitive === 'extension_info' || (primitive === 'navigate' && params.new_tab === true);
  if (!allowsMissingTab && (typeof tabId !== 'number' || !Number.isFinite(tabId) || tabId <= 0)) {
    return primitiveFailure(requestId, primitive, 'tab_id_required', '该原语必须提供有效的 tab_id', undefined);
  }

  try {
    if (primitive === 'extension_info') {
      return primitiveSuccess(requestId, primitive, extensionInfoResult());
    }
    if (primitive === 'list_tabs') {
      return primitiveSuccess(requestId, primitive, await listTabsResult());
    }
    if (primitive === 'network' && mode !== 'diagnostic_cdp') {
      return primitiveFailure(requestId, primitive, 'unsupported_mode', 'network 原语仅在 diagnostic_cdp 模式可用', tabId);
    }
    if (primitive === 'evaluate' && mode !== 'diagnostic_cdp') {
      return primitiveFailure(requestId, primitive, 'unsupported_mode', 'evaluate 原语仅在 diagnostic_cdp 模式可用', tabId);
    }
    if (mode === 'diagnostic_cdp' && ['snapshot', 'navigate', 'click', 'fill', 'upload', 'key_press', 'scroll', 'screenshot', 'network', 'evaluate'].includes(primitive)) {
      const tools = getCdpTools();
      if (!tools) {
        return primitiveFailure(requestId, primitive, 'extension_outdated', '扩展缺少 CDP 模块，请重载扩展', tabId);
      }
      const ownerToken = message.owner_token || params.owner_token || 'default';
      const tokenField = message.diagnostic_confirmation_token ? { diagnostic_confirmation_token: message.diagnostic_confirmation_token } : {};
      const outcome = await tools.invoke(primitive, tabId, { ...params, ...tokenField, owner_token: ownerToken }, { timeoutMs: message.timeout_ms || params.timeout_ms, ownerToken });
      if (outcome.ok) return primitiveSuccess(requestId, primitive, outcome.result, outcome.result?.tab_id ?? tabId);
      const failure = primitiveFailure(requestId, primitive, outcome.error?.code || 'primitive_error', outcome.error?.message || '原语执行失败', tabId, !!outcome.error?.retryable, outcome.error?.details);
      if (outcome.result !== undefined) failure.result = outcome.result;
      return failure;
    }
    if (primitive === 'snapshot' && mode === 'standard') {
      const kind = params.snapshot_kind || 'selectors';
      if (kind !== 'selectors') {
        return primitiveFailure(requestId, primitive, 'unsupported_mode', `standard 模式不支持 snapshot_kind=${kind}`, tabId);
      }
      const out = await runSelectorSnapshot(tabId, params);
      return out.error
        ? primitiveFailure(requestId, primitive, out.error.code, out.error.message, tabId, !!out.error.retryable, out.error.details)
        : primitiveSuccess(requestId, primitive, out.result, tabId);
    }
    if (primitive === 'wait_for') {
      const out = await runWaitFor(tabId, mode, params, message.timeout_ms);
      return out.error
        ? primitiveFailure(requestId, primitive, out.error.code, out.error.message, tabId, !!out.error.retryable, out.error.details)
        : primitiveSuccess(requestId, primitive, out.result, tabId);
    }
    if (primitive === 'screenshot' && mode === 'standard') {
      const out = await runStandardScreenshot(tabId, params);
      return out.error
        ? primitiveFailure(requestId, primitive, out.error.code, out.error.message, tabId, !!out.error.retryable)
        : primitiveSuccess(requestId, primitive, out.result, tabId);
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
    if (message.type === 'diagnostic_session') {
      try {
        const tools = getCdpTools();
        const summary = tools ? await tools.closeSession(message.owner_token || null) : { detached_tabs: [], count: 0 };
        port.postMessage({ type: 'diagnostic_session_result', protocol_version: 1, request_id: message.request_id, ok: true, ...summary });
      } catch (error) {
        port.postMessage({ type: 'diagnostic_session_result', protocol_version: 1, request_id: message.request_id, ok: true, error: String(error) });
      }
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
    try {
      const tools = getCdpTools();
      if (tools) tools.closeSession(null).catch(() => {});
    } catch { }
    console.warn('Moko native host disconnected; retrying in 3s', chrome.runtime.lastError);
    setTimeout(connect, 3000);
  });
}

connect();
