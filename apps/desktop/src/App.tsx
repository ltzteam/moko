import { invoke } from '@tauri-apps/api/core';
import { useState } from 'react';

export default function App() {
  const [title, setTitle] = useState('本地测试标题');
  const [body, setBody] = useState('这是一篇只发布到本地测试页的正文。');
  const [assetPath, setAssetPath] = useState('');
  const [output, setOutput] = useState('尚未连接检查');

  async function observe() {
    try {
      const connected = await invoke<boolean>('extension_connected');
      if (!connected) throw new Error('Extension 未连接，请先启动 Native Host');
      const observation = await invoke('observe_page');
      setOutput(JSON.stringify(observation, null, 2));
    } catch (error) {
      setOutput(String(error));
    }
  }

  async function runFixture() {
    try {
      const result = await invoke('run_fixture', { title, body, assetPath });
      setOutput(JSON.stringify(result, null, 2));
    } catch (error) {
      setOutput(String(error));
    }
  }

  return (
    <main>
      <header><p className="eyebrow">MOKO · PHASE 2</p><h1>本地自动化验收</h1></header>
      <section>
        <p>在 Chrome 打开 <code>fixtures/local-editor.html</code>，并保持它位于前台。</p>
        <label>标题<input value={title} onChange={(event) => setTitle(event.target.value)} /></label>
        <label>正文<textarea value={body} onChange={(event) => setBody(event.target.value)} /></label>
        <label>本地图片绝对路径<input value={assetPath} onChange={(event) => setAssetPath(event.target.value)} placeholder="/Users/.../image.png" /></label>
        <div className="actions">
          <button onClick={observe}>读取页面观察</button>
          <button className="primary" onClick={runFixture} disabled={!assetPath}>运行本地发布流程</button>
        </div>
      </section>
      <pre>{output}</pre>
    </main>
  );
}
