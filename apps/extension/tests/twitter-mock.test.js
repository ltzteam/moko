import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const html = readFileSync(new URL('../../../fixtures/twitter/index.html', import.meta.url), 'utf8');

test('Twitter mock preserves all adapter selector contracts', () => {
  const required = [
    'data-testid="AppTabBar_Profile_Link"',
    'href="/moko_local"',
    'role="dialog" aria-label="撰写帖子"',
    'data-testid="tweetTextarea_0"',
    'contenteditable="true"',
    'data-testid="attachments"',
    'data-testid="toolBarAttachmentButton"',
    'data-testid="fileInput"',
    'data-testid="tweetButton"',
    'toast.setAttribute(\'data-testid\', \'toast\')',
    'Your post was sent. View',
    'data-testid="loginButton"',
  ];
  for (const fragment of required) assert.ok(html.includes(fragment), `missing ${fragment}`);
});

test('Twitter mock includes all scenario drivers and performs no network calls', () => {
  for (const scenario of ['normal', 'text-only', 'existing', 'login', 'captcha', 'upload-mismatch', 'account-change', 'no-success', 'error-dialog', 'length-error']) {
    assert.ok(html.includes(scenario), `missing scenario ${scenario}`);
  }
  assert.ok(html.includes('role="progressbar"'));
  assert.ok(html.includes('setTimeout('));
  assert.ok(html.includes('纯文字测试'));
  assert.ok(!html.includes('fetch('));
  assert.ok(!html.includes('XMLHttpRequest'));
  assert.ok(!html.includes('WebSocket'));
});
