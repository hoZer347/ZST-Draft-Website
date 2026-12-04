"""Downloads every pokepaste linked from the Discord dumps and the season sheets.

usage: python pastes_download.py

Each paste is saved as <data root>/pastes/cache/<id>.json, the host's own JSON (title, author, notes, paste).
_index.json maps each id to its download status. A paste already saved is kept, so a re-run only fetches
what is missing.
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

PASTE_HOST = 'https://pokepast.es/'
PASTE_URL = re.compile(r'https?://(?:www\.)?pokepast\.es/([0-9a-f]+)', re.IGNORECASE)
JSON_SUFFIX = '/json'
USER_AGENT = 'Mozilla/5.0 (paste archiver)'
TIMEOUT_SECONDS = 30
PAUSE_SECONDS = 0.35
WORKERS = 3
NOT_FOUND = 404
ATTEMPTS = 3
RETRY_SECONDS = 5


def cache_dir():
    return os.path.join(paths.data_root(), 'pastes', 'cache')


def paste_ids(text):
    return [match.group(1).lower() for match in PASTE_URL.finditer(text or '')]


def sheet_ids():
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
                    for row in csv.reader(f):
                        for cell in row:
                            yield from paste_ids(cell)


def discord_ids():
    for path in paths.discord_dumps():
        with open(path, encoding='utf-8') as f:
            dump = json.load(f)
        if not isinstance(dump, dict) or 'messages' not in dump:
            continue
        for message in dump['messages']:
            yield from paste_ids(message.get('content'))
            for embed in message.get('embeds', []):
                yield from paste_ids(embed.get('url'))


def fetch(url):
    last = None
    for _ in range(ATTEMPTS):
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


def load(paste_id):
    """The saved paste, or None when it was never fetched or the host no longer has it."""
    path = os.path.join(cache_dir(), paste_id + '.json')
    if not os.path.exists(path) or os.path.getsize(path) == 0:
        return None
    with open(path, encoding='utf-8') as f:
        return json.load(f)


def main():
    folder = cache_dir()
    os.makedirs(folder, exist_ok=True)
    wanted = sorted(set(sheet_ids()) | set(discord_ids()))

    def download(paste_id):
        target = os.path.join(folder, paste_id + '.json')
        if os.path.exists(target) and os.path.getsize(target) > 0:
            return paste_id, 'ok'
        code, body = fetch(PASTE_HOST + paste_id + JSON_SUFFIX)
        time.sleep(PAUSE_SECONDS)
        if code == NOT_FOUND or not body:
            return paste_id, 'missing'
        json.loads(body)
        with open(target, 'wb') as f:
            f.write(body)
        return paste_id, 'ok'

    index = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=WORKERS) as pool:
        for number, (paste_id, status) in enumerate(pool.map(download, wanted), start=1):
            index[paste_id] = status
            print(number, len(wanted), paste_id, status, flush=True)
    with open(os.path.join(folder, '_index.json'), 'w', encoding='utf-8') as f:
        json.dump(index, f, indent=1, sort_keys=True)
    missing = [p for p, status in index.items() if status != 'ok']
    print('pastes', len(index), 'missing', len(missing), missing)


if __name__ == '__main__':
    main()
