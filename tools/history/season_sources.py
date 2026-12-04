"""One past season's collected sources, read once, with its pool under the names the site uses."""
import datetime
import json
import os
import re

import paths
import species
import tabs

BACKEND_BOOK = 'backend-sheet'
POKEDEX_TAB = 'Pokedex'
NAME_COLUMN = 'Pokemon'
ABILITY_COLUMNS = ('Ability I', 'Ability II', 'Hidden Ability')
MEGA_PREFIX = 'M-'
MEGA_SPRITE_MARK = '-mega'
TERA_BARRED = ('Shedinja',)
SHEET_FILE = 'sheet.json'
MESSAGE_URL = 'https://discord.com/channels/{}/{}/{}'
STAMP_FORMAT = '%Y-%m-%dT%H:%M:%SZ'
DIGITS = re.compile(r'(\d+)')


def read_json(path):
    with open(path, encoding='utf-8') as f:
        return json.load(f)


def when(text):
    """An ISO time from any source as an aware UTC datetime."""
    moment = datetime.datetime.fromisoformat(text)
    if moment.tzinfo is None:
        moment = moment.replace(tzinfo=datetime.timezone.utc)
    return moment.astimezone(datetime.timezone.utc)


def stamp(text):
    """The time the import file carries: UTC to the second."""
    return when(text).strftime(STAMP_FORMAT)


def slug_order(slug):
    return [int(part) if part.isdigit() else part for part in DIGITS.split(slug)]


def season_slugs():
    """Every season folder that has a sheet extract, oldest first."""
    root = paths.seasons_root()
    slugs = [slug for slug in os.listdir(root) if os.path.exists(os.path.join(root, slug, SHEET_FILE))]
    return sorted(slugs, key=slug_order)


def repaired_pool(sheet):
    """The sheet's pool, with a mega and its base given back their own sprite ids where the sheet swapped them."""
    pool = [dict(entry) for entry in sheet['pool']]
    by_name = {entry['name']: entry for entry in pool}
    repaired = []
    for entry in pool:
        if not entry['name'].startswith(MEGA_PREFIX):
            continue
        base = by_name.get(entry['name'][len(MEGA_PREFIX):])
        if base and MEGA_SPRITE_MARK not in entry['spriteId'] and MEGA_SPRITE_MARK in base['spriteId']:
            entry['spriteId'], base['spriteId'] = base['spriteId'], entry['spriteId']
            repaired.append(entry['name'])
    return pool, repaired


def names_by_sprite():
    """{sprite id: name} over every season, the newest season's name winning, so one mon keeps one name."""
    names = {}
    for slug in season_slugs():
        pool, _ = repaired_pool(read_json(os.path.join(paths.season_dir(slug), SHEET_FILE)))
        for entry in pool:
            names[entry['spriteId']] = entry['name']
    return names


class Gaps:
    """What is missing, inferred or disputed, by section, for the season's gap report."""

    def __init__(self):
        self.items = []

    def add(self, section, detail, source=None):
        self.items.append({'section': section, 'detail': detail, 'source': source})


class Season:
    def __init__(self, slug, gaps):
        self.slug = slug
        self.gaps = gaps
        self.dir = paths.season_dir(slug)
        self.sheet = read_json(os.path.join(self.dir, SHEET_FILE))
        discord = paths.discord_dir()
        self.draft = read_json(os.path.join(discord, f'draft-{slug}.json'))
        self.swaps = read_json(os.path.join(discord, f'swaps-{slug}.json'))
        self.timeline = read_json(os.path.join(discord, 'timeline.json'))['seasons'][slug]
        self.posts = {post['id']: post
                      for post in read_json(os.path.join(discord, 'replay-posts.json')) if post['season'] == slug}
        self.channels = {channel['name']: channel
                         for channel in read_json(os.path.join(discord, 'raw', 'channels.json'))}
        registry = read_json(os.path.join(paths.data_root(), 'players.json'))
        self.people = {account: person for person in registry['people'] for account in person['accounts']}
        self.showdown = registry['showdown']
        self.team_of = {account: person['seasons'][slug]['team']
                        for account, person in self.people.items() if slug in person['seasons']}
        self.coach_of = {person['seasons'][slug]['team']: person['discordId']
                         for person in registry['people'] if slug in person['seasons']}
        self.teams = {team['abbreviation']: team for team in self.sheet['teams']}
        self.pool = self._pool()
        self.sprites = {entry['name']: entry['sprite'] for entry in self.pool}

    def _abilities(self):
        """{sheet name: (ability, second ability, hidden ability)} from the Pokedex tab's own columns."""
        rows = tabs.Book(self.slug, BACKEND_BOOK).values(POKEDEX_TAB)
        header = next(index for index, row in enumerate(rows) if NAME_COLUMN in row and ABILITY_COLUMNS[0] in row)
        name_column = rows[header].index(NAME_COLUMN)
        columns = [rows[header].index(column) for column in ABILITY_COLUMNS]
        return {row[name_column]: tuple((row[column].strip() or None) if column < len(row) else None
                                        for column in columns)
                for row in rows[header + 1:] if len(row) > name_column and row[name_column]}

    def _pool(self):
        canonical = names_by_sprite()
        abilities = self._abilities()
        entries, repaired = repaired_pool(self.sheet)
        for name in repaired:
            self.gaps.add('Pool', f'The sheet gives {name} and its base form each other\'s sprite id; swapped back.')
        self._names = {}
        pool = []
        for entry in entries:
            name = canonical[entry['spriteId']]
            if name != entry['name']:
                self.gaps.add('Pool', f'{entry["name"]} is imported as {name}, the name later seasons use for it.')
            self._names[species.to_id(entry['name'])] = name
            self._names.setdefault(species.to_id(name), name)
            ability, second, hidden = abilities.get(entry['name'], (None, None, None))
            pool.append({
                'name': name, 'tier': entry['tier'], 'dex': entry['dex'], 'sprite': entry['spriteId'],
                'hp': entry['hp'], 'atk': entry['atk'], 'def': entry['def'],
                'spAtk': entry['spa'], 'spDef': entry['spd'], 'speed': entry['spe'],
                'type1': entry['type1'], 'type2': entry['type2'],
                'ability1': ability, 'ability2': second, 'hiddenAbility': hidden,
            })
        return pool

    def resolve(self, name):
        """The pool name a source's spelling of a mon means, or None."""
        return self._names.get(species.to_id(name))

    def tera_allowed(self, name):
        """League rule, as the site's own draft has it: a mega and Shedinja never get a Tera type."""
        return MEGA_SPRITE_MARK not in self.sprites[name] and name not in TERA_BARRED

    def username(self, person_id):
        return self.people[person_id]['username']

    def message_url(self, channel, message_id):
        found = self.channels[channel]
        return MESSAGE_URL.format(found['guild_id'], found['id'], message_id)
