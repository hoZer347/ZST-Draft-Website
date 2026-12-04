"""Minimal Discord REST client for the site's bot. The token comes from the server's user secrets."""
import json
import time
import urllib.error
import urllib.parse
import urllib.request

import paths

API = 'https://discord.com/api/v10'
USER_AGENT = 'DiscordBot (https://discord.com/developers/docs, 1.0)'
TOKEN_SECRET = 'Discord:BotToken'
TIMEOUT_SECONDS = 30
RATE_LIMITED = 429
RETRY_MARGIN_SECONDS = 0.1


def _token():
    with open(paths.user_secrets_path(), encoding='utf-8-sig') as f:
        return json.load(f)[TOKEN_SECRET]


def get(path, **params):
    url = API + path + ('?' + urllib.parse.urlencode(params) if params else '')
    while True:
        request = urllib.request.Request(url, headers={'Authorization': 'Bot ' + _token(), 'User-Agent': USER_AGENT})
        try:
            with urllib.request.urlopen(request, timeout=TIMEOUT_SECONDS) as response:
                remaining = response.headers.get('X-RateLimit-Remaining')
                reset_after = response.headers.get('X-RateLimit-Reset-After')
                body = json.load(response)
            if remaining == '0' and reset_after:
                time.sleep(float(reset_after))
            return body
        except urllib.error.HTTPError as error:
            if error.code != RATE_LIMITED:
                raise
            time.sleep(float(json.load(error).get('retry_after', 1)) + RETRY_MARGIN_SECONDS)
