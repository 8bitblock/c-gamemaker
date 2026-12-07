"""Check source instruction anchors against installed PE files without executing them."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import struct


def pe_offset(data, rva, length):
    if data[:2] != b'MZ' or len(data) < 64:
        raise ValueError('Not a Windows executable')
    pe = struct.unpack_from('<I', data, 0x3C)[0]
    if data[pe:pe + 4] != b'PE\0\0':
        raise ValueError('Invalid PE signature')
    sections = struct.unpack_from('<H', data, pe + 6)[0]
    optional_size = struct.unpack_from('<H', data, pe + 20)[0]
    table = pe + 24 + optional_size
    for index in range(sections):
        _, _, address, raw_size, file_offset = struct.unpack_from('<8sIIII', data, table + index * 40)
        delta = rva - address
        if 0 <= delta and delta + length <= raw_size:
            offset = file_offset + delta
            if offset + length > len(data):
                raise ValueError('Truncated PE section')
            return offset
    raise ValueError(f'Anchor RVA {rva:X} is not fully backed by file bytes')


def check_source(source, data, csharp=False):
    text = source.read_text(encoding='utf-8-sig')
    constants = {name: int(value, 16) for name, value in
                 re.findall(r'const uint (\w+)\s*=\s*0x([0-9A-Fa-f]+)', text)}
    pattern = (r'new ApexNativeCodeAnchor\(\s*(\w+)\s*,\s*"([0-9A-Fa-f]+)"'
               if csharp else r'\bAnchor\(\s*(0x[0-9A-Fa-f]+)\s*,\s*"([0-9A-Fa-f]+)"')
    anchors = [(int(token, 16) if token.startswith('0x') else constants[token], hex_bytes)
               for token, hex_bytes in re.findall(pattern, text)]
    return check_anchors(source, data, anchors)


def check_anchors(source, data, anchors):
    if not anchors:
        raise ValueError(f'No anchors found in {source}')
    checked = []
    for rva, hex_bytes in anchors:
        expected = bytes.fromhex(hex_bytes)
        if not 0 < len(expected) <= 4096:
            raise ValueError('Invalid source anchor size')
        offset = pe_offset(data, rva, len(expected))
        if data[offset:offset + len(expected)] != expected:
            raise ValueError(f'{source.name}: instruction mismatch at RVA {rva:X}')
        checked.append({'rva': f'0x{rva:X}', 'fileOffset': f'0x{offset:X}', 'byteCount': len(expected)})
    return {'source': str(source), 'sourceSha256': hashlib.sha256(source.read_bytes()).hexdigest(),
            'anchorCount': len(checked), 'anchors': checked}


def check_enfusion(source, rust_directory, data, digest):
    # Select by the full file digest before reading a build's RVAs in either runtime.
    builds = re.findall(r'inline\s+constexpr\s+Build\s+\w+\s*\{\s*"([\da-fA-F]{64})",(.*?)^\};',
                        source.read_text(encoding='utf-8-sig'), re.DOTALL | re.MULTILINE)
    selected = [body for sha, body in builds if sha.lower() == digest]
    if len(selected) != 1:
        raise ValueError(f'Arma Reforger: expected exactly one C++ runtime layout for SHA-256 {digest}')
    cpp_anchors = [(int(rva, 16), value.upper()) for rva, value in
                   re.findall(r'\{\s*(0x[\da-fA-F]+)\s*,\s*"([\da-fA-F]+)"\s*\}', selected[0])]

    layout_source = rust_directory / 'qualified.rs'
    layouts = re.findall(r'\bEnfusionLayout\s*\{\s*hash:\s*"([\da-fA-F]{64})"\s*,\s*anchors:\s*"(\w+)"',
                         layout_source.read_text(encoding='utf-8-sig'))
    keys = [key for sha, key in layouts if sha.lower() == digest]
    if len(keys) != 1:
        raise ValueError(f'Arma Reforger: expected exactly one Rust runtime layout for SHA-256 {digest}')
    anchor_source = rust_directory / 'qualification.json'
    rust_anchors = [(entry['rva'], entry['bytes'].upper()) for entry in
                    json.loads(anchor_source.read_text(encoding='utf-8-sig'))[keys[0]]]
    if sorted(rust_anchors) != sorted(cpp_anchors):
        raise ValueError(f'Arma Reforger: the C++ and Rust runtime anchors differ for SHA-256 {digest}')
    return [check_anchors(source, data, cpp_anchors), check_anchors(anchor_source, data, rust_anchors)]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--hitman', type=Path)
    parser.add_argument('--hunter', type=Path)
    parser.add_argument('--reforger', type=Path, help='Check the matching C++ and Rust runtime anchors')
    parser.add_argument('--output', type=Path)
    args = parser.parse_args()
    if not any((args.hitman, args.hunter, args.reforger)):
        parser.error('Supply at least one game executable with --hitman, --hunter or --reforger')
    root = Path(__file__).resolve().parent.parent
    native = root / 'trainers/HelperRuntime/NativeGameRuntime'
    report = {'scope': 'Read-only exact executable hash and source instruction-anchor checks. No game execution, attachment or mutation.',
              'limitations': 'Byte matches corroborate implementation mappings; they do not establish calling conventions, ownership or live behavior by themselves.',
              'games': []}
    targets = [('HITMAN', args.hitman, 'Glacier.cpp'), ('theHunter', args.hunter, 'Apex.cpp'),
               ('Arma Reforger', args.reforger, 'EnfusionBuilds.h')]
    for name, path, file in targets:
        if path is None:
            continue
        if not path.is_absolute():
            raise ValueError('Supply absolute executable paths')
        source = native / file
        data = path.read_bytes()
        digest = hashlib.sha256(data).hexdigest()
        if name == 'Arma Reforger':
            sources = check_enfusion(source, root / 'rust/crates/studio-native-game-target/src', data, digest)
        else:
            qualified = re.findall(r'\b(?:Updated)?QualifiedHash\[\]\s*=\s*"([0-9A-Fa-f]{64})"', source.read_text(encoding='utf-8-sig'))
            if not qualified:
                raise ValueError(f'Missing qualified executable hash in {source}')
            if digest not in {value.lower() for value in qualified}:
                raise ValueError(f'{name}: executable differs from the source-qualified build')
            sources = [check_source(source, data)]
        if name == 'HITMAN':
            seen = {source}
            pending = [source]
            while pending:
                parent = pending.pop()
                for header in re.findall(r'^#include "(Glacier\w+\.h)"', parent.read_text(encoding='utf-8-sig'), re.MULTILINE):
                    feature = native / header
                    if feature in seen:
                        continue
                    seen.add(feature)
                    pending.append(feature)
                    if re.search(r'\bAnchor\(\s*0x', feature.read_text(encoding='utf-8-sig')):
                        sources.append(check_source(feature, data))
        if name == 'theHunter':
            sources.append(check_source(root / 'src/TrainerStudio.Core/ApexNativeClient.cs', data, csharp=True))
        report['games'].append({'game': name, 'executable': str(path), 'sha256': digest, 'sources': sources})
    report['success'] = True
    encoded = json.dumps(report, indent=2) + '\n'
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(encoded, encoding='utf-8')
    print(json.dumps({'success': True, 'games': [{ 'game': game['game'], 'anchors': sum(s['anchorCount'] for s in game['sources']) }
                                             for game in report['games']], 'report': str(args.output) if args.output else None}))


if __name__ == '__main__':
    main()
