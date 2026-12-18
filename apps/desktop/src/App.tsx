import { useState } from 'react';
import AiSettings from './AiSettings';
import Editor from './Editor';
import FixturePanel from './FixturePanel';

export default function App() {
  const [tab, setTab] = useState<'editor' | 'fixture' | 'ai'>('editor');
  return (
    <main>
      <header><p className="eyebrow">MOKO · LOCAL FIRST</p><h1>共创与可靠分发</h1></header>
      <nav><button className={tab === 'editor' ? 'active' : ''} onClick={() => setTab('editor')}>文章与平台草稿</button><button className={tab === 'fixture' ? 'active' : ''} onClick={() => setTab('fixture')}>自动化验收</button><button className={tab === 'ai' ? 'active' : ''} onClick={() => setTab('ai')}>AI 设置</button></nav>
      {tab === 'editor' ? <Editor /> : tab === 'fixture' ? <FixturePanel /> : <AiSettings />}
    </main>
  );
}
