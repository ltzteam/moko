import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

const manifest = JSON.parse(await readFile(new URL('../manifest.json', import.meta.url), 'utf8'));
const host = JSON.parse(await readFile(new URL('../../native-host/com.moko.native_host.json', import.meta.url), 'utf8'));

function extensionId(publicKey) {
  const alphabet = 'abcdefghijklmnop';
  const digest = createHash('sha256').update(Buffer.from(publicKey, 'base64')).digest();
  return [...digest.subarray(0, 16)]
    .flatMap((byte) => [alphabet[byte >> 4], alphabet[byte & 15]])
    .join('');
}

test('manifest key produces the pre-registered stable extension ID', () => {
  const id = extensionId(manifest.key);
  assert.equal(id, 'jijmbokeffcbnccpkmgffonfhjajgaaj');
  assert.deepEqual(host.allowed_origins, [`chrome-extension://${id}/`]);
});
