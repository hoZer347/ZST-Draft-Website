"""Compares a season's imported regular-season stats with the stats the season's own sheet scraped.

usage: python check_stats.py <database.db> <slug>...

Reads the database read-only. Per mon: games played, kills and deaths the site holds (playoffs taken
off) against the sheet's Scrapes rows for the games that were imported. Differences are expected where
the sheet's scraper missed an indirect knockout or a faint under Illusion; a large gap means a bad import.
"""
import collections
import os
import sqlite3
import sys

import paths
import species
from season_sources import read_json

SITE_TOTALS = '''
    select e.Sprite,
           sum(s.GamesPlayed - coalesce(ps.GamesPlayed, 0)),
           sum(s.Kills - coalesce(ps.Kills, 0)),
           sum(s.Deaths - coalesce(ps.Deaths, 0))
    from PokemonStats s
    join Picks p on p.Id = s.PickId
    join Teams t on t.Id = p.TeamId
    join Pokemon e on e.Id = p.PokemonEntryId
    left join PlayoffStats ps on ps.PickId = s.PickId
    where t.LeagueId = ?
    group by e.Sprite'''


def sheet_totals(slug):
    season_dir = paths.season_dir(slug)
    sheet = read_json(os.path.join(season_dir, 'sheet.json'))
    season = read_json(os.path.join(season_dir, 'season.json'))
    imported = {match['replayUrl'].lower() for match in season['matches']
                if match['playoffRound'] is None and match['replayUrl']}
    sprites = {species.to_id(entry['name']): entry['sprite'] for entry in season['pool']}
    sprites.update({species.to_id(entry['name']): entry['spriteId'] for entry in sheet['pool']})
    totals = collections.defaultdict(lambda: [0, 0, 0])
    for row in sheet['sheetGameStats']:
        if (row.get('replayUrl') or '').lower() not in imported:
            continue
        mon = totals[sprites.get(species.to_id(row['pokemon']))]
        mon[0] += 1
        mon[1] += row['kills'] or 0
        mon[2] += row['deaths'] or 0
    return season['name'], totals


def main():
    sys.stdout.reconfigure(encoding='utf-8')
    database, slugs = sys.argv[1], sys.argv[2:]
    connection = sqlite3.connect(f'file:{database}?mode=ro', uri=True)
    for slug in slugs:
        name, sheet = sheet_totals(slug)
        league = connection.execute('select Id from Leagues where Name = ?', (name,)).fetchone()
        if league is None:
            print(f'{slug}: {name} is not in the database')
            continue
        site = {sprite: [games, kills, deaths]
                for sprite, games, kills, deaths in connection.execute(SITE_TOTALS, league) if games}
        mons = sorted(set(site) | set(sheet), key=str)
        differing = [mon for mon in mons if site.get(mon) != sheet.get(mon)]
        print(f'{slug}: {len(mons)} mons, {len(mons) - len(differing)} identical on games, kills and deaths')
        for mon in differing:
            print(f'   {mon}: sheet {sheet.get(mon)}, site {site.get(mon)}')


if __name__ == '__main__':
    main()
