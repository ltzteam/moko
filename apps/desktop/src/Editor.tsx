import { invoke } from '@tauri-apps/api/core';
import { useEffect, useState } from 'react';
import type { PlatformDraft, SourceDocument, TaskResult } from './types';

export default function Editor() {
  const [documents, setDocuments] = useState<SourceDocument[]>([]);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [title, setTitle] = useState('未命名文章');
  const [markdown, setMarkdown] = useState('');
  const [platform, setPlatform] = useState('xiaohongshu');
  const [draft, setDraft] = useState<PlatformDraft | null>(null);
  const [assetPath, setAssetPath] = useState('');
  const [status, setStatus] = useState('主稿与平台草稿均保存在本机。');

  async function refreshDocuments() {
    const items = await invoke<SourceDocument[]>('list_documents');
    setDocuments(items);
    return items;
  }

  useEffect(() => { refreshDocuments().catch((error) => setStatus(String(error))); }, []);

  function selectDocument(document: SourceDocument) {
    setSelectedId(document.id);
    setTitle(document.title);
    setMarkdown(document.markdown);
    setDraft(null);
  }

  async function saveSource() {
    const saved = selectedId
      ? await invoke<SourceDocument>('update_document', { id: selectedId, title, markdown })
      : await invoke<SourceDocument>('create_document', { title, markdown });
    setSelectedId(saved.id);
    setTitle(saved.title);
    setMarkdown(saved.markdown);
    await refreshDocuments();
    return saved;
  }

  async function run(action: () => Promise<void>) {
    try { await action(); } catch (error) { setStatus(String(error)); }
  }

  async function derive() {
    const source = await saveSource();
    const derived = await invoke<PlatformDraft>('derive_platform_draft', {
      documentId: source.id, platformId: platform,
    });
    setDraft(derived);
    setStatus(`已载入 ${platform} 草稿，基于主稿 revision ${derived.source_revision}。`);
  }

  async function saveDraft() {
    if (!draft) return;
    await invoke('update_platform_draft', { draft });
    setStatus('平台草稿已保存。');
  }

  async function regenerate() {
    if (!selectedId || !window.confirm('明确用当前主稿覆盖此平台草稿？')) return;
    const regenerated = await invoke<PlatformDraft>('regenerate_platform_draft', {
      documentId: selectedId, platformId: platform,
    });
    setDraft(regenerated);
    setStatus('已按你的确认重新生成平台草稿。');
  }

  async function importImage() {
    if (!draft || !assetPath) return;
    await invoke('import_asset', { draftId: draft.id, sourcePath: assetPath });
    const reloaded = await invoke<PlatformDraft>('derive_platform_draft', {
      documentId: selectedId, platformId: platform,
    });
    setDraft(reloaded);
    setAssetPath('');
    setStatus('图片已复制到本地素材库并按顺序关联。');
  }

  async function showHistory() {
    const history = await invoke<TaskResult[]>('list_task_results', { limit: 20 });
    setStatus(history.length
      ? history.map((task) => `${task.platform_id}: ${task.status} · ${task.message || ''}`).join('\n')
      : '暂无发布记录。');
  }

  return (
    <div className="workspace">
      <aside>
        <button onClick={() => run(async () => {
          setSelectedId(null); setTitle('未命名文章'); setMarkdown(''); setDraft(null);
        })}>新建主稿</button>
        {documents.map((document) => (
          <button className={document.id === selectedId ? 'document active' : 'document'} key={document.id} onClick={() => selectDocument(document)}>
            {document.title}<small>revision {document.revision}</small>
          </button>
        ))}
      </aside>
      <section className="editor-pane">
        <div className="section-heading"><h2>Markdown 主稿</h2><button onClick={() => run(async () => { await saveSource(); setStatus('主稿已保存。'); })}>保存主稿</button></div>
        <label>标题<input value={title} onChange={(event) => setTitle(event.target.value)} /></label>
        <label>正文<textarea className="source" value={markdown} onChange={(event) => setMarkdown(event.target.value)} /></label>
        <div className="platform-toolbar">
          <select value={platform} onChange={(event) => { setPlatform(event.target.value); setDraft(null); }}>
            <option value="xiaohongshu">小红书图文</option>
            <option value="twitter">Twitter 单条 Post</option>
          </select>
          <button onClick={() => run(derive)}>载入 / 生成平台草稿</button>
          <button onClick={showHistory}>发布历史</button>
        </div>
        {draft && <div className="platform-draft">
          <div className="section-heading"><h2>{platform} 独立草稿</h2><span>源 revision {draft.source_revision}</span></div>
          <label>平台标题<input value={draft.title || ''} onChange={(event) => setDraft({ ...draft, title: event.target.value })} /></label>
          <label>平台正文<textarea value={draft.body} onChange={(event) => setDraft({ ...draft, body: event.target.value })} /></label>
          <label>标签（逗号分隔）<input value={draft.tags.join(',')} onChange={(event) => setDraft({ ...draft, tags: event.target.value.split(',').map((tag) => tag.trim()).filter(Boolean) })} /></label>
          <p>有序素材：{draft.asset_ids.length ? draft.asset_ids.join(' → ') : '尚未导入'}</p>
          <div className="asset-row"><input value={assetPath} onChange={(event) => setAssetPath(event.target.value)} placeholder="本地图片绝对路径" /><button onClick={() => run(importImage)} disabled={!assetPath}>导入素材</button></div>
          <div className="actions"><button className="primary" onClick={() => run(saveDraft)}>保存平台草稿</button><button onClick={() => run(regenerate)}>从主稿重新生成</button></div>
        </div>}
        <pre>{status}</pre>
      </section>
    </div>
  );
}
