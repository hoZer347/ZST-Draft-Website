"""Team pastes: the Showdown export parser and every posting of a paste the league's records hold.

A posting is one time a paste was handed in: a pokepaste link in a #pastes message, a #pastes screenshot
transcribed to <data root>/pastes/screenshots/<message id>.txt, or a link the season sheets or a
#match-results table name that no #pastes message holds. The same link or the same team
posted again is a new posting; the same message read twice is not.
"""
import datetime
import json
import os
import re

import pastes_download
import paths
import sources
import species

PASTES_CHANNEL = 'pastes'
RESULTS_CHANNEL = 'match-results'
MESSAGE_URL = 'https://discord.com/channels/{guild}/{channel}/{message}'
PASTE_URL = 'https://pokepast.es/{id}'
SCREENSHOT_SUFFIX = '.txt'
ANY_URL = re.compile(r'<?https?://\S+?>?(?=\s|$)')
HEADER = re.compile(
    r'^(?:(?P<nick>.*?) \((?P<inner>[^()]+)\)|(?P<plain>[^@()]+?))'
    r'(?: \((?P<gender>[MF])\))?(?: @ (?P<item>.+))?$')
TABLE_ROW = re.compile(
    r'\[(?P<lteam>[^\]]*)\]\((?P<lurl>[^)]*)\)[^|\n]*\|[^|\n]*(?:\|\|[^|\n]*\|\|[^|\n]*)?\|'
    r'\s*\[(?P<rteam>[^\]]*)\]\((?P<rurl>[^)]*)\)[^\n]*\n\[Replay Link\]\(<?(?P<replay>[^)>]+)>?\)')
REPLAY_ID = re.compile(r'([a-z0-9]+-[0-9]+(?:-[a-z0-9]+pw)?)\s*$', re.IGNORECASE)
FIELDS = {
    'Ability': 'ability', 'Tera Type': 'teraType', 'Level': 'level', 'EVs': 'evs', 'IVs': 'ivs',
    'Shiny': 'shiny', 'Happiness': 'happiness', 'Hidden Power': 'hiddenPower', 'Dynamax Level': 'dynamaxLevel',
    'Gigantamax': 'gigantamax',
}
NATURE_SUFFIX = ' Nature'
MOVE_PREFIX = ('- ', '~ ')
TEAM_SIZE = 6


def parse_set(block):
    """One set of a Showdown export, or None when its first line is not a Pokemon header."""
    lines = [line.strip() for line in block.splitlines() if line.strip()]
    if not lines:
        return None
    header = HEADER.match(lines[0])
    if header is None:
        return None
    name = (header.group('inner') or header.group('plain') or '').strip()
    nickname = (header.group('nick') or '').strip() or None
    if header.group('inner') and len(header.group('inner')) == 1 and header.group('nick'):
        name, nickname = header.group('nick').strip(), None
    if not name or not species.to_id(name):
        return None
    entry = {'species': name, 'nickname': nickname, 'gender': header.group('gender'),
             'item': (header.group('item') or '').strip() or None, 'ability': None, 'teraType': None,
             'nature': None, 'evs': None, 'ivs': None, 'level': None, 'moves': [], 'text': '\n'.join(lines)}
    for line in lines[1:]:
        if line.startswith(MOVE_PREFIX):
            entry['moves'].append(line[2:].strip())
        elif line.endswith(NATURE_SUFFIX):
            entry['nature'] = line[:-len(NATURE_SUFFIX)].strip()
        elif ':' in line:
            key, value = line.split(':', 1)
            if key.strip() in FIELDS:
                entry[FIELDS[key.strip()]] = value.strip()
    if entry['level'] is not None:
        entry['level'] = int(entry['level']) if entry['level'].isdigit() else None
    return entry


def parse(text):
    """Every set in a Showdown export, in order."""
    blocks = re.split(r'\n\s*\n', (text or '').replace('\r\n', '\n').replace('\r', '\n'))
    return [entry for entry in (parse_set(block) for block in blocks) if entry is not None]


def export_of(sets):
    """The export text again, one set per block, normalised line endings."""
    return '\n\n'.join(entry['text'] for entry in sets)


def parse_time(text):
    return datetime.datetime.fromisoformat(text.replace('Z', '+00:00'))


def season_of(moment, seasons):
    """The last season whose postsFrom the moment reaches."""
    found = None
    for season in seasons:
        if moment >= sources.day(season['postsFrom']):
            found = season['slug']
    return found


def read_dump(name):
    path = os.path.join(paths.discord_dir(), 'raw', name + '.json')
    if not os.path.exists(path):
        return None
    with open(path, encoding='utf-8') as f:
        return json.load(f)


def label_of(content):
    return ' '.join(ANY_URL.sub(' ', content or '').split())


def channel_postings(dump, seasons):
    channel = dump['channel']
    for message in dump['messages']:
        ids = pastes_download.paste_ids(message.get('content'))
        moment = parse_time(message['timestamp'])
        for position, paste_id in enumerate(ids):
            yield {
                'key': f"discord:{message['id']}:{position}",
                'source': 'discord', 'pasteId': paste_id, 'url': PASTE_URL.format(id=paste_id),
                'authorId': message['author']['id'], 'author': message['author']['username'],
                'postedAt': moment.isoformat(), 'season': season_of(moment, seasons),
                'messageId': message['id'],
                'messageUrl': MESSAGE_URL.format(guild=channel['guild_id'], channel=channel['id'],
                                                 message=message['id']),
                'label': label_of(message.get('content')), 'linksInMessage': len(ids),
                'edited': message.get('edited_timestamp') is not None,
            }


def screenshots_dir():
    return os.path.join(paths.data_root(), 'pastes', 'screenshots')


def screenshot_postings(dump, seasons):
    """A #pastes message whose attached screenshot of a team has been transcribed."""
    channel = dump['channel']
    for message in dump['messages']:
        if not message.get('attachments'):
            continue
        transcript = os.path.join(screenshots_dir(), message['id'] + SCREENSHOT_SUFFIX)
        if not os.path.exists(transcript):
            continue
        moment = parse_time(message['timestamp'])
        yield {
            'key': f"discord:{message['id']}:screenshot",
            'source': 'discord', 'pasteId': None, 'url': None, 'screenshot': transcript,
            'authorId': message['author']['id'], 'author': message['author']['username'],
            'postedAt': moment.isoformat(), 'season': season_of(moment, seasons),
            'messageId': message['id'],
            'messageUrl': MESSAGE_URL.format(guild=channel['guild_id'], channel=channel['id'],
                                             message=message['id']),
            'label': label_of(message.get('content')), 'linksInMessage': 0,
            'edited': message.get('edited_timestamp') is not None,
        }


def result_rows(dump, seasons):
    """Each #match-results table row: the two teams' paste ids and the replay they played."""
    if dump is None:
        return
    for message in dump['messages']:
        moment = parse_time(message['timestamp'])
        for row in TABLE_ROW.finditer(message.get('content') or ''):
            left = pastes_download.paste_ids(row.group('lurl'))
            right = pastes_download.paste_ids(row.group('rurl'))
            replay = REPLAY_ID.search(row.group('replay').strip())
            yield {
                'messageId': message['id'], 'postedAt': moment.isoformat(),
                'season': season_of(moment, seasons),
                'replayId': replay.group(1).lower() if replay else None,
                'sides': [{'team': row.group('lteam').strip(), 'pasteId': left[0] if left else None},
                          {'team': row.group('rteam').strip(), 'pasteId': right[0] if right else None}],
            }


def sheet_pastes(slug):
    path = os.path.join(paths.season_dir(slug), 'sheet.json')
    if not os.path.exists(path):
        return []
    with open(path, encoding='utf-8') as f:
        sheet = json.load(f)
    return sheet.get('pastes', [])


def collect():
    """Every posting (oldest first), each #match-results row, and each sheet paste cell, with the paste fetched."""
    seasons = sources.seasons()
    dump = read_dump(PASTES_CHANNEL)
    postings = sorted(list(channel_postings(dump, seasons)) + list(screenshot_postings(dump, seasons)),
                      key=lambda posting: posting['postedAt']) if dump else []
    rows = list(result_rows(read_dump(RESULTS_CHANNEL), seasons))
    sheet = [dict(entry, season=season['slug']) for season in seasons for entry in sheet_pastes(season['slug'])]
    for posting in postings:
        attach_paste(posting)
    return postings, rows, sheet


def attach_paste(posting):
    if posting.get('screenshot'):
        with open(posting['screenshot'], encoding='utf-8') as f:
            saved = {'paste': f.read()}
    else:
        saved = pastes_download.load(posting['pasteId'])
    posting['title'] = (saved or {}).get('title') or None
    posting['notes'] = (saved or {}).get('notes') or None
    posting['sets'] = parse(saved['paste']) if saved else []
    posting['fetched'] = saved is not None
    return posting
