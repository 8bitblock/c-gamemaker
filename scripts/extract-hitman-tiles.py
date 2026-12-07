"""Build the local mission-story, challenge and item tile caches from an installed HITMAN World of Assassination.

The trainer window shows each story's notebook image, each challenge's menu image and each
mission item's inventory image from these caches in %LOCALAPPDATA%\\TrainerStudio\\image-packs
(hitman-story-tiles.pack, hitman-challenge-tiles.pack and hitman-item-tiles.pack). They are never bundled into a trainer, so the game's artwork
stays on the machine that has the game installed.

    python scripts/extract-hitman-tiles.py ["...\\steamapps\\common\\HITMAN 3"]

Requires Pillow (DDS decoding). Reads only the game's resource packages.
"""
import io
import json
import os
import re
import struct
import sys
import winreg
from pathlib import Path

from PIL import Image

XOR_KEY = int.from_bytes(bytes.fromhex('dc45a69cd3724cab'), 'little')
TILE = (320, 240)
STORY_PREFIX, CHALLENGE_PREFIX = b'images/opportunities/', b'images/challenges/'
ITEM_PREFIX = b'images/unlockables/item_perspective_'
ITEM_IMAGE = re.compile(r'images/unlockables/item_perspective_([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})_0\.jpg')
KEY = re.compile(r'[A-Za-z0-9][A-Za-z0-9._-]{0,127}')


def game_directory(argument):
    if argument:
        return Path(argument)
    roots = []
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, r'Software\Valve\Steam') as key:
            roots.append(Path(winreg.QueryValueEx(key, 'SteamPath')[0]))
    except OSError:
        pass
    for root in list(roots):
        vdf = root / 'steamapps' / 'libraryfolders.vdf'
        if vdf.exists():
            roots += [Path(p.replace('\\\\', '\\')) for p in re.findall(r'"path"\s+"([^"]+)"', vdf.read_text(errors='replace'))]
    for root in roots:
        candidate = root / 'steamapps' / 'common' / 'HITMAN 3'
        if (candidate / 'Runtime').is_dir():
            return candidate
    raise SystemExit('HITMAN 3 was not found. Pass its install folder as the first argument.')


def package_order(path):
    match = re.fullmatch(r'chunk(\d+)(?:patch(\d+))?', path.stem)
    return (int(match[1]), int(match[2] or 0)) if match else (1 << 30, 0)


def index_resources(runtime, kinds, references=False):
    """Latest record per resource ID across base and patch packages.

    With references=True each record also carries the resource IDs it depends on."""
    records = {}
    for package in sorted(runtime.glob('*.rpkg'), key=package_order):
        with package.open('rb') as handle:
            if handle.read(4) != b'2KPR':
                continue
            handle.read(9)
            count, header_size, data_size = struct.unpack('<3I', handle.read(12))
            if 'patch' in package.name:
                deleted = struct.unpack('<I', handle.read(4))[0]
                for (rid,) in struct.iter_unpack('<Q', handle.read(8 * deleted)):
                    records.pop(rid, None)
            header = handle.read(header_size)
            data = handle.read(data_size)
        position = 0
        for i in range(count):
            kind, references_size, _, size, _, _ = struct.unpack_from('<4s5I', data, position)
            if kind in kinds:
                rid, offset, flags = struct.unpack_from('<QQI', header, i * 20)
                record = (kind, package, offset, flags, size)
                if references:
                    dependencies = ()
                    if references_size:
                        listed = struct.unpack_from('<I', data, position + 24)[0] & 0x3FFFFFFF
                        dependencies = struct.unpack_from('<%dQ' % listed, data, position + 28 + listed)
                    record += (dependencies,)
                records[rid] = record
            position += 24 + references_size
    return records


def lz4_block(source, size):
    output = bytearray()
    i, end = 0, len(source)
    while i < end:
        token = source[i]; i += 1
        literal = token >> 4
        if literal == 15:
            while True:
                extra = source[i]; i += 1; literal += extra
                if extra != 255:
                    break
        output += source[i:i + literal]; i += literal
        if i >= end:
            break
        distance = source[i] | (source[i + 1] << 8); i += 2
        match = token & 15
        if match == 15:
            while True:
                extra = source[i]; i += 1; match += extra
                if extra != 255:
                    break
        match += 4
        start = len(output) - distance
        if distance <= 0 or start < 0:
            raise ValueError('Invalid LZ4 back reference.')
        if distance >= match:
            output += output[start:start + match]
        else:
            for k in range(match):
                output.append(output[start + k])
    if len(output) != size:
        raise ValueError('LZ4 output size mismatch.')
    return bytes(output)


def unpack(record):
    package, offset, flags, size = record[1:5]
    stored = flags & 0x3FFFFFFF
    with package.open('rb') as handle:
        handle.seek(offset)
        data = handle.read(stored or size)
    if flags & 0x80000000:
        padded = data + b'\0' * (-len(data) % 8)
        words = struct.unpack('<%dQ' % (len(padded) // 8), padded)
        data = struct.pack('<%dQ' % len(words), *(w ^ XOR_KEY for w in words))[:len(data)]
    return lz4_block(data, size) if stored else data


def image_paths(records, prefix):
    """Map each UI image path with this prefix to its GFXI resource ID from the UI path table."""
    found = {}
    for rid, record in records.items():
        if record[0] != b'SERO':
            continue
        data = unpack(record)
        if not data.startswith(b'BIN1') or prefix not in data:
            continue
        body = data[16:]
        begin, end, _ = struct.unpack_from('<QQQ', body, 0)
        if begin > end or end > len(body) or (end - begin) % 24:
            continue
        for at in range(begin, end, 24):
            length, pointer, raw = struct.unpack_from('<I4xQQ', body, at)
            length &= 0x3FFFFFFF
            name = body[pointer:pointer + length]
            if name.startswith(prefix):
                found[name.decode('utf-8', 'replace')] = ((raw & 0xFFFFFFFF) << 32) | (raw >> 32)
    return found


def tile(dds):
    image = Image.open(io.BytesIO(dds)).convert('RGB')
    scale = max(TILE[0] / image.width, TILE[1] / image.height)
    image = image.resize((max(TILE[0], round(image.width * scale)), max(TILE[1], round(image.height * scale))), Image.LANCZOS)
    left, top = (image.width - TILE[0]) // 2, (image.height - TILE[1]) // 2
    output = io.BytesIO()
    image.crop((left, top, left + TILE[0], top + TILE[1])).save(output, 'JPEG', quality=85, optimize=True)
    return output.getvalue()


def write_pack(path, images):
    entries, chunks, offset = {}, [], 0
    for key, data in images:
        entries[key] = [offset, len(data)]
        chunks.append(data); offset += len(data)
    index = json.dumps({'mime': 'image/jpeg', 'entries': entries}, separators=(',', ':')).encode()
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_suffix('.pack.tmp')
    temporary.write_bytes(b'TSIMGPK1' + struct.pack('<I', len(index)) + index + b''.join(chunks))
    os.replace(temporary, path)


def build_pack(records, prefix, name, key_for):
    paths = image_paths(records, prefix)
    images, skipped, seen = [], [], set()
    for path, rid in sorted(paths.items()):
        key = key_for(path, rid)
        if not key or not KEY.fullmatch(key) or key in seen:
            continue
        record = records.get(rid)
        try:
            if not record or record[0] != b'IXFG':
                raise ValueError('missing image resource')
            images.append((key, tile(unpack(record))))
            seen.add(key)
        except Exception as error:  # One unreadable image leaves that tile plain.
            skipped.append((path, str(error)))
    target = Path(os.environ['LOCALAPPDATA']) / 'TrainerStudio' / 'image-packs' / (name + '.pack')
    if images:
        write_pack(target, images)
    return {'pack': str(target), 'tiles': len(images), 'skipped': skipped[:20], 'skippedCount': len(skipped),
            'bytes': target.stat().st_size if images else 0}


def main():
    runtime = game_directory(sys.argv[1] if len(sys.argv) > 1 else None) / 'Runtime'
    records = index_resources(runtime, {b'SERO', b'IXFG'})
    # Stories are matched by the notebook image resource ID the game reports at runtime.
    stories = build_pack(records, STORY_PREFIX, 'hitman-story-tiles', lambda path, rid: '%016x' % rid)
    # Challenges are matched by their menu image path: images/a/b.jpg -> a.b.jpg.
    challenges = build_pack(records, CHALLENGE_PREFIX, 'hitman-challenge-tiles', lambda path, rid: path[len('images/'):].replace('/', '.'))
    # Items are matched by their repository ID: images/unlockables/item_perspective_<id>_0.jpg -> <id>.
    item_key = lambda path, rid: (lambda match: match[1] if match else None)(ITEM_IMAGE.fullmatch(path))
    items = build_pack(records, ITEM_PREFIX, 'hitman-item-tiles', item_key)
    if not stories['tiles']:
        raise SystemExit('The installed game has no mission story images in its UI path table.')
    print(json.dumps({'stories': stories, 'challenges': challenges, 'items': items}, indent=1))


if __name__ == '__main__':
    main()
