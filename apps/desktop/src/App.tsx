import { useState } from 'react';
import AiSettings from './AiSettings';
import BrowserPanel from './BrowserPanel';
import Editor from './Editor';
import FixturePanel from './FixturePanel';

type Tab = 'browser' | 'editor' | 'fixture' | 'ai';

export default function App() {
  const [tab, setTab] = useState<Tab>('browser');
  return (
    <main>
      <header><p className="eyebrow">MOKO · LOCAL FIRST</p><h1>共创与可靠分发</h1></header>
      <nav>
        <button className={tab === 'browser' ? 'active' : ''} onClick={() => setTab('browser')}>浏览器</button>
        <button className={tab === 'editor' ? 'active' : ''} onClick={() => setTab('editor')}>文章与平台草稿</button>
        <button className={tab === 'fixture' ? 'active' : ''} onClick={() => setTab('fixture')}>自动化验收</button>
        <button className={tab === 'ai' ? 'active' : ''} onClick={() => setTab('ai')}>AI 设置</button>
      </nav>
      {tab === 'browser' && <BrowserPanel />}
      {tab === 'editor' && <Editor />}
      {tab === 'fixture' && <FixturePanel />}
      {tab === 'ai' && <AiSettings />}
    </main>
  );
}
