import { invoke } from '@tauri-apps/api/core';
import { useEffect, useState } from 'react';

export default function AiSettings() {
  const [apiKey, setApiKey] = useState('');
  const [configured, setConfigured] = useState(false);
  const [status, setStatus] = useState('密钥仅保存在 macOS Keychain，不写入文章数据库。');

  async function refresh() {
    setConfigured(await invoke<boolean>('anthropic_key_configured'));
  }
  useEffect(() => { refresh().catch((error) => setStatus(String(error))); }, []);

  async function run(action: () => Promise<void>) {
    try { await action(); } catch (error) { setStatus(String(error)); }
  }

  return <section className="fixture-panel">
    <h2>Claude 共创设置</h2>
    <p>默认模型：<code>claude-opus-5-5</code>。启用 adaptive thinking 与服务端 refusal fallback。AI 结果必须经你审核，发布流程不会调用模型。</p>
    <p>状态：{configured ? 'Keychain 中已有密钥' : '尚未配置密钥'}</p>
    <label>API Key<input type="password" autoComplete="off" value={apiKey} onChange={(event) => setApiKey(event.target.value)} placeholder="sk-ant-…" /></label>
    <div className="actions">
      <button className="primary" disabled={!apiKey} onClick={() => run(async () => {
        await invoke('save_anthropic_key', { apiKey }); setApiKey(''); await refresh(); setStatus('密钥已写入 Keychain。');
      })}>保存到 Keychain</button>
      <button disabled={!configured} onClick={() => run(async () => {
        await invoke('clear_anthropic_key'); await refresh(); setStatus('密钥已从 Keychain 删除。');
      })}>删除密钥</button>
    </div>
    <pre>{status}</pre>
  </section>;
}
