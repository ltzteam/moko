import { invoke } from '@tauri-apps/api/core';
import { useState } from 'react';

export default function FixturePanel() {
  const [title, setTitle] = useState('本地测试标题');
  const [body, setBody] = useState('这是一篇只发布到本地测试页的正文。');
  const [assetPath, setAssetPath] = useState('');
  const [output, setOutput] = useState('在 Chrome 打开本地 fixture 后再运行。');

  async function run(command: 'observe_page' | 'run_fixture') {
    try {
      if (command === 'run_fixture') {
        const connected = await invoke<boolean>('extension_connected');
        if (!connected) throw new Error('Extension 未连接');
      }
      const result = command === 'observe_page'
        ? await invoke(command)
        : await invoke(command, { title, body, assetPath });
      setOutput(JSON.stringify(result, null, 2));
    } catch (error) { setOutput(String(error)); }
  }

  return <section className="fixture-panel">
    <h2>本地自动化验收</h2>
    <p>目标：<code>fixtures/local-editor.html</code>。此面板不连接真实社区。</p>
    <label>标题<input value={title} onChange={(event) => setTitle(event.target.value)} /></label>
    <label>正文<textarea value={body} onChange={(event) => setBody(event.target.value)} /></label>
    <label>本地图片绝对路径<input value={assetPath} onChange={(event) => setAssetPath(event.target.value)} /></label>
    <div className="actions"><button onClick={() => run('observe_page')}>读取页面观察</button><button onClick={async () => { await invoke('cancel_active_runs'); setOutput('已请求取消，等待底层输入停止。'); }}>取消运行</button><button className="primary" disabled={!assetPath} onClick={() => run('run_fixture')}>运行本地发布流程</button></div>
    <pre>{output}</pre>
  </section>;
}
