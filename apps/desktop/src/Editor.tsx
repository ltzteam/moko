import { invoke } from '@tauri-apps/api/core';
import { useEffect, useState } from 'react';
import type { PlatformDraft, SourceDocument, TaskResult, ValidationReport } from './types';

const platformNames: Record<string, string> = { xiaohongshu: '小红书图文', twitter: 'Twitter 单条 Post' };

export default function Editor() {
  const [documents, setDocuments] = useState<SourceDocument[]>([]);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [title, setTitle] = useState('未命名文章');
  const [markdown, setMarkdown] = useState('');
  const [selectedPlatforms, setSelectedPlatforms] = useState<string[]>(['xiaohongshu']);
  const [activePlatform, setActivePlatform] = useState('xiaohongshu');
  const [drafts, setDrafts] = useState<Record<string, PlatformDraft>>({});
  const [assetPath, setAssetPath] = useState('');
  const [publishing, setPublishing] = useState(false);
  const [confirming, setConfirming] = useState(false);
  const [aiInstruction, setAiInstruction] = useState('保持事实不变，让表达更清晰');
  const [status, setStatus] = useState('主稿与平台草稿均保存在本机。');
  const draft = drafts[activePlatform] || null;

  async function refreshDocuments() {
    const items = await invoke<SourceDocument[]>('list_documents');
    setDocuments(items);
  }
  useEffect(() => { refreshDocuments().catch((error) => setStatus(String(error))); }, []);

  async function run(action: () => Promise<void>) {
    try { await action(); } catch (error) { setStatus(String(error)); }
  }

  function resetEditor(document: SourceDocument | null) {
    if (Object.keys(drafts).length > 0 && !window.confirm('切换主稿会清空当前编辑器中的平台草稿，请确认已保存需要保留的修改。')) return;
    setSelectedId(document?.id || null);
    setTitle(document?.title || '未命名文章');
    setMarkdown(document?.markdown || '');
    setDrafts({});
  }

  async function saveSource() {
    const saved = selectedId
      ? await invoke<SourceDocument>('update_document', { id: selectedId, title, markdown })
      : await invoke<SourceDocument>('create_document', { title, markdown });
    setSelectedId(saved.id);
    await refreshDocuments();
    return saved;
  }

  async function deriveAll() {
    if (Object.keys(drafts).length > 0 && !window.confirm('重新载入会覆盖当前编辑器中的平台草稿，请先保存需要保留的修改。')) return;
    if (selectedPlatforms.length === 0) throw new Error('请至少选择一个平台');
    const source = await saveSource();
    const loaded: Record<string, PlatformDraft> = {};
    for (const platformId of selectedPlatforms) {
      loaded[platformId] = await invoke<PlatformDraft>('derive_platform_draft', {
        documentId: source.id, platformId,
      });
    }
    setDrafts(loaded);
    setActivePlatform(selectedPlatforms[0]);
    setStatus(`已载入 ${selectedPlatforms.length} 个独立平台草稿。`);
  }

  function updateDraft(next: PlatformDraft) {
    setDrafts((current) => ({ ...current, [activePlatform]: next }));
  }

  async function saveDraft() {
    if (draft) await invoke('update_platform_draft', { draft });
    setStatus('当前平台草稿已保存。');
  }

  async function regenerate() {
    if (!selectedId || !window.confirm(`明确用当前主稿覆盖 ${platformNames[activePlatform]} 草稿？`)) return;
    const regenerated = await invoke<PlatformDraft>('regenerate_platform_draft', {
      documentId: selectedId, platformId: activePlatform,
    });
    updateDraft(regenerated);
    setStatus('已按你的确认重新生成当前平台草稿。');
  }

  async function importImage() {
    if (!draft || !selectedId || !assetPath) return;
    await invoke('import_asset', { draftId: draft.id, sourcePath: assetPath });
    const reloaded = await invoke<PlatformDraft>('derive_platform_draft', {
      documentId: selectedId, platformId: activePlatform,
    });
    updateDraft(reloaded);
    setAssetPath('');
    setStatus('图片已复制到本地素材库并按顺序关联。');
  }

  async function validate() {
    const payloads = selectedPlatforms.map((platform) => drafts[platform]).filter(Boolean);
    if (payloads.length !== selectedPlatforms.length) throw new Error('请先生成所有选中平台的草稿');
    const reports = await invoke<ValidationReport[]>('validate_drafts', { drafts: payloads });
    setStatus(reports.map((report) => report.issues.length
      ? `${report.platform_id}:\n${report.issues.map((issue) => `  [${issue.code}] ${issue.field || '-'} · ${issue.message}`).join('\n')}`
      : `${report.platform_id}: 校验通过`).join('\n'));
  }

  async function requestPublish() {
    const payloads = selectedPlatforms.map((platform) => drafts[platform]).filter(Boolean);
    if (payloads.length !== selectedPlatforms.length) throw new Error('请先生成所有选中平台的草稿');
    setConfirming(true);
    setStatus(`待确认发布：${selectedPlatforms.map((id) => platformNames[id]).join('、')}。`);
  }

  async function publish() {
    const payloads = selectedPlatforms.map((platform) => drafts[platform]).filter(Boolean);
    if (payloads.length !== selectedPlatforms.length) throw new Error('请先生成所有选中平台的草稿');
    setConfirming(false);
    setPublishing(true);
    setStatus('发布任务已提交，正在激活 Chrome 并打开平台页面…');
    try {
      const results = await invoke<TaskResult[]>('publish_drafts', { drafts: payloads });
      setStatus(results.map((result) => `${result.platform_id}: ${result.status} · ${result.message || ''}${result.validation_issues.map((issue) => `\n[${issue.code}] ${issue.message}`).join('')}`).join('\n'));
    } finally { setPublishing(false); }
  }

  async function assistSource(operation: 'rewrite' | 'continue') {
    const revised = await invoke<string>('ai_assist_source', {
      title, markdown, instruction: aiInstruction, operation,
    });
    setMarkdown(revised);
    setStatus('AI 候选内容已载入主稿，尚未自动保存或发布，请审核。');
  }

  async function transformPlatform() {
    if (!draft) return;
    const revised = await invoke<PlatformDraft>('ai_transform_platform', {
      draft, instruction: aiInstruction,
    });
    updateDraft(revised);
    setStatus('AI 候选内容已载入当前平台草稿，请审核后保存。');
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
        <button onClick={() => resetEditor(null)}>新建主稿</button>
        {documents.map((document) => <button className={document.id === selectedId ? 'document active' : 'document'} key={document.id} onClick={() => resetEditor(document)}>
          {document.title}<small>revision {document.revision}</small>
        </button>)}
      </aside>
      <section className="editor-pane">
        <div className="section-heading"><h2>Markdown 主稿</h2><button onClick={() => run(async () => { await saveSource(); setStatus('主稿已保存。'); })}>保存主稿</button></div>
        <label>标题<input value={title} onChange={(event) => setTitle(event.target.value)} /></label>
        <label>正文<textarea className="source" value={markdown} onChange={(event) => setMarkdown(event.target.value)} /></label>
        <label>AI 修改要求<input value={aiInstruction} onChange={(event) => setAiInstruction(event.target.value)} /></label>
        <div className="actions"><button onClick={() => run(() => assistSource('rewrite'))}>AI 改写主稿</button><button onClick={() => run(() => assistSource('continue'))}>AI 续写主稿</button></div>
        <div className="platform-toolbar">
          {Object.entries(platformNames).map(([id, name]) => <label className="check" key={id}><input type="checkbox" checked={selectedPlatforms.includes(id)} onChange={() => {
            setSelectedPlatforms((current) => current.includes(id) ? current.filter((item) => item !== id) : [...current, id]);
            setActivePlatform(id);
          }} />{name}</label>)}
          <button onClick={() => run(deriveAll)}>载入所选平台草稿</button>
          <button onClick={() => run(showHistory)}>发布历史</button>
        </div>
        {Object.keys(drafts).length > 0 && <div className="platform-draft">
          <div className="section-heading"><h2>平台独立草稿</h2><div className="actions"><button onClick={() => run(validate)}>校验所选草稿</button><button disabled={!publishing} onClick={() => run(async () => { await invoke('cancel_active_runs'); setStatus('已请求取消，正在等待底层输入停止。'); })}>取消发布</button><button className="primary" disabled={publishing} onClick={() => run(requestPublish)}>{publishing ? '发布中…' : `发布所选 ${selectedPlatforms.length} 个平台`}</button></div></div>
          {confirming && <div className="confirm-panel"><strong>确认自动发布</strong><p>目标：{selectedPlatforms.map((id) => platformNames[id]).join('、')}。请确认当前草稿、图片和 Chrome 登录账号。</p><div className="actions"><button className="primary" onClick={() => run(publish)}>确认并开始发布</button><button onClick={() => { setConfirming(false); setStatus('已取消本次发布确认。'); }}>取消</button></div></div>}
          <nav>{selectedPlatforms.map((id) => <button key={id} className={id === activePlatform ? 'active' : ''} onClick={() => setActivePlatform(id)}>{platformNames[id]}</button>)}</nav>
          {draft && <>
            <p>源 revision {draft.source_revision}</p>
            <label>平台标题<input value={draft.title || ''} onChange={(event) => updateDraft({ ...draft, title: event.target.value })} /></label>
            <label>平台正文<textarea value={draft.body} onChange={(event) => updateDraft({ ...draft, body: event.target.value })} /></label>
            <label>标签（逗号分隔）<input value={draft.tags.join(',')} onChange={(event) => updateDraft({ ...draft, tags: event.target.value.split(',').map((tag) => tag.trim()).filter(Boolean) })} /></label>
            <p>有序素材：{draft.asset_ids.length ? draft.asset_ids.join(' → ') : '尚未导入'}</p>
            <div className="asset-row"><input value={assetPath} onChange={(event) => setAssetPath(event.target.value)} placeholder="本地图片绝对路径" /><button onClick={() => run(importImage)} disabled={!assetPath}>导入素材</button></div>
            <div className="actions"><button onClick={() => run(transformPlatform)}>AI 改写当前平台</button><button onClick={() => run(saveDraft)}>保存当前平台草稿</button><button onClick={() => run(regenerate)}>从主稿重新生成</button></div>
          </>}
        </div>}
        <pre>{status}</pre>
      </section>
    </div>
  );
}
