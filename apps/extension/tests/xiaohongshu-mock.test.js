import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const html = readFileSync(new URL('../../../fixtures/xiaohongshu-creator/index.html', import.meta.url), 'utf8');

test('Xiaohongshu mock preserves all adapter selector contracts', () => {
  const required = [
    'class="upload-wrapper main-upload"',
    'class="upload-container"',
    'class="upload-wrapper initial-surface"',
    'class="upload-input" type="file" multiple accept=".jpg,.jpeg,.png,.webp"',
    'class="img-preview-area"',
    '图片编辑',
    '/18',
    'feature-guide-anchor',
    'img-container',
    'format-img',
    'img-idx',
    'close-btn hoverShow',
    'class="d-input --color-text-title --color-bg-fill"',
    'class="max_suffix"',
    'role="textbox" contenteditable="true"',
    '输入正文描述，真诚有价值的分享予人温暖',
    'class="editor-length-wrapper"',
    'class="max-length"',
    'id="creator-editor-topic-container" class="items"',
    'class="item is-selected"',
    'class="num newTopic"',
    'tiptap-topic',
    'content-hide',
    'class="image-editor-ai-guide" role="dialog"',
    '<xhs-publish-btn',
    'shadowrootmode="closed"',
    'is-save-draft="true"',
    'submit-text="发布"',
    'save-text="暂存离开"',
    '<button type="button" class="ce-btn bg-red" aria-busy="false" aria-disabled="false">发布</button>',
    'class="setting-row post-time-switch" id="scheduleSetting"',
    'id="scheduleSwitch" class="d-switch" role="switch" type="button"',
    'class="success-container"',
    '内容设置',
    '原创声明',
    'class="verify-container" role="dialog"',
  ];
  for (const fragment of required) assert.ok(html.includes(fragment), `missing ${fragment}`);
});

test('Xiaohongshu mock includes normal and failure scenario drivers', () => {
  for (const scenario of ['normal', 'guide', 'plain-topics', 'existing', 'captcha', 'upload-mismatch', 'account-change', 'no-success', 'error-dialog', 'length-error', 'schedule-on', 'schedule-stuck', 'schedule-unknown', 'save-draft', 'video', 'video-fail']) {
    assert.ok(html.includes(scenario), `missing scenario ${scenario}`);
  }
  assert.ok(html.includes("userId: 'local-user-1'"));
  assert.ok(!html.includes('fetch('));
  assert.ok(!html.includes('XMLHttpRequest'));
});
