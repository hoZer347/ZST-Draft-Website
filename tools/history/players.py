"""Builds players.json: one entry per person across every past season.

usage: python players.py [<slug>...]

With no slug it covers every season that has a sheet extract.

A person is a Discord account; accounts.json in the data root links an account someone
left to the one they use now, so both are one person. Each season's coaches are tied to accounts through
the draft: the roster a Discord account drafted (the draft bot's log) is matched to
the sheet team with the same mons. Showdown names come from the season's replays:
each side of a replay is the team that drafted its mons, so its player name is that
coach's. A Showdown name belongs to whoever played the most games under it; a game it
played on someone else's roster (a stand-in) is listed for review, as is a coach with
no account.
"""
import collections
import json
import os
import sys

import paths
import replay_facts
import species
from season_sources import read_json, season_slugs

MINIMUM_ROSTER_OVERLAP = 6
ACCOUNT_LINKS = 'accounts.json'
SHOWDOWN_REPLAY_KIND = 'showdown'


def sheet_rosters(sheet):
    """{team abbreviation: {base id: pool name}} for the drafted rosters."""
    pool = {entry['name']: entry for entry in sheet['pool']}
    by_trainer = trainer_teams(sheet)
    rosters = {}
    for roster in sheet['rosters']:
        team = by_trainer[roster['trainer'].lower()]
        keys = rosters.setdefault(team, {})
        for mon in roster['pokemon']:
            entry = pool.get(mon['name'])
            for key in species.roster_keys(mon['name'], entry and entry.get('spriteId')):
                keys[key] = mon['name']
    return rosters


def trainer_teams(sheet):
    """{lowercased trainer name or alias: team abbreviation}."""
    teams = {}
    for team in sheet['teams']:
        for name in [team['trainer']] + team.get('otherNames', []):
            teams.setdefault(name.lower(), team['abbreviation'])
    return teams


def account_teams(sheet, draft):
    """{Discord id: (team abbreviation, mons in common)} by matching drafted rosters."""
    rosters = sheet_rosters(sheet)
    matched = {}
    for user_id, picks in draft['rosters'].items():
        counts = collections.Counter()
        for pick in picks:
            for team, keys in rosters.items():
                if species.resolve(keys, pick['pokemon']) is not None:
                    counts[team] += 1
        if counts:
            team, overlap = counts.most_common(1)[0]
            matched[user_id] = (team, overlap)
    return matched


def season_replay_ids(slug, sheet, posts):
    ids = {post['id'] for post in posts if post['season'] == slug and post.get('idKind') == SHOWDOWN_REPLAY_KIND}
    for match in sheet['matches']:
        for replay in match['replays']:
            ids.add(replay_facts.replay_id_of(replay['url']))
    return sorted(ids)


def main():
    slugs = sys.argv[1:] or season_slugs()
    sys.stdout.reconfigure(encoding='utf-8')
    members = {m['user']['id']: m for m in read_json(os.path.join(paths.discord_dir(), 'raw', 'members.json'))}
    posts = read_json(os.path.join(paths.discord_dir(), 'replay-posts.json'))
    links_path = os.path.join(paths.data_root(), ACCOUNT_LINKS)
    links = {link['from']: link for link in read_json(links_path)} if os.path.exists(links_path) else {}
    people = {}
    review = []
    uses = collections.defaultdict(lambda: collections.defaultdict(list))

    def current_account(account):
        return links[account]['to'] if account in links else account

    def person(account, known):
        user_id = current_account(account)
        entry = people.get(user_id)
        if entry is None:
            member = members.get(user_id)
            entry = people[user_id] = {
                'discordId': user_id,
                'username': member['user']['username'] if member else known.get('username'),
                'globalName': member['user'].get('global_name') if member else known.get('globalName'),
                'member': member is not None,
                'accounts': [user_id],
                'formerAccounts': [],
                'seasons': {},
                'showdownNames': {},
            }
        if account not in entry['accounts']:
            entry['accounts'].append(account)
            entry['formerAccounts'].append({'discordId': account, 'username': known.get('username'),
                                            'why': links[account]['why'], 'sources': links[account]['sources']})
        return entry

    for slug in slugs:
        sheet = read_json(os.path.join(paths.season_dir(slug), 'sheet.json'))
        draft = read_json(os.path.join(paths.discord_dir(), f'draft-{slug}.json'))
        teams = {team['abbreviation']: team for team in sheet['teams']}
        matched = account_teams(sheet, draft)
        claimed = collections.defaultdict(list)
        for user_id, (team, overlap) in matched.items():
            claimed[team].append((overlap, user_id))
        coach_of = {}
        for team, claims in claimed.items():
            claims.sort(reverse=True)
            overlap, user_id = claims[0]
            if overlap < MINIMUM_ROSTER_OVERLAP or len(claims) > 1:
                review.append({'season': slug, 'kind': 'weak-draft-match', 'team': team, 'claims': claims})
            coach_of[team] = current_account(user_id)
            person(user_id, draft['people'].get(user_id, {}))['seasons'][slug] = {
                'team': team, 'trainer': teams[team]['trainer'], 'teamName': teams[team]['team'],
                'by': 'draft-roster', 'rosterOverlap': overlap,
            }
        for team in teams:
            if team not in coach_of:
                review.append({'season': slug, 'kind': 'coach-without-account', 'team': team,
                               'trainer': teams[team]['trainer']})

        rosters = sheet_rosters(sheet)
        for replay_id in season_replay_ids(slug, sheet, posts):
            facts = replay_facts.load(replay_id)
            if facts is None:
                continue
            for side in replay_facts.SIDES:
                team, _ = replay_facts.side_team(facts, side, rosters)
                name = facts['players'].get(side)
                if team is None or name is None or team not in coach_of:
                    continue
                uses[species.to_id(name)][coach_of[team]].append((slug, replay_id, name))

    showdown = {}
    for name_id, by_user in sorted(uses.items()):
        ranked = sorted(by_user.items(), key=lambda item: (-len(item[1]), item[0]))
        owner, games = ranked[0]
        if len(ranked) > 1 and len(ranked[1][1]) == len(games):
            review.append({'kind': 'showdown-name-shared', 'name': name_id, 'discordIds': [user for user, _ in ranked]})
            continue
        showdown[name_id] = owner
        for slug, _, name in games:
            seen = people[owner]['showdownNames'].setdefault(name, {'games': 0, 'seasons': []})
            seen['games'] += 1
            if slug not in seen['seasons']:
                seen['seasons'].append(slug)
        for user_id, stand_ins in ranked[1:]:
            for slug, replay_id, name in stand_ins:
                review.append({'kind': 'played-on-another-roster', 'season': slug, 'replay': replay_id,
                               'showdownName': name, 'player': owner, 'rosterOf': user_id})

    for post in posts:
        for name, user_id in (post.get('discordByPlayer') or {}).items():
            owner = showdown.get(species.to_id(name))
            if owner is not None and current_account(user_id) != owner:
                review.append({'kind': 'result-line-disagrees', 'replay': post['id'], 'showdownName': name,
                               'resultLineId': user_id, 'owner': owner})

    out = {'people': sorted(people.values(), key=lambda p: (p['username'] or '').lower()),
           'showdown': showdown, 'review': review}
    with open(os.path.join(paths.data_root(), 'players.json'), 'w', encoding='utf-8') as f:
        json.dump(out, f, ensure_ascii=False, indent=1)
    for entry in out['people']:
        seasons = ', '.join(f"{slug}:{info['team']}({info['trainer']})" for slug, info in sorted(entry['seasons'].items()))
        names = ', '.join(f"{name} x{seen['games']}" for name, seen in entry['showdownNames'].items())
        print(f"{entry['discordId']:<20} {str(entry['username']):<16} member={entry['member']!s:<5} {seasons} | {names}")
    print('review:', len(review))
    for item in review:
        print('  ', item)


if __name__ == '__main__':
    main()
