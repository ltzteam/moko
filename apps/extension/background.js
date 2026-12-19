const PROTOCOL_VERSION = 1;
const HOST_NAME = 'com.moko.native_host';

function errorResponse(requestId, error) {
  return {
    type: 'error',
    protocol_version: PROTOCOL_VERSION,
    request_id: requestId || null,
    error: String(error),
  };
}

function connect() {
  const port = chrome.runtime.connectNative(HOST_NAME);

  port.onMessage.addListener(async (message) => {
    if (message.protocol_version !== PROTOCOL_VERSION || message.type !== 'observe') {
      port.postMessage(errorResponse(message.request_id, 'Unsupported request'));
      return;
    }

    try {
      const [activeTab] = await chrome.tabs.query({ active: true, currentWindow: true });
      const tab = message.query?.tab_id
        ? await chrome.tabs.get(message.query.tab_id)
        : activeTab;
      if (!tab || !tab.id) throw new Error('No target Chrome tab');
      const response = await chrome.tabs.sendMessage(tab.id, {
        type: 'moko.observe',
        request_id: message.request_id,
        query: message.query,
      });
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
