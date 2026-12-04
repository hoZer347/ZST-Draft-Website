"""Downloads every Showdown replay named in the sheet dumps and Discord dumps.

usage: python replays_download.py

Each replay is saved as <data root>/replays/cache/<id>.json, .log and .html.
_index.json maps each id to its download status and every place it was seen.
Files already present are kept, so a re-run only fetches what is missing.
"""
import concurrent.futures
import csv
import json
import os
import re
import time
import urllib.error
import urllib.request

import paths

REPLAY_HOST = 'https://replay.pokemonshowdown.com/'
REPLAY_URL = re.compile(
    r'https?://(?:replay\.pokemonshowdown\.com/|play\.pokemonshowdown\.com/battle-)'
    r'((?:smogtours-)?[a-z0-9]+-[0-9]+(?:-[a-z0-9]+pw)?)',
    re.IGNORECASE)
EXTENSIONS = ('.json', '.log', '')
SAVED_AS = {'.json': '.json', '.log': '.log', '': '.html'}
USER_AGENT = 'Mozilla/5.0 (replay archiver)'
TIMEOUT_SECONDS = 30
PAUSE_SECONDS = 0.35
WORKERS = 3
NOT_FOUND = 404
ATTEMPTS = 3
RETRY_SECONDS = 5


def cache_dir():
    return os.path.join(paths.data_root(), 'replays', 'cache')


def sheet_sightings():
    for season in sorted(os.listdir(paths.seasons_root())):
        raw = os.path.join(paths.seasons_root(), season, 'raw')
        if not os.path.isdir(raw):
            continue
        for book in sorted(os.listdir(raw)):
            tabs = os.path.join(raw, book, 'tabs')
            if not os.path.isdir(tabs):
                continue
            for name in sorted(os.listdir(tabs)):
                if not name.endswith(('.links.csv', '.values.csv')):
                    continue
                with open(os.path.join(tabs, name), encoding='utf-8', newline='') as f:
                    for row_number, row in enumerate(csv.reader(f), start=1):
                        for cell in row:
                            for match in REPLAY_URL.finditer(cell):
                                where = row[0] if name.endswith('.links.csv') else f'row {row_number}'
                                yield match.group(1).lower(), {
                                    'kind': 'sheet', 'season': season, 'book': book,
                                    'tab': name.split('.')[0], 'cell': where}


def discord_sightings():
    for path in paths.discord_dumps():
        with open(path, encoding='utf-8') as f:
            dump = json.load(f)
        if not isinstance(dump, dict) or 'messages' not in dump:
            continue
        channel = dump['channel']
        for message in dump['messages']:
            text = message.get('content') or ''
            for embed in message.get('embeds', []):
                text += ' ' + (embed.get('url') or '') + ' ' + (embed.get('description') or '')
            for match in REPLAY_URL.finditer(text):
                yield match.group(1).lower(), {
                    'kind': 'discord', 'channel': channel['name'], 'messageId': message['id'],
                    'messageUrl': f"https://discord.com/channels/{channel['guild_id']}/{channel['id']}/{message['id']}",
                    'postedAt': message['timestamp'], 'author': message['author']['username'],
                    'authorId': message['author']['id']}


def fetch(url):
    for attempt in range(ATTEMPTS):
        try:
            request = urllib.request.Request(url, headers={'User-Agent': USER_AGENT})
            with urllib.request.urlopen(request, timeout=TIMEOUT_SECONDS) as response:
                return response.status, response.read()
        except urllib.error.HTTPError as error:
            if error.code == NOT_FOUND:
                return NOT_FOUND, b''
            last = error
        except (urllib.error.URLError, TimeoutError) as error:
            last = error
        time.sleep(RETRY_SECONDS)
    raise last


def main():
    folder = cache_dir()
    os.makedirs(folder, exist_ok=True)
    seen = {}
    for replay_id, sighting in list(sheet_sightings()) + list(discord_sightings()):
        seen.setdefault(replay_id, []).append(sighting)
    def download(replay_id):
        status = {}
        for extension in EXTENSIONS:
            target = os.path.join(folder, replay_id + SAVED_AS[extension])
            if os.path.exists(target) and os.path.getsize(target) > 0:
                status[SAVED_AS[extension]] = 'ok'
                continue
            code, body = fetch(REPLAY_HOST + replay_id + extension)
            time.sleep(PAUSE_SECONDS)
            if code == NOT_FOUND or not body:
                status[SAVED_AS[extension]] = 'missing'
                continue
            with open(target, 'wb') as f:
                f.write(body)
            status[SAVED_AS[extension]] = 'ok'
        return replay_id, status

    index = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=WORKERS) as pool:
        for number, (replay_id, status) in enumerate(pool.map(download, sorted(seen)), start=1):
            index[replay_id] = {'files': status, 'seen': seen[replay_id]}
            print(number, len(seen), replay_id, status, flush=True)
    with open(os.path.join(folder, '_index.json'), 'w', encoding='utf-8') as f:
        json.dump(index, f, ensure_ascii=False, indent=1)
    missing = [r for r, entry in index.items() if entry['files'].get('.json') != 'ok']
    print('replays', len(index), 'missing', len(missing), missing)


if __name__ == '__main__':
    main()
