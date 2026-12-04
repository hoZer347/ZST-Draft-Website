"""Check a season's swaps-<slug>.json against its playoff replays: every brought mon must be on its team's roster."""
import json
import os
import sys

import paths
import replay_facts
import species

EXIT_CLEAN = 0
EXIT_UNEXPLAINED = 1
EXIT_USAGE = 2
REGULAR_STAGE = 'regular'
HIDDEN_FORME = '-*'
DATE_LENGTH = len('2024-01-01')


def read_json(path):
    with open(path, encoding='utf-8') as f:
        return json.load(f)


def trainer_teams(sheet):
    teams = {}
    for team in sheet['teams']:
        for name in [team['trainer']] + (team.get('otherNames') or []):
            teams[name.lower()] = team['abbreviation']
    return teams


def drafted_rosters(sheet):
    teams = trainer_teams(sheet)
    return {teams[roster['trainer'].lower()]: [mon['name'] for mon in roster['pokemon']] for roster in sheet['rosters']}


def keyed(names, sprites):
    roster = {}
    for name in names:
        for key in species.roster_keys(name, sprites.get(name)):
            roster[key] = name
    return roster


def find(roster, name):
    """The roster mon a log species belongs to; team preview hides some formes as Name-*."""
    if name.endswith(HIDDEN_FORME):
        prefix = species.to_id(name[:-len(HIDDEN_FORME)])
        return next((mon for key, mon in roster.items() if key.startswith(prefix)), None)
    return species.resolve(roster, name)


def rosters_at(drafted, swaps, moment):
    rosters = {team: list(names) for team, names in drafted.items()}
    for swap in swaps:
        if swap['at'] > moment:
            continue
        team = rosters[swap['team']]
        if swap['dropped'] in team:
            team.remove(swap['dropped'])
        team.append(swap['added'])
        origin = swap.get('fromTeam')
        if origin and swap['added'] in rosters[origin]:
            rosters[origin].remove(swap['added'])
    return rosters


def normalised_time(text):
    return text.replace('+00:00', 'Z').replace('.000000', '') if text else ''


def regular_season_end(sheet):
    regular = [match for match in sheet['matches'] if match['stage'] == REGULAR_STAGE]
    last_week = max(match['week'] for match in regular)
    uploads = []
    for match in regular:
        if match['week'] != last_week:
            continue
        for replay in match['replays']:
            facts = replay_facts.load(replay_facts.replay_id_of(replay['url']))
            if facts and facts['uploadedAt']:
                uploads.append(facts['uploadedAt'])
    return max(uploads), last_week


def validate(sheet, drafted, swaps):
    problems = []
    pool = {mon['name'] for mon in sheet['pool']}
    for swap in swaps:
        label = f"{swap['team']} {swap['dropped']} to {swap['added']}"
        if swap['team'] not in drafted:
            problems.append(f'{label}: unknown team')
            continue
        if swap['dropped'] not in pool or swap['added'] not in pool:
            problems.append(f'{label}: a name is not in the pool')
        origin = swap.get('fromTeam')
        if origin and swap['added'] not in drafted.get(origin, []):
            problems.append(f'{label}: not drafted by {origin}')
        if swap.get('inSheetRoster') and (swap['added'] not in drafted[swap['team']]
                                          or swap['dropped'] in drafted[swap['team']]):
            problems.append(f'{label}: marked inSheetRoster, but the sheet roster does not show it')
    swaps = [swap for swap in swaps if not swap.get('inSheetRoster')]
    for team in drafted:
        held = list(drafted[team])
        for swap in sorted((swap for swap in swaps if swap['team'] == team), key=lambda swap: swap['at']):
            if swap['dropped'] not in held:
                problems.append(f"{team}: drops {swap['dropped']}, which it does not hold at {swap['at']}")
            else:
                held.remove(swap['dropped'])
            held.append(swap['added'])
    return problems


def playoff_replays(slug, end):
    posts = read_json(os.path.join(paths.discord_dir(), 'replay-posts.json'))
    found = []
    for post in posts:
        if post.get('season') != slug:
            continue
        facts = replay_facts.load(post['id'])
        if facts is None:
            continue
        uploaded = normalised_time(post.get('uploadedAt')) or facts['uploadedAt']
        if uploaded and uploaded > end:
            found.append((uploaded, post['id'], facts))
    return sorted(found, key=lambda item: item[0])


def main():
    sys.stdout.reconfigure(encoding='utf-8')
    if len(sys.argv) != 2:
        print('usage: python check_swaps.py <slug>')
        return EXIT_USAGE
    slug = sys.argv[1]
    sheet = read_json(os.path.join(paths.season_dir(slug), 'sheet.json'))
    swaps = sorted(read_json(os.path.join(paths.discord_dir(), f'swaps-{slug}.json'))['swaps'], key=lambda swap: swap['at'])
    sprites = {mon['name']: mon.get('spriteId') for mon in sheet['pool']}
    drafted = drafted_rosters(sheet)
    unexplained = 0
    for problem in validate(sheet, drafted, swaps):
        print('swap list:', problem)
        unexplained += 1
    already = [swap for swap in swaps if swap.get('inSheetRoster')]
    for swap in already:
        print(f"{swap['team']}: {swap['dropped']} to {swap['added']} is already in the sheet's drafted roster")
    swaps = [swap for swap in swaps if not swap.get('inSheetRoster')]
    end, last_week = regular_season_end(sheet)
    print(f'{slug}: {len(swaps) + len(already)} swaps; regular season ends with week {last_week}, last upload {end}')
    seen = set()
    for uploaded, replay_id, facts in playoff_replays(slug, end):
        held = rosters_at(drafted, swaps, uploaded)
        keyed_rosters = {team: keyed(names, sprites) for team, names in held.items()}
        sides = {side: replay_facts.side_team(facts, side, keyed_rosters)[0] for side in replay_facts.SIDES}
        if None in sides.values():
            players = ' v '.join(facts['players'].get(side, '?') for side in replay_facts.SIDES)
            print(f'{uploaded[:DATE_LENGTH]} {replay_id}: a side maps to no team ({players})')
            unexplained += 1
            continue
        dropped_now = [swap for swap in swaps if swap['at'] <= uploaded]
        line = []
        for side in replay_facts.SIDES:
            team = sides[side]
            added, dropped = [], []
            for name in facts['brought'][side]:
                mon = find(keyed_rosters[team], name)
                if mon is not None:
                    seen.add((team, mon))
                    continue
                gone = next((swap['dropped'] for swap in dropped_now
                             if swap['team'] == team and find(keyed([swap['dropped']], sprites), name)), None)
                (dropped if gone else added).append(gone or name)
            unexplained += len(added) + len(dropped)
            detail = ''.join([f' added {added}' if added else '', f' dropped {dropped}' if dropped else ''])
            line.append(f'{team}{detail}')
        print(f'{uploaded[:DATE_LENGTH]} {replay_id}: {line[0]} v {line[1]}')
    for team in sorted(drafted):
        unused = [swap['added'] for swap in swaps if swap['team'] == team and (team, swap['added']) not in seen]
        if unused:
            print(f'{team}: swap additions never brought: {", ".join(unused)}')
    print('unexplained:', unexplained)
    return EXIT_CLEAN if unexplained == 0 else EXIT_UNEXPLAINED


if __name__ == '__main__':
    sys.exit(main())
