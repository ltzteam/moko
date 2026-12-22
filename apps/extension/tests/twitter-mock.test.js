import vm from 'node:vm';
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
    'data-testid="SideNav_NewTweet_Button"',
    'toast.setAttribute(\'data-testid\', \'toast\')',
    'Your post was sent. View',
    'data-testid="loginButton"',
  ];
  for (const fragment of required) assert.ok(html.includes(fragment), `missing ${fragment}`);
});

test('Twitter mock includes all scenario drivers and performs no network calls', () => {
  for (const scenario of ['normal', 'text-only', 'slow-load', 'existing', 'login', 'captcha', 'upload-mismatch', 'account-change', 'no-success', 'error-dialog', 'length-error']) {
    assert.ok(html.includes(scenario), `missing scenario ${scenario}`);
  }
  assert.ok(html.includes('role="progressbar"'));
  assert.ok(html.includes('setTimeout('));
  assert.ok(html.includes('纯文字测试'));
  assert.ok(!html.includes('fetch('));
  assert.ok(!html.includes('XMLHttpRequest'));
  assert.ok(!html.includes('WebSocket'));
});

test('Twitter mock JS shows progressbar inside attachments before adding preview images', () => {
  const scriptMatch = html.match(/<script>([\s\S]*?)<\/script>/);
  assert.ok(scriptMatch, 'inline script exists');
  const source = scriptMatch[1];

  function runMock(search) {
    const timers = [];
    const listenersById = {};
    function makeElement(tag) {
      return {
        tagName: String(tag).toUpperCase(),
        children: [],
        parent: null,
        hidden: false,
        value: '',
        innerText: '',
        textContent: '',
        innerHTML: '',
        dataset: {},
        style: {},
        attributes: {},
        setAttribute(name, value) { this.attributes[name] = String(value); },
        cloneNode() { const copy = makeElement(this.tagName); Object.assign(copy.attributes, this.attributes); return copy; },
        getAttribute(name) { return this.attributes[name] ?? null; },
        appendChild(child) { child.parent = this; this.children.push(child); return child; },
        remove() {
          if (!this.parent) return;
          const index = this.parent.children.indexOf(this);
          if (index >= 0) this.parent.children.splice(index, 1);
          this.parent = null;
        },
        querySelectorAll(selector) {
          return selector === 'img' ? this.children.filter((child) => child.tagName === 'IMG') : [];
        },
        addEventListener(type, handler) {
          if (!this._listeners) this._listeners = {};
          this._listeners[type] = handler;
        },
      };
    }

    const byId = {};
    for (const id of ['profileLink', 'composerDialog', 'bodyEditor', 'attachments', 'fileInput', 'postButton', 'counter', 'lengthErrorSlot', 'modalHost', 'toastHost', 'textOnlyNote']) {
      byId[id] = makeElement('div');
    }
    byId.fileInput.tagName = 'INPUT';
    byId.composerDialog.hidden = true;
    const progressProto = makeElement('div');
    progressProto.setAttribute('role', 'progressbar');
    byId.progressTemplate = { content: { firstElementChild: progressProto } };

    const documentStub = {
      body: { dataset: {} },
      getElementById(id) { return byId[id] || (byId[id] = makeElement('div')); },
      createElement(tag) { return makeElement(tag); },
      querySelector() { return makeElement('main'); },
    };
    const context = {
      document: documentStub,
      location: { search, pathname: '/fixtures/twitter/' },
      history: { replaceState() {} },
      URLSearchParams,
      URL: { createObjectURL: (file) => `blob:${file.name}` },
      setTimeout(callback) { timers.push(callback); return timers.length; },
    };
    vm.runInNewContext(source, context);
    return { byId, timers, fire(id, type) { byId[id]._listeners?.[type]?.(); } };
  }

  const normal = runMock('?scenario=normal');
  assert.equal(normal.byId.composerDialog.hidden, true, 'modal starts closed on home feed');
  normal.fire('sideNavPostButton', 'click');
  assert.equal(normal.byId.composerDialog.hidden, false, 'clicking sidebar Post button opens modal');
  const attachments = normal.byId.attachments;
  assert.equal(attachments.children.length, 0);
  normal.byId.fileInput.files = [{ name: 'one.png' }];
  normal.fire('fileInput', 'change');

  // 计时器执行前：attachments 内只有 progressbar，没有预览图
  assert.equal(attachments.querySelectorAll('img').length, 0);
  assert.equal(attachments.children.filter((el) => el.attributes.role === 'progressbar').length, 1);

  normal.timers.forEach((fn) => fn());
  assert.equal(attachments.children.filter((el) => el.attributes.role === 'progressbar').length, 0);
  assert.equal(attachments.querySelectorAll('img').length, 1);

  const textOnly = runMock('?scenario=text-only');
  assert.equal(textOnly.byId.textOnlyNote.hidden, false);
});

test('Twitter mock includes a background inline composer outside the modal dialog to catch unscoped selectors', () => {
  const dialogClose = html.indexOf('</section>');
  const backgroundIndex = html.indexOf('id="backgroundInlineSection"');
  assert.ok(dialogClose > 0 && backgroundIndex > dialogClose, 'background inline section is outside the dialog');
  const backgroundSlice = html.slice(backgroundIndex);
  assert.ok(backgroundSlice.includes('data-testid="tweetTextarea_0"'));
  assert.ok(backgroundSlice.includes('data-testid="tweetButtonInline"'));
  assert.ok(html.includes('slowLoadBanner'));
});
