import assert from 'node:assert/strict';
import { readFile, access } from 'node:fs/promises';
import test from 'node:test';

const sourceUrl = new URL('../', import.meta.url);

async function sourceOf(name) {
  return readFile(new URL(name, sourceUrl), 'utf8');
}

test('content.js stays strictly read-only with no DOM writes or CDP', async () => {
  const source = await sourceOf('content.js');
  const forbidden = [
    /\.click\s*\(/,
    /\.focus\s*\(/,
    /\.value\s*=/,
    /dispatchEvent/,
    /execCommand/,
    /chrome\.debugger/,
    /chrome\.scripting/,
    /Input\.dispatch/,
  ];
  for (const pattern of forbidden) {
    assert.doesNotMatch(source, pattern, `content.js violates ${pattern}`);
  }
});

test('background router and CDP module contain no platform business brands or generic cdp passthrough', async () => {
  const background = await sourceOf('background.js');
  const cdp = await sourceOf('cdp-tools.js') + await sourceOf('cdp-network.js');

  for (const brand of [/xiaohongshu/i, /twitter/i, /(^|[^a-z])x\.com/i]) {
    assert.doesNotMatch(background, brand, 'background router must not contain platform brand branches');
    assert.doesNotMatch(cdp, brand, 'CDP module must not contain platform brand branches');
  }
  assert.doesNotMatch(background, /Input\.dispatch|chrome\.debugger\s*\./, 'background router delegates CDP to module');
  assert.doesNotMatch(background, /cdp_passthrough|cdp_method/i);
  assert.doesNotMatch(cdp, /cdp_passthrough|params\.cdp_method|params\.method\b/, 'no generic method/params passthrough');
  assert.doesNotMatch(cdp, /\.click\s*\(/, 'CDP click must never use JS el.click()');
});

test('manifest grants debugger but never scripting or broad host permissions, and module loading is consistent', async () => {
  const manifest = JSON.parse(await sourceOf('manifest.json'));
  assert.equal(manifest.manifest_version, 3);
  assert.ok(!manifest.permissions.includes('scripting'));
  assert.deepEqual(manifest.permissions.slice().sort(), ['debugger', 'nativeMessaging', 'tabs']);
  const hostPerms = manifest.host_permissions || [];
  assert.ok(!hostPerms.includes('<all_urls>'), 'must not add <all_urls> host_permissions');
  assert.deepEqual(manifest.content_scripts[0].matches, [
    'http://localhost/*',
    'http://127.0.0.1/*',
    'https://creator.xiaohongshu.com/*',
    'https://www.xiaohongshu.com/*',
    'https://x.com/*',
    'https://twitter.com/*',
  ]);
  const worker = manifest.background.service_worker;
  assert.equal(worker, 'background.js');
  const bg = await sourceOf('background.js');
  if (manifest.background.type === 'module') {
    assert.match(bg, /import\s+.*from\s+['"]\.\//);
    assert.doesNotMatch(bg, /importScripts\s*\(/);
  } else {
    assert.match(bg, /importScripts\s*\(\s*['"]cdp-tools\.js['"],\s*['"]cdp-network\.js['"]\s*\)/);
  }
  await access(new URL('cdp-tools.js', sourceUrl));
  await access(new URL('cdp-network.js', sourceUrl));
  await access(new URL(worker, sourceUrl));
});
