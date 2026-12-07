"""Generate the native mission-item catalog from the installed HITMAN game files.

Writes trainers/HelperRuntime/NativeGameRuntime/GlacierQuestItemCatalog.h:

* QuestItemCatalog: every repository item the game files as a quest item, key or keycard,
  with its English title.
* QuestItemFactories: for every entity template (TEMP) that names one of those items, directly
  or through the templates it depends on, the set of items it names. At runtime the trainer
  looks up the current scene and its bricks here, so it lists only the items that mission's
  own logic uses (for example Paris's Auction Password Dongle and Helmut's phone).

    python scripts/generate-hitman-quest-items.py ["...\\steamapps\\common\\HITMAN 3"]

Decompressing every template (about 1 GB) needs a native LZ4 decoder: the `lz4` Python
package, or an lz4.dll named by LZ4_DLL. Without one the pure-Python decoder is used, which
takes a long time.
"""
import ctypes
import importlib.util
import json
import os
import re
import sys
import uuid
from pathlib import Path

import numpy as np

repo = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location('tiles', repo / 'scripts' / 'extract-hitman-tiles.py')
tiles = importlib.util.module_from_spec(spec)
spec.loader.exec_module(tiles)

REPOSITORY = 0x00204D1AFD76AB13  # the item repository used by the inventory catalog
GUID = re.compile(r'[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}')
TEMPLATE = b'PMET'


def native_lz4():
    try:
        import lz4.block
        return lambda source, size: lz4.block.decompress(source, uncompressed_size=size)
    except ImportError:
        pass
    for candidate in filter(None, [os.environ.get('LZ4_DLL'), r'C:\Program Files\Wireshark\lz4.dll']):
        if os.path.isfile(candidate):
            decode = ctypes.CDLL(candidate).LZ4_decompress_safe
            decode.argtypes = [ctypes.c_char_p, ctypes.c_void_p, ctypes.c_int, ctypes.c_int]

            def run(source, size):
                output = ctypes.create_string_buffer(size)
                if decode(source, output, len(source), size) != size:
                    raise ValueError('LZ4 output size mismatch.')
                return output.raw
            return run
    print('No native LZ4 decoder found; using the slow pure-Python decoder.', file=sys.stderr)
    return tiles.lz4_block


def unpacker():
    lz4 = native_lz4()
    key = np.uint64(tiles.XOR_KEY)

    def unpack(record):
        package, offset, flags, size = record[1:5]
        stored = flags & 0x3FFFFFFF
        with package.open('rb') as handle:
            handle.seek(offset)
            data = handle.read(stored or size)
        if flags & 0x80000000:
            padded = data + b'\0' * (-len(data) % 8)
            data = (np.frombuffer(padded, dtype='<u8') ^ key).tobytes()[:len(data)]
        return lz4(data, size) if stored else data
    return unpack


def mission_item(entry):
    icon = str(entry.get('InventoryCategoryIcon', '')).lower()
    return icon in ('questitem', 'key') or str(entry.get('ItemType', '')).startswith('eOther_Keycard')


def title(entry):
    for field in ('Title', 'CommonName'):
        text = str(entry.get(field, '')).strip().strip('"').strip()
        if text:
            return text
    return ''


def literal(text):
    # UTF-8 octal escapes keep the source independent of the Windows code page.
    return ''.join(chr(c) if 32 <= c < 127 and c not in (34, 92, 63) else '\\%03o' % c for c in text.encode())


def named_items(data, guids, first_words):
    """Quest items whose 16-byte repository ID occurs in a template's data."""
    found = set()
    for align in range(4):
        usable = (len(data) - align) // 4
        if usable < 4:
            continue
        words = np.frombuffer(data, dtype='<u4', count=usable, offset=align)
        for at in np.nonzero(np.isin(words, first_words))[0]:
            start = align + 4 * int(at)
            index = guids.get(data[start:start + 16])
            if index is not None:
                found.add(index)
    return found


def closures(templates, direct):
    """Items each template names itself or through the templates it depends on."""
    children = {rid: [c for c in record[5] if c in templates] for rid, record in templates.items()}
    result, state = {}, {}
    for root in templates:
        if root in result:
            continue
        stack = [(root, iter(children[root]))]
        state[root] = 'open'
        while stack:
            node, pending = stack[-1]
            child = next(pending, None)
            if child is None:
                stack.pop()
                items = set(direct.get(node, ()))
                for c in children[node]:
                    items |= result.get(c, set())  # a dependency cycle contributes what is known
                result[node] = items
                state[node] = 'done'
            elif child not in state:
                state[child] = 'open'
                stack.append((child, iter(children[child])))
    return {rid: items for rid, items in result.items() if items}


def main():
    runtime = tiles.game_directory(sys.argv[1] if len(sys.argv) > 1 else None) / 'Runtime'
    records = tiles.index_resources(runtime, {b'OPER', TEMPLATE}, references=True)
    if REPOSITORY not in records:
        raise SystemExit('The installed game has no item repository at the expected resource ID.')
    unpack = unpacker()
    entries = json.loads(unpack(records[REPOSITORY]).decode('utf-8'))
    items = {}
    for entry in entries:
        if not isinstance(entry, dict) or not mission_item(entry):
            continue
        rid = str(entry.get('ID_', '')).lower()
        name = title(entry)
        if GUID.fullmatch(rid) and name and len(name) <= 120:
            items[rid] = name
    catalog = sorted(items.items())
    if len(catalog) >= 0xFFFF:
        raise SystemExit('Too many mission items for the 16-bit catalog index.')
    guids = {uuid.UUID(rid).bytes_le: index for index, (rid, _) in enumerate(catalog)}
    first_words = np.array(sorted({int.from_bytes(g[:4], 'little') for g in guids}), dtype='<u4')

    templates = {rid: record for rid, record in records.items() if record[0] == TEMPLATE}
    direct = {}
    for rid, record in templates.items():
        found = named_items(unpack(record), guids, first_words)
        if found:
            direct[rid] = found
    factories = closures(templates, direct)

    sets, members, rows = {}, [], []
    for rid in sorted(factories):
        key = tuple(sorted(factories[rid]))
        if key not in sets:
            sets[key] = (len(members), len(key))
            members.extend(key)
        rows.append((rid, *sets[key]))
    if len(members) >= 0xFFFF:
        raise SystemExit('Too many mission-item set members for the 16-bit catalog index.')

    lines = ['#pragma once',
             '// Generated by scripts/generate-hitman-quest-items.py from the installed game files.',
             '// QuestItemCatalog: quest items, keys and keycards from the item repository (resource',
             '// 00204D1AFD76AB13) with their English titles, sorted by repository ID.',
             '// QuestItemFactories: every entity template that names one of them, directly or through',
             '// its dependencies, with that item set as a range of QuestItemMembers. Sorted by template.',
             'struct QuestItemDefinition { const char* id; const char* name; };',
             'struct QuestItemFactory { uint64_t factory; uint16_t first, count; };',
             'constexpr QuestItemDefinition QuestItemCatalog[] =',
             '{']
    lines += ['    {"%s", "%s"},' % (rid, literal(name)) for rid, name in catalog]
    lines += ['};', 'constexpr uint16_t QuestItemMembers[] =', '{']
    for start in range(0, len(members), 24):
        lines.append('    ' + ', '.join(str(m) for m in members[start:start + 24]) + ',')
    lines += ['};', 'constexpr QuestItemFactory QuestItemFactories[] =', '{']
    lines += ['    {0x%016XULL, %d, %d},' % row for row in rows]
    lines += ['};', '']
    target = repo / 'trainers' / 'HelperRuntime' / 'NativeGameRuntime' / 'GlacierQuestItemCatalog.h'
    target.write_text('\n'.join(lines), encoding='ascii', newline='\n')
    print(json.dumps({'header': str(target), 'items': len(catalog), 'templatesNamingItems': len(direct),
                      'factories': len(rows), 'distinctSets': len(sets), 'members': len(members)}))


if __name__ == '__main__':
    main()
