import { invoke } from '@tauri-apps/api/core';
import { useEffect, useState } from 'react';

export default function BrowserPanel() {
  const [connected, setConnected] = useState(false);
  const [busy, setBusy] = useState(false);
  const [status, setStatus] = useState('正在检查浏览器组件…');

  async function refresh() {
    const value = await invoke<boolean>('extension_connected');
    setConnected(value);
    setStatus(value ? 'Extension 已连接，可以使用当前 Chrome 账号发布。' : 'Extension 尚未连接，请点击一键安装或修复。');
  }
  useEffect(() => { refresh().catch((error) => setStatus(String(error))); }, []);

  async function setup() {
    if (!window.confirm('安装组件需要正常退出并重启 Chrome。现有标签页、Cookie 和平台登录账号会继续使用。是否继续？')) return;
    setBusy(true);
    try {
      await invoke<string>('setup_browser');
      setStatus('组件已配置，Chrome 正在启动，等待 Extension 连接…');
      window.setTimeout(() => { refresh().catch((error) => setStatus(String(error))); }, 2000);
    } catch (error) { setStatus(String(error)); }
    finally { setBusy(false); }
  }

  return <section className="fixture-panel">
    <h2>浏览器自动化</h2>
    <div className="connection-card">
      <strong>{connected ? '已连接' : '未连接'}</strong>
      <p>{status}</p>
    </div>
    <p>复用你当前的 Chrome Profile、Cookie 和平台账号。固定 Extension ID：<code>jijmbokeffcbnccpkmgffonfhjajgaaj</code></p>
    <p>App 自动注册 Native Host；如果组件尚未安装，只会在你确认后正常重启 Chrome，不会强制结束进程。</p>
    <div className="actions">
      <button className="primary" disabled={busy} onClick={setup}>{busy ? '正在配置…' : '一键安装 / 修复浏览器组件'}</button>
      <button onClick={() => refresh().catch((error) => setStatus(String(error)))}>重新检查连接</button>
    </div>
  </section>;
}
