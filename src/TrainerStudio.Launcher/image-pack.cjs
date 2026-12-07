'use strict';
// Image packs are local caches built from the player's own game files: "TSIMGPK1", a u32
// index length, a JSON index { mime, entries: { key: [offset, length] } }, then image data.
// Callers validate pack names and keys; this reader also bounds every size and offset.
const fs = require('node:fs');
const path = require('node:path');

const MAGIC = 'TSIMGPK1';
const TYPES = new Set(['image/jpeg', 'image/png', 'image/webp']);
const indexes = new Map();

async function readPackImage(root, pack, key) {
  const file = path.join(root, pack + '.pack');
  let handle;
  try {
    const info = await fs.promises.stat(file);
    if (!info.isFile() || info.size > 512 * 1024 * 1024) return null;
    handle = await fs.promises.open(file, 'r');
    let index = indexes.get(file);
    if (!index || index.size !== info.size || index.mtimeMs !== info.mtimeMs) {
      const head = Buffer.alloc(12);
      if ((await handle.read(head, 0, 12, 0)).bytesRead !== 12 || head.toString('latin1', 0, 8) !== MAGIC) return null;
      const length = head.readUInt32LE(8);
      if (length > 8 * 1024 * 1024 || 12 + length > info.size) return null;
      const json = Buffer.alloc(length);
      if ((await handle.read(json, 0, length, 12)).bytesRead !== length) return null;
      const parsed = JSON.parse(json.toString('utf8'));
      if (!TYPES.has(parsed?.mime) || !parsed.entries || typeof parsed.entries !== 'object') return null;
      index = { size: info.size, mtimeMs: info.mtimeMs, base: 12 + length, mime: parsed.mime, entries: parsed.entries };
      if (indexes.size > 16) indexes.clear();
      indexes.set(file, index);
    }
    const span = Object.hasOwn(index.entries, key) ? index.entries[key] : null;
    if (!Array.isArray(span) || span.length !== 2 || !span.every(Number.isSafeInteger)) return null;
    const [offset, length] = span;
    if (offset < 0 || length <= 0 || length > 4 * 1024 * 1024 || index.base + offset + length > index.size) return null;
    const data = Buffer.alloc(length);
    if ((await handle.read(data, 0, length, index.base + offset)).bytesRead !== length) return null;
    return `data:${index.mime};base64,${data.toString('base64')}`;
  } catch { return null; }
  finally { await handle?.close().catch(() => {}); }
}

function writePack(file, mime, images) {
  const entries = {}, chunks = [];
  let offset = 0;
  for (const [key, data] of images) { entries[key] = [offset, data.length]; chunks.push(data); offset += data.length; }
  const index = Buffer.from(JSON.stringify({ mime, entries }), 'utf8'), head = Buffer.alloc(12);
  head.write(MAGIC, 0, 'latin1'); head.writeUInt32LE(index.length, 8);
  fs.writeFileSync(file, Buffer.concat([head, index, ...chunks]));
}

module.exports = { readPackImage, writePack };
