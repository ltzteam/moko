// 受控网络观察模块：仅观察 Network 域事件与按需读取响应体，绝不拦截/改写请求或读取 Cookie/Authorization 头。
function createNetworkObserver(chrome, ops) {
  const DEFAULT_METHODS = ['GET', 'POST', 'PUT', 'PATCH', 'DELETE'];
  const DEFAULT_RESOURCE_TYPES = new Set(['XHR', 'Fetch', 'Document']);
  const TTL_MS = 15 * 60 * 1000;
  const buffers = new Map(); // tabId -> buffer
  const nowFn = ops.now || (() => Date.now());

  function makeError(code, message, retryable = false) {
    const e = new Error(message);
    e.code = code;
    e.retryable = retryable;
    return e;
  }

  function redactUrl(rawUrl) {
    try {
      const u = new URL(rawUrl || '');
      const origin = u.protocol === 'http:' || u.protocol === 'https:' ? u.origin : '';
      const keys = [];
      const seen = new Set();
      for (const key of u.searchParams.keys()) {
        if (!seen.has(key)) { seen.add(key); keys.push(key); }
      }
      const query = keys.length > 0 ? `?${keys.map((k) => `${encodeURIComponent(k)}=<redacted>`).join('&')}` : '';
      return { origin, path: `${u.pathname || '/'}${query}` };
    } catch {
      return { origin: '', path: '' };
    }
  }

  function sweepTtl(buf) {
    const cutoff = nowFn() - TTL_MS;
    const alive = buf.entries.filter((entry) => entry.createdAtMs >= cutoff);
    if (alive.length !== buf.entries.length) {
      const aliveIds = new Set(alive.map((e) => e.request_id));
      buf.entries = alive;
      buf.order = buf.order.filter((id) => aliveIds.has(id));
      for (const id of Array.from(buf.byId.keys())) {
        if (!aliveIds.has(id)) buf.byId.delete(id);
      }
    }
  }

  function matchesList(entry, params) {
    const filters = Array.isArray(params?.url_includes) ? params.url_includes.filter((s) => typeof s === 'string' && s.length > 0) : [];
    if (filters.length > 0) {
      const hay = entry.origin + entry.path;
      if (!filters.some((f) => hay.includes(f))) return false;
    }
    if (typeof params?.after_timestamp === 'number' && entry.timestamp <= params.after_timestamp) return false;
    return true;
  }

  function metaOf(entry) {
    return {
      request_id: entry.request_id,
      method: entry.method,
      origin: entry.origin,
      path: entry.path,
      status: entry.status,
      mime_type: entry.mime_type,
      timestamp: entry.timestamp,
      size_estimate: entry.size_estimate,
    };
  }

  function handleEvent(tabId, method, params) {
    if (!method || !method.startsWith('Network.')) return;
    const buf = buffers.get(tabId);
    if (!buf || !buf.active) return;
    sweepTtl(buf);

    if (method === 'Network.requestWillBeSent') {
      const requestId = String(params.requestId || '');
      if (!requestId || buf.byId.has(requestId)) return;
      const request = params.request || {};
      const httpMethod = String(request.method || 'GET').toUpperCase();
      if (!buf.methods.has(httpMethod)) return;
      const resourceType = String(params.type || '');
      if (buf.resourceTypes && resourceType && !buf.resourceTypes.has(resourceType)) return;

      const rawUrl = String(request.url || '');
      const urlIncludes = buf.urlIncludes;
      if (urlIncludes.length > 0 && !urlIncludes.some((f) => rawUrl.includes(f))) return;

      const redacted = redactUrl(rawUrl);
      const entry = {
        request_id: requestId,
        method: httpMethod,
        origin: redacted.origin,
        path: redacted.path,
        status: null,
        mime_type: '',
        timestamp: Number.isFinite(params.timestamp) ? params.timestamp : nowFn(),
        size_estimate: 0,
        createdAtMs: nowFn(),
      };
      buf.entries.push(entry);
      buf.order.push(requestId);
      buf.byId.set(requestId, entry);
      while (buf.order.length > buf.maxEntries) {
        const oldest = buf.order.shift();
        if (oldest !== undefined) {
          buf.byId.delete(oldest);
          const idx = buf.entries.findIndex((e) => e.request_id === oldest);
          if (idx >= 0) buf.entries.splice(idx, 1);
          buf.droppedCount += 1;
        }
      }
    } else if (method === 'Network.responseReceived') {
      const entry = buf.byId.get(String(params.requestId || ''));
      if (!entry) return;
      const response = params.response || {};
      if (typeof response.status === 'number') entry.status = response.status;
      if (typeof response.mimeType === 'string') entry.mime_type = response.mimeType;
      if (typeof response.encodedDataLength === 'number' && response.encodedDataLength > 0) entry.size_estimate = response.encodedDataLength;
    } else if (method === 'Network.loadingFinished') {
      const entry = buf.byId.get(String(params.requestId || ''));
      if (entry && typeof params.encodedDataLength === 'number') entry.size_estimate = params.encodedDataLength;
    }
  }

  async function sendBestEffort(tabId, method, params) {
    try {
      if (typeof ops.sendRaw === 'function') await ops.sendRaw(tabId, method, params);
      else await ops.sendCdp(tabId, method, params, 2000);
    } catch { /* 调试器已断开时忽略恢复命令失败 */ }
  }

  async function restoreCacheAndDisable(tabId, buf) {
    if (!buf) return;
    if (buf.cacheDisabledByUs) {
      await sendBestEffort(tabId, 'Network.setCacheDisabled', { cacheDisabled: false });
    }
    await sendBestEffort(tabId, 'Network.disable', {});
  }

  async function stopForTab(tabId) {
    const buf = buffers.get(tabId);
    buffers.delete(tabId);
    if (buf) buf.active = false;
    if (buf) await restoreCacheAndDisable(tabId, buf);
    return { stopped: true, tab_id: tabId, cleared_entries: buf ? buf.entries.length : 0 };
  }

  function clearForTab(tabId) {
    const buf = buffers.get(tabId);
    buffers.delete(tabId);
    if (buf) {
      buf.active = false;
      // onDetach / tabs.onRemoved 同步清理钩子：本地状态立即清空，同时尽力恢复缓存设置
      void restoreCacheAndDisable(tabId, buf);
    }
  }

  async function handle(tabId, params, ctx) {
    const cmd = params.cmd || params.action || 'list';
    if (!['start', 'stop', 'list', 'detail'].includes(cmd)) {
      throw makeError('invalid_network_cmd', `network 仅支持 start/stop/list/detail，不支持：${cmd}`);
    }

    if (cmd === 'start') {
      await ops.ensureAttached(tabId, ctx?.ownerToken || 'default', ctx?.timeoutMs || 10000);
      if (buffers.has(tabId)) await stopForTab(tabId);

      const maxEntriesRaw = Number(params.max_entries ?? 200);
      const maxEntries = Math.min(500, Math.max(1, Number.isFinite(maxEntriesRaw) ? maxEntriesRaw : 200));
      const maxBodyRaw = Number(params.max_body_bytes ?? 65536);
      const maxBodyBytes = Math.min(256 * 1024, Math.max(1024, Number.isFinite(maxBodyRaw) ? maxBodyRaw : 65536));
      const urlIncludes = Array.isArray(params.url_includes) ? params.url_includes.filter((s) => typeof s === 'string' && s.length > 0).slice(0, 50) : [];
      const methods = (Array.isArray(params.methods) && params.methods.length > 0 ? params.methods : DEFAULT_METHODS).map((m) => String(m).toUpperCase());
      const resourceTypes = Array.isArray(params.resource_types) && params.resource_types.length > 0
        ? new Set(params.resource_types.map(String))
        : urlIncludes.length === 0 ? DEFAULT_RESOURCE_TYPES : null;
      const disableCache = params.disable_cache === true;

      await ops.sendCdp(tabId, 'Network.enable', {}, ctx?.timeoutMs || 10000);
      if (disableCache) {
        await ops.sendCdp(tabId, 'Network.setCacheDisabled', { cacheDisabled: true }, ctx?.timeoutMs || 10000);
      }
      buffers.set(tabId, {
        active: true,
        entries: [],
        order: [],
        byId: new Map(),
        maxEntries,
        maxBodyBytes,
        urlIncludes,
        methods: new Set(methods),
        resourceTypes,
        cacheDisabledByUs: disableCache,
        droppedCount: 0,
      });
      return { started: true, tab_id: tabId, max_entries: maxEntries, max_body_bytes: maxBodyBytes, disable_cache: disableCache };
    }

    if (cmd === 'stop') {
      return stopForTab(tabId);
    }

    if (cmd === 'list') {
      const buf = buffers.get(tabId);
      if (!buf || !buf.active) return { active: false, tab_id: tabId, entries: [], dropped_count: 0, total: 0 };
      sweepTtl(buf);
      const items = buf.entries.filter((entry) => matchesList(entry, params)).map(metaOf);
      return { active: true, tab_id: tabId, entries: items, dropped_count: buf.droppedCount, total: items.length };
    }

    // detail
    const buf = buffers.get(tabId);
    const requestId = String(params.request_id || '');
    if (!buf || !buf.active || !requestId) throw makeError('network_request_not_found', '未找到该请求记录（请确认 tab_id 与 request_id 属于当前抓包缓冲）');
    sweepTtl(buf);
    const entry = buf.byId.get(requestId);
    if (!entry) throw makeError('network_request_not_found', `请求 ${requestId} 不在当前 tab 的缓冲内`);

    const out = metaOf(entry);
    if (params.include_body !== true) return { ...out, include_body: false };

    let bodyResp;
    try {
      bodyResp = await ops.sendCdp(tabId, 'Network.getResponseBody', { requestId }, ctx?.timeoutMs || 10000);
    } catch (error) {
      return { ...out, include_body: true, body_omitted: true, body_error: String(error?.message || error) };
    }

    const mime = String(entry.mime_type || '').toLowerCase();
    const isTextMime = mime.startsWith('text/') || mime.includes('json') || mime.includes('xml') || mime.includes('javascript') || mime.includes('x-www-form-urlencoded');
    if (!isTextMime) {
      const byteSize = bodyResp?.base64Encoded
        ? Math.floor(String(bodyResp.body || '').replace(/\s/g, '').length * 3 / 4)
        : String(bodyResp?.body || '').length;
      return { ...out, include_body: true, body_omitted: true, byte_size: byteSize || entry.size_estimate };
    }

    let text = String(bodyResp?.body || '');
    if (bodyResp?.base64Encoded) {
      try {
        const binary = atob(text);
        const bytes = new Uint8Array(binary.length);
        for (let i = 0; i < binary.length; i += 1) bytes[i] = binary.charCodeAt(i);
        text = typeof TextDecoder !== 'undefined' ? new TextDecoder().decode(bytes) : decodeURIComponent(escape(binary));
      } catch {
        try { text = atob(text); } catch { /* 保留原文 */ }
      }
    }

    // 掩码 JSON 顶层敏感键
    if (mime.includes('json') || text.trim().startsWith('{')) {
      try {
        const parsed = JSON.parse(text);
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          const masked = {};
          for (const [k, v] of Object.entries(parsed)) {
            masked[k] = /token|cookie|authorization|session|secret/i.test(k) ? '<redacted>' : v;
          }
          text = JSON.stringify(masked);
        }
      } catch { /* 非完整 JSON 按纯文本截断 */ }
    }

    const truncated = text.length > buf.maxBodyBytes;
    if (truncated) text = text.slice(0, buf.maxBodyBytes);
    return { ...out, include_body: true, body: text, truncated, byte_size: text.length, body_omitted: false };
  }

  function activeTabs() {
    return Array.from(buffers.keys());
  }

  return { handle, onEvent: handleEvent, clearForTab, stopForTab, activeTabs };
}
