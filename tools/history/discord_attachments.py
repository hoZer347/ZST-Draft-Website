"""Saves the files attached to Discord messages (bracket images and the like) under discord/raw/attachments.

usage: python discord_attachments.py <channelId> <messageId>...
"""
import os
import sys
import urllib.request

import discord_api
import paths

FOLDER = os.path.join('raw', 'attachments')
USER_AGENT = 'history-tools'


def main():
    channel, message_ids = sys.argv[1], sys.argv[2:]
    folder = os.path.join(paths.discord_dir(), FOLDER)
    os.makedirs(folder, exist_ok=True)
    for message_id in message_ids:
        message = discord_api.get(f'/channels/{channel}/messages/{message_id}')
        for attachment in message['attachments']:
            path = os.path.join(folder, f'{message_id}-{attachment["filename"]}')
            request = urllib.request.Request(attachment['url'], headers={'User-Agent': USER_AGENT})
            with urllib.request.urlopen(request, timeout=discord_api.TIMEOUT_SECONDS) as response:
                content = response.read()
            with open(path, 'wb') as f:
                f.write(content)
            print(path)


if __name__ == '__main__':
    main()
