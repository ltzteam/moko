import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

const sourceUrl = new URL('../', import.meta.url);
const sources = await Promise.all(
  ['content.js', 'background.js'].map(async (name) => ({
    name,
    source: await readFile(new URL(name, sourceUrl), 'utf8'),
  })),
);

test('extension contains no DOM mutation or CDP control', () => {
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
  for (const { name, source } of sources) {
    for (const pattern of forbidden) {
      assert.doesNotMatch(source, pattern, `${name} violates ${pattern}`);
    }
  }
});

test('manifest does not request debugger or scripting privileges', async () => {
  const manifest = JSON.parse(await readFile(new URL('manifest.json', sourceUrl), 'utf8'));
  assert.equal(manifest.manifest_version, 3);
  assert.ok(!manifest.permissions.includes('debugger'));
  assert.ok(!manifest.permissions.includes('scripting'));
  assert.deepEqual(manifest.permissions.sort(), ['nativeMessaging', 'tabs']);
});
