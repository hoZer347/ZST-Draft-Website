"""Where the league's history comes from: its server, its channels, each season's sheets and windows.

Read from <data root>/sources.json, kept by hand and out of the repo because it holds the league's own ids:

{
  "guildId": "...",
  "channels": ["replays", "drafting"],
  "seasons": [{
    "slug": "zst-1", "name": "ZST 1",
    "sheetId": "...", "backendSheetId": "...",
    "postsFrom": "2024-01-01",
    "draft": {"bot": "Random Draft Bot", "from": "2024-07-01", "until": "2025-02-14"},
    "recordedBySite": false
  }]
}

A season is oldest first. A post belongs to the last season whose postsFrom it reaches; the draft window
bounds the season's messages in the draft channel; recordedBySite marks a season played on the league's
own server, whose games the site already holds.
"""
import datetime
import json

import paths


def read():
    with open(paths.sources_path(), encoding='utf-8') as f:
        return json.load(f)


def seasons():
    return read()['seasons']


def day(text):
    return datetime.datetime.fromisoformat(text).replace(tzinfo=datetime.timezone.utc)
