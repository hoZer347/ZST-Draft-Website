"""Builds one past season's import folder from the collected sources.

usage: python assemble.py [<slug>...]

With no slug it builds every season that has a sheet extract.

Reads the season's sheet.json, the Discord draft log, swaps, timeline and replay posts, players.json
and the replay cache. Writes into the season folder: season.json (what the site imports),
manifest.json (every match and replay with where it came from), gaps.md (what is missing, inferred
or disputed) and replays/ split into regular-season, playoffs, remakes and other.
"""
import json
import os
import re
import shutil
import sys

import replay_facts
import season_draft
import season_matches
from season_sources import Gaps, Season, season_slugs, stamp

SCHEMA = 1
REPLAYS = 'replays'
STAGE_FOLDERS = {'regular': 'regular-season', 'playoff': 'playoffs'}
REPLAY_EXTENSIONS = ('.json', '.log', '.html')
IMPORTED_EXTENSION = '.json'
CONFIRMED = 'confirmed'
SWAPS = 'Swaps'
DRAFT = 'Draft'
SHEET = 'Sheet'
PLAYOFFS = 'Playoffs'
SECTIONS = (season_matches.REGULAR, PLAYOFFS, season_matches.UNCOUNTED, season_matches.SHEET, DRAFT, SWAPS,
            season_matches.PEOPLE, 'Pool', SHEET)
DRAFT_ONLY = ('botNumber', 'coachId')
DISCORD_ID = re.compile(r'\b\d{17,20}\b')
MATCH_FIELDS = ('week', 'playoffRound', 'playoffSlot', 'home', 'away', 'result', 'homeScore', 'awayScore',
                'replayUrl', 'playedAt', 'homePlayer', 'awayPlayer')


def write_json(path, value):
    with open(path, 'w', encoding='utf-8', newline='\n') as f:
        json.dump(value, f, ensure_ascii=False, indent=1)
        f.write('\n')


def swaps_of(season, draft):
    """The post-draft roster changes in time order, checked against the roster each team held then."""
    holder = {pick['pokemon']: pick['team'] for pick in draft['picks']}
    swaps = []
    for swap in sorted(season.swaps['swaps'], key=lambda item: stamp(item['at'])):
        dropped, added = season.resolve(swap['dropped']), season.resolve(swap['added'])
        if dropped is None or added is None:
            raise ValueError(f'swap {swap["team"]} {swap["dropped"]} for {swap["added"]}: not in the pool')
        if holder.get(dropped) != swap['team']:
            raise ValueError(f'swap {swap["team"]} drops {dropped}, which {holder.get(dropped)} holds')
        if swap['team'] != season.team_of[swap['userId']]:
            raise ValueError(f'swap {swap["team"]} {dropped} for {added} is not that coach\'s team')
        del holder[dropped]
        taken_from = holder.get(added)
        holder[added] = swap['team']
        swaps.append({'team': swap['team'], 'dropped': dropped, 'added': added, 'tier': swap['tier'],
                      'teraType': swap['teraType'], 'at': stamp(swap['at']), 'takenFrom': taken_from,
                      'certainty': swap['certainty'], 'source': swap['source'], 'evidence': swap.get('evidence'),
                      'note': swap.get('note')})
        if swap['certainty'] != CONFIRMED:
            season.gaps.add(SWAPS, f'{swap["team"]} {dropped} for {added} ({swap["tier"]}) is {swap["certainty"]}, '
                                   f'not stated outright: {swap.get("note") or ""}'.rstrip(), swap['source'])
    return swaps


def check_rosters(season, draft, swaps):
    """Every team's drafted roster against the sheet's, allowing for swaps the sheet already shows."""
    trainers = {name.lower(): team['abbreviation']
                for team in season.sheet['teams'] for name in [team['trainer']] + team.get('otherNames', [])}
    on_sheet = {trainers[roster['trainer'].lower()]: {season.resolve(mon['name']) for mon in roster['pokemon']}
                for roster in season.sheet['rosters']}
    for team in season.teams:
        drafted = {pick['pokemon'] for pick in draft['picks'] if pick['team'] == team}
        only_drafted, only_sheet = drafted - on_sheet[team], on_sheet[team] - drafted
        for swap in swaps:
            if swap['team'] == team and swap['dropped'] in only_drafted and swap['added'] in only_sheet:
                only_drafted.discard(swap['dropped'])
                only_sheet.discard(swap['added'])
        if only_drafted or only_sheet:
            season.gaps.add(DRAFT, f'{team}: the draft log ends with {sorted(only_drafted)} where the sheet roster '
                                   f'has {sorted(only_sheet)}; the draft log is imported.')


def source_gaps(season):
    for gap in season.sheet['gaps']:
        season.gaps.add(SHEET, gap['detail'], gap.get('source'))
    for gap in season.draft['gaps']:
        ids = gap.get('messageIds') or []
        detail = DISCORD_ID.sub(lambda found: season.people.get(found.group(), {}).get('username') or found.group(),
                                gap['detail'])
        season.gaps.add(DRAFT, detail, season.message_url(season_draft.CHANNEL, ids[-1]) if ids else None)
    for gap in season.swaps['gaps']:
        season.gaps.add(SWAPS, gap['detail'], gap.get('source'))
    for note in season.timeline['playoffs'].get('notes') or []:
        season.gaps.add(PLAYOFFS, note)
    for team, coach in season.coach_of.items():
        for former in season.people[coach]['formerAccounts']:
            if season.team_of.get(former['discordId']) == team:
                season.gaps.add(season_matches.PEOPLE, f'{team}: {former["username"]} is imported as '
                                                       f'{season.username(coach)}, the account the same person uses '
                                                       f'now. {former["why"]}', former['sources'][0])


def copy_replays(season, rows, extras):
    """Lays the season's replays out by what they were, and returns where each landed."""
    root = os.path.join(season.dir, REPLAYS)
    if os.path.isdir(root):
        shutil.rmtree(root)
    placed = {}
    wanted = [(row['replayId'], STAGE_FOLDERS[row['stage']]) for row in rows if row['replayId']]
    wanted += [(extra['replayId'], extra['folder']) for extra in extras if extra['folder']]
    for replay_id, folder in wanted:
        os.makedirs(os.path.join(root, folder), exist_ok=True)
        for extension in REPLAY_EXTENSIONS:
            source = replay_facts.cache_path(replay_id, extension)
            if os.path.exists(source):
                shutil.copyfile(source, os.path.join(root, folder, replay_id + extension))
        placed[replay_id] = f'{REPLAYS}/{folder}/{replay_id}{IMPORTED_EXTENSION}'
    return placed


def source_text(source):
    if isinstance(source, dict):
        if source.get('kind') == 'sheet':
            return f' (sheet {source["book"]}, tab {source["tab"]}, cell {source["cell"]})'
        source = source.get('url')
    return f' ({source})' if source else ''


def write_gaps(season, path, counts):
    lines = [f'# {season.sheet["name"]}: gaps', '']
    lines += [f'- {label}: {value}' for label, value in counts]
    for section in SECTIONS:
        items = [item for item in season.gaps.items if item['section'] == section]
        if not items:
            continue
        lines += ['', f'## {section}', '']
        lines += [f'- {item["detail"]}{source_text(item["source"])}' for item in items]
    unknown = {item['section'] for item in season.gaps.items} - set(SECTIONS)
    if unknown:
        raise ValueError(f'gap sections not in the report: {sorted(unknown)}')
    with open(path, 'w', encoding='utf-8', newline='\n') as f:
        f.write('\n'.join(lines) + '\n')


def assemble(slug):
    gaps = Gaps()
    season = Season(slug, gaps)
    draft = season_draft.build(season)
    swaps = swaps_of(season, draft)
    check_rosters(season, draft, swaps)
    games = season_matches.Games(season, season_matches.rosters(season, draft, swaps))
    games.regular()
    seeds = games.playoffs()
    extras = games.extras()
    games.standings_check()
    source_gaps(season)
    placed = copy_replays(season, games.rows, extras)

    playoffs = season.timeline['playoffs']
    pods = {season.team_of[seed['discordId']]: seed.get('pod') for seed in playoffs['seeds']}
    teams = [{
        'key': key, 'name': team['team'], 'coachId': season.coach_of[key],
        'coachName': season.username(season.coach_of[key]), 'playoffSeed': seeds.get(key),
        'skipsRemaining': draft['skipsRemaining'][key],
    } for key, team in season.teams.items()]

    def match_of(row):
        match = {field: row[field] for field in MATCH_FIELDS}
        match['replay'] = placed.get(row['replayId'])
        match['homeExport'] = None
        match['awayExport'] = None
        return match

    write_json(os.path.join(season.dir, 'season.json'), {
        'schema': SCHEMA, 'slug': slug, 'name': season.sheet['name'], 'startedAt': draft['startedAt'],
        'weeks': season.sheet['weeks'], 'tierRules': draft['tierRules'], 'pool': season.pool,
        'teams': teams,
        'draft': {
            'slots': draft['slots'],
            'picks': [{key: value for key, value in pick.items() if key not in DRAFT_ONLY} for pick in draft['picks']],
            'skips': [{key: value for key, value in skip.items() if key not in DRAFT_ONLY} for skip in draft['skips']],
        },
        'swaps': [{key: swap[key] for key in ('team', 'dropped', 'added', 'tier', 'teraType', 'at')} for swap in swaps],
        'matches': [match_of(row) for row in games.rows if row['result'] is not None],
    })

    write_json(os.path.join(season.dir, 'manifest.json'), {
        'schema': SCHEMA, 'slug': slug, 'name': season.sheet['name'],
        'teams': [dict(team, trainer=season.teams[team['key']]['trainer'], pod=pods.get(team['key']),
                       showdownNames=sorted(season.people[team['coachId']]['showdownNames']))
                  for team in teams],
        'champion': playoffs.get('champion'), 'runnerUp': playoffs.get('runnerUp'),
        'matches': [dict(row, file=placed.get(row['replayId'])) for row in games.rows],
        'walkovers': games.walkovers,
        'extras': [dict(extra, file=placed.get(extra['replayId'])) for extra in extras],
        'draft': {'bot': season.draft['bot'], 'startedAt': draft['startedAt'], 'endedAt': stamp(season.draft['endedAt']),
                  'picks': [{'number': pick['number'], 'botNumber': pick['botNumber'], 'team': pick['team'],
                             'coachId': pick['coachId'], 'pokemon': pick['pokemon']} for pick in draft['picks']]},
        'swaps': swaps, 'declinedSwaps': season.swaps['declined'],
    })

    regular = [row for row in games.rows if row['stage'] == season_matches.REGULAR_STAGE]
    playoff = [row for row in games.rows if row['stage'] != season_matches.REGULAR_STAGE]
    counts = [
        ('Regular season matches', f'{len(regular)}, {sum(1 for row in regular if row["replayId"])} with a replay'),
        ('Playoff games', f'{sum(1 for row in playoff if row["replayId"])} with a replay, '
                          f'{len(games.walkovers)} series won by forfeit with no game'),
        ('Replays kept but not imported', sum(1 for extra in extras if extra['folder'])),
        ('Dead replay links', sum(1 for extra in extras if not extra['folder'])),
        ('Draft', f'{len(draft["picks"])} picks, {len(draft["skips"])} skips, {len(swaps)} later swaps'),
    ]
    write_gaps(season, os.path.join(season.dir, 'gaps.md'), counts)
    print(f'{slug}: {len(teams)} teams, {len(draft["picks"])} picks, {len(draft["skips"])} skips, {len(swaps)} swaps, '
          f'{len(regular)} regular + {len(playoff)} playoff games, {len(extras)} other replays, '
          f'{len(gaps.items)} gap entries')


def main():
    sys.stdout.reconfigure(encoding='utf-8')
    for slug in sys.argv[1:] or season_slugs():
        assemble(slug)


if __name__ == '__main__':
    main()
