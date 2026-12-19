import { invoke } from '@tauri-apps/api/core';
import { useEffect, useState } from 'react';

interface Diagnostics {
  manifest_present: boolean;
  manifest_has_stable_id: boolean;
  host_binary_present: boolean;
  extension_dir_present: boolean;
}

export default function BrowserPanel() {
  const [connected, setConnected] = useState(false);
  const [busy, setBusy] = useState(false);
  const [status, setStatus] = useState('正在检查浏览器组件…');

  async function refresh() {
    const [value, diagnostics] = await Promise.all([
      invoke<boolean>('extension_connected'),
      invoke<Diagnostics>('browser_diagnostics'),
    ]);
    setConnected(value);
    if (value) setStatus('Extension 已连接，可以使用当前 Chrome 账号发布。');
    else if (!diagnostics.manifest_present) setStatus('Native Messaging 配置缺失，请点击一键安装。');
    else if (!diagnostics.manifest_has_stable_id) setStatus('Native Messaging 中的 Extension ID 不匹配，请点击一键修复。');
    else if (!diagnostics.host_binary_present) setStatus('Native Host 未构建，请先运行 make native-host。');
    else if (!diagnostics.extension_dir_present) setStatus('找不到内置 Extension，请重新安装 Moko。');
    else setStatus('配置已就绪，Extension 正在自动重连，请稍候。');
  }
  useEffect(() => {
    refresh().catch((error) => setStatus(String(error)));
    const timer = window.setInterval(() => { refresh().catch(() => {}); }, 5000);
    return () => window.clearInterval(timer);
  }, []);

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
