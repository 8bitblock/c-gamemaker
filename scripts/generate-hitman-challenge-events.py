"""Generate the native challenge-earning catalog from the installed game files and IOI's challenge definitions.

Writes trainers/HelperRuntime/NativeGameRuntime/GlacierChallengeEventCatalog.h:

* LevelEventHelperCatalog: every instance of the game's level-event helper template, whose
  Send input emits Level_Setup_Events with the instance's EventName_MetricValue (for example
  Paris's StoryObjectiveEvent_PagodaMeeting sends Story_PagodaMeeting).
* ChallengeEarnCatalog: each challenge whose server definition completes on one event the
  game can raise itself: a mission story's Completed opportunity event, or one of those
  level events. HITMAN's service credits the challenge from the event, as in normal play.

The challenge definitions are server-side. Peacock (https://github.com/thepeacockproject/Peacock)
publishes them in contractdata/**/*CHALLENGES*.json; pass a checkout or a folder of those files:

    python scripts/generate-hitman-challenge-events.py <peacock contractdata folder> ["...\\HITMAN 3"]
"""
import importlib.util
import json
import re
import struct
import sys
from pathlib import Path

repo = Path(__file__).resolve().parents[1]


def module(name, file):
    spec = importlib.util.spec_from_file_location(name, repo / 'scripts' / file)
    loaded = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(loaded)
    return loaded


tiles = module('tiles', 'extract-hitman-tiles.py')
quest = module('quest', 'generate-hitman-quest-items.py')

TEMPLATE, BLUEPRINT = b'PMET', b'ULBT'
EVENT_VALUE = 0xBFA44B4E  # CRC32("EventName_MetricValue"), the helper instance's event value
GUID = re.compile(r'[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}')
VALUE = re.compile(r'[A-Za-z0-9_]{1,64}')
STORY, LEVEL_EVENT = 1, 2


def array(body, at, stride):
    begin, end = struct.unpack_from('<QQ', body, at)
    return range(begin, end, stride) if begin <= end <= len(body) else range(0)


def zstring(body, at):
    length, pointer = struct.unpack_from('<QQ', body, at)
    length &= 0x3FFFFFFF
    return body[pointer:pointer + length].decode('utf-8', 'replace') if pointer + length <= len(body) else ''


def blueprint_of(record, body):
    return record[5][struct.unpack_from('<i', body, 4)[0]]


def blueprint_entities(record, body):
    """TBLU sub-entities: (name, authored entity ID) in child-index order."""
    return [(zstring(body, at + 56), struct.unpack_from('<Q', body, at + 40)[0]) for at in array(body, 8, 168)]


def helper_instances(records, unpack):
    templates = {rid: record for rid, record in records.items() if record[0] == TEMPLATE}
    helpers = {}
    for rid, record in templates.items():
        try:
            blueprint = blueprint_of(record, unpack(record)[16:])
            data = unpack(records[blueprint])
        except (KeyError, IndexError, struct.error, ValueError):
            continue
        if b'Level_Setup_Events_template' in data and b'EventName_MetricValue' in data and b'Send' in data:
            helpers[rid] = blueprint
    if len(set(helpers.values())) != 1:
        raise SystemExit('Expected one level-event helper blueprint, found %d.' % len(set(helpers.values())))
    rows = []
    for rid, record in templates.items():
        if not any(ref in helpers for ref in record[5]):
            continue
        body = unpack(record)[16:]
        blueprint = blueprint_of(record, body)
        entities = blueprint_entities(records[blueprint], unpack(records[blueprint])[16:])
        start = struct.unpack_from('<Q', body, 16)[0]
        count = (struct.unpack_from('<Q', body, 24)[0] - start) // 112
        for index in range(count):
            at = start + index * 112
            kind = struct.unpack_from('<i', body, at + 0x20)[0]
            if not 0 <= kind < len(record[5]) or record[5][kind] not in helpers:
                continue
            value = None
            for step in (0x28, 0x40):
                for entry in array(body, at + step, 24):
                    key, _, pointer = struct.unpack_from('<I4xQQ', body, entry)
                    if key == EVENT_VALUE and pointer + 16 <= len(body):
                        value = zstring(body, pointer)
            if value and VALUE.fullmatch(value) and index < len(entities):
                rows.append((rid, blueprint, index, entities[index][1], value))
    return next(iter(set(helpers.values()))), sorted(set(rows))


def definitions(folder):
    """Challenge ID -> (kind, value) for single-event definitions; conflicting duplicates are dropped."""
    found, conflicts = {}, set()

    def walk(node):
        if isinstance(node, dict):
            if isinstance(node.get('Id'), str) and isinstance(node.get('Definition'), dict):
                yield node
            for child in node.values():
                yield from walk(child)
        elif isinstance(node, list):
            for child in node:
                yield from walk(child)

    def condition(definition):
        states = definition.get('States') or {}
        start = states.get('Start')
        if set(states) != {'Start'} or not isinstance(start, dict) or len(start) != 1:
            return None
        (event, rule), = start.items()
        if not isinstance(rule, dict) or rule.get('Transition') != 'Success' or set(rule) - {'Condition', 'Transition'}:
            return None
        constants = definition.get('Constants') or {}
        test = rule.get('Condition')
        parts = test['$and'] if isinstance(test, dict) and list(test) == ['$and'] else [test]
        fields = {}
        for part in parts:
            if not (isinstance(part, dict) and list(part) == ['$eq'] and isinstance(part['$eq'], list) and len(part['$eq']) == 2):
                return None
            field, value = part['$eq']
            if isinstance(value, str) and value.startswith('$.'):
                value = constants.get(value[2:])
            if not isinstance(field, str) or not isinstance(value, str):
                return None
            fields[field] = value
        if event == 'OpportunityEvents' and fields.keys() == {'$Value.Event', '$Value.RepositoryId'} and fields['$Value.Event'] == 'Completed':
            target = fields['$Value.RepositoryId'].lower()
            return (STORY, target) if GUID.fullmatch(target) else None
        if event == 'Level_Setup_Events' and fields.keys() == {'$Value.Event_metricvalue'}:
            return LEVEL_EVENT, fields['$Value.Event_metricvalue']
        return None

    files = sorted(Path(folder).rglob('*CHALLENGES*.json'))
    if not files:
        raise SystemExit('No *CHALLENGES*.json files under ' + str(folder))
    for path in files:
        for challenge in walk(json.loads(path.read_text(encoding='utf-8'))):
            identifier = challenge['Id'].lower()
            if not GUID.fullmatch(identifier):
                continue
            route = condition(challenge['Definition'])
            if identifier in found and found[identifier] != route:
                conflicts.add(identifier)
            found.setdefault(identifier, route)
    return {k: v for k, v in found.items() if v and k not in conflicts}, len(files), len(conflicts)


def main():
    if len(sys.argv) < 2:
        raise SystemExit(__doc__)
    routes, files, conflicts = definitions(sys.argv[1])
    runtime = tiles.game_directory(sys.argv[2] if len(sys.argv) > 2 else None) / 'Runtime'
    records = tiles.index_resources(runtime, {TEMPLATE, BLUEPRINT}, references=True)
    helper_blueprint, helpers = helper_instances(records, quest.unpacker())
    values = {row[4] for row in helpers}
    earn = sorted((k, kind, value) for k, (kind, value) in routes.items() if kind == STORY or value in values)
    lines = ['#pragma once',
             '// Generated by scripts/generate-hitman-challenge-events.py from the installed game files and',
             '// IOI challenge definitions (Peacock contractdata, %d files).' % files,
             '// LevelEventHelperCatalog: instances of the level-event helper, whose Send input emits',
             '// Level_Setup_Events with the listed EventName_MetricValue. Sorted by owning template.',
             '// ChallengeEarnCatalog: challenges completed by one such event or by a mission story\'s',
             '// Completed opportunity event (value = the story\'s repository ID). Sorted by challenge ID.',
             'constexpr uint64_t LevelEventHelperBlueprint = 0x%016XULL;' % helper_blueprint,
             'constexpr MissionHelperDefinition LevelEventHelperCatalog[] =',
             '{']
    lines += ['    {0x%016XULL, 0x%016XULL, %d, 0x%016XULL, "%s"},' % row for row in helpers]
    lines += ['};',
              'enum class ChallengeEarnKind : uint8_t { Story = %d, LevelEvent = %d };' % (STORY, LEVEL_EVENT),
              'struct ChallengeEarnDefinition { const char* challenge; ChallengeEarnKind kind; const char* value; };',
              'constexpr ChallengeEarnDefinition ChallengeEarnCatalog[] =',
              '{']
    lines += ['    {"%s", ChallengeEarnKind::%s, "%s"},' % (k, 'Story' if kind == STORY else 'LevelEvent', value) for k, kind, value in earn]
    lines += ['};', '']
    target = repo / 'trainers' / 'HelperRuntime' / 'NativeGameRuntime' / 'GlacierChallengeEventCatalog.h'
    target.write_text('\n'.join(lines), encoding='ascii', newline='\n')
    print(json.dumps({'header': str(target), 'definitionFiles': files, 'conflictsDropped': conflicts, 'helpers': len(helpers),
                      'helperBlueprint': '%016X' % helper_blueprint,
                      'storyChallenges': sum(1 for row in earn if row[1] == STORY),
                      'levelEventChallenges': sum(1 for row in earn if row[1] == LEVEL_EVENT)}))


if __name__ == '__main__':
    main()
