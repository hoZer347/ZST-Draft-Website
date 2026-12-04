"""Dumps the league's Discord channels and member list to raw JSON.

usage: python discord_dump.py [<guild id> <channel name>...]

With no arguments the server and its channels come from <data root>/sources.json.

Writes <data root>/discord/raw/<channel>.json (every message, oldest first),
channels.json and members.json. Re-running replaces them.
"""
import json
import os
import sys

import discord_api
import paths
import sources

PAGE_SIZE = 100
MEMBER_PAGE_SIZE = 1000
TEXT_CHANNEL_TYPES = (0, 5)


def write_json(path, value):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w', encoding='utf-8') as f:
        json.dump(value, f, ensure_ascii=False, indent=1)


def channel_messages(channel_id):
    messages = []
    before = None
    while True:
        params = {'limit': PAGE_SIZE}
        if before:
            params['before'] = before
        page = discord_api.get(f'/channels/{channel_id}/messages', **params)
        if not page:
            break
        messages.extend(page)
        before = page[-1]['id']
    messages.sort(key=lambda m: int(m['id']))
    return messages


def guild_members(guild_id):
    members = []
    after = '0'
    while True:
        page = discord_api.get(f'/guilds/{guild_id}/members', limit=MEMBER_PAGE_SIZE, after=after)
        if not page:
            break
        members.extend(page)
        after = page[-1]['user']['id']
        if len(page) < MEMBER_PAGE_SIZE:
            break
    return members


def main():
    if len(sys.argv) > 1:
        guild_id, wanted = sys.argv[1], set(sys.argv[2:])
    else:
        known = sources.read()
        guild_id, wanted = known['guildId'], set(known['channels'])
    raw = os.path.join(paths.discord_dir(), 'raw')
    channels = discord_api.get(f'/guilds/{guild_id}/channels')
    write_json(os.path.join(raw, 'channels.json'), channels)
    write_json(os.path.join(raw, 'members.json'), guild_members(guild_id))
    for channel in channels:
        if channel['type'] not in TEXT_CHANNEL_TYPES or channel['name'] not in wanted:
            continue
        messages = channel_messages(channel['id'])
        write_json(os.path.join(raw, channel['name'] + '.json'), {'channel': channel, 'messages': messages})
        print(channel['name'], len(messages), 'messages', flush=True)
    missing = wanted - {c['name'] for c in channels}
    if missing:
        sys.exit('no such channel: ' + ', '.join(sorted(missing)))


if __name__ == '__main__':
    main()
