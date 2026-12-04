"""Pairs every team paste posting with the game it was used in, one per side, for every season.

usage: python pastes_match.py <database.db>

Reads the postings (pastes.py), the games, teams and rosters from a snapshot of the site's database,
the original replay ids from each imported season.json, and players.json. Writes
<data root>/pastes/pastes.json (what POST /api/admin/pastes/import stores) and
<data root>/pastes/report.md (every gap, every discarded posting, every posting no game took).

A side's paste is a posting by its player or coach whose six Pokemon are the six the replay shows.
Among several such postings the nearest in time wins, and a posting serves one game. A game with no
replay takes a posting only when exactly one of that coach's postings sits beside it in time.
"""
import collections
import contextlib
import datetime
import json
import os
import sqlite3
import sys

import pastes
import pastes_download
import paths
import replay_facts
import sources
import species

SCHEMA = 1
TICKS_PER_MICROSECOND = 10
TICKS_EPOCH = datetime.datetime(1, 1, 1, tzinfo=datetime.timezone.utc)
SECONDS_PER_HOUR = 3600
SECONDS_PER_MINUTE = 60
SIDES = ('home', 'away')
OTHER_SIDE = {'p1': 'p2', 'p2': 'p1'}
RESULTS_EVIDENCE_COST = -2.0
SHEET_EVIDENCE_COST = -1.0
UNTIMED_COST = 10_000.0
FAR_HOURS = 24
BESIDE_HOURS = 48
NO_REPLAY_BEFORE_HOURS = 12
NO_REPLAY_AFTER_HOURS = 72
REPLACED_WITHIN = datetime.timedelta(minutes=60)
NEAR_SHARED = 5
TEAM_SIZE = 6


def snapshot(path):
    """An in-memory copy of the database, so the live file is only ever read."""
    source = sqlite3.connect(f'file:{path}?mode=ro', uri=True)
    copy = sqlite3.connect(':memory:')
    source.backup(copy)
    source.close()
    return copy


def ticks_to_time(ticks):
    return None if ticks is None else TICKS_EPOCH + datetime.timedelta(microseconds=ticks // TICKS_PER_MICROSECOND)


def hours_between(later, earlier):
    return (later - earlier).total_seconds() / SECONDS_PER_HOUR


def read_json(path):
    with open(path, encoding='utf-8') as f:
        return json.load(f)


def accounts():
    """Every Discord account to the person it belongs to (players.json)."""
    owner = {}
    for person in read_json(os.path.join(paths.data_root(), 'players.json'))['people']:
        for account in person['accounts']:
            owner[account] = person['discordId']
        for former in person.get('formerAccounts', []):
            owner[former['discordId']] = person['discordId']
    return owner


def trainer_people(slug):
    """A season's sheet trainer spelling (as an id) to the person who coached under it."""
    found = {}
    for person in read_json(os.path.join(paths.data_root(), 'players.json'))['people']:
        season = person.get('seasons', {}).get(slug)
        if season:
            found[species.to_id(season['trainer'])] = person['discordId']
    return found


def fingerprint(names):
    return frozenset(family for family in map(species.family_id, names) if family)


def season_replays(slug):
    """The original replay id and team keys of each match of an imported season, in import order."""
    path = os.path.join(paths.season_dir(slug), 'season.json')
    if not os.path.exists(path):
        return None
    season = read_json(path)
    return [{'replayId': replay_facts.replay_id_of(m['replayUrl']) if m.get('replayUrl') else None,
             'home': m['home'], 'away': m['away']} for m in season['matches']]


def team_keys(slug):
    path = os.path.join(paths.season_dir(slug), 'season.json')
    if not os.path.exists(path):
        return {}
    return {team['coachId']: team['key'] for team in read_json(path)['teams']}


def load_games(db, owner):
    """Every match of every season with its key, time, players and what each side brought."""
    slugs = {season['name']: season['slug'] for season in sources.seasons()}
    games = []
    rosters = {}
    for league_id, name in db.execute('SELECT Id, Name FROM Leagues ORDER BY CreatedAt, Id'):
        slug = slugs.get(name)
        if slug is None:
            continue
        teams = {row[0]: {'coachId': row[1], 'coach': row[2], 'name': row[3]} for row in db.execute(
            'SELECT Id, CoachId, CoachName, Name FROM Teams WHERE LeagueId = ?', (league_id,))}
        for team_id, team in teams.items():
            rosters[(slug, team['coachId'])] = fingerprint(row[0] for row in db.execute(
                'SELECT e.Name FROM Picks p JOIN Pokemon e ON e.Id = p.PokemonEntryId WHERE p.TeamId = ?',
                (team_id,)))
        originals = season_replays(slug)
        rows = list(db.execute(
            'SELECT Id, Week, PlayoffRound, PlayoffSlot, HomeTeamId, AwayTeamId, ReplayLog, ReplayHomeSide, '
            'ReportedAt, HomePlayerId, AwayPlayerId, HomeTeamExport, AwayTeamExport, Result '
            'FROM Matches WHERE LeagueId = ? ORDER BY Id', (league_id,)))
        ordinals = collections.Counter()
        for index, row in enumerate(rows):
            (match_id, week, playoff_round, playoff_slot, home_id, away_id, log, home_side, reported,
             home_player, away_player, home_export, away_export, result) = row
            home, away = teams[home_id], teams[away_id]
            series = (week, playoff_round, playoff_slot, home['coachId'], away['coachId'])
            ordinals[series] += 1
            facts = replay_facts.parse_log(log) if log else None
            sides = {}
            for side, team, player, export, log_side in (
                    ('home', home, home_player, home_export, home_side),
                    ('away', away, away_player, away_export, OTHER_SIDE.get(home_side))):
                seen = facts['brought'][log_side] if facts and log_side else []
                people = {owner.get(team['coachId'], team['coachId'])}
                if player:
                    people.add(owner.get(player, player))
                sides[side] = {
                    'coachId': team['coachId'], 'coach': team['coach'], 'team': team['name'],
                    'playerId': player, 'people': people, 'seen': seen, 'fingerprint': fingerprint(seen),
                    'battleExport': export is not None, 'links': [],
                }
            games.append({
                'slug': slug, 'season': name, 'matchId': match_id, 'result': result,
                'key': {'season': name, 'week': week, 'playoffRound': playoff_round, 'playoffSlot': playoff_slot,
                        'homeCoachId': home['coachId'], 'awayCoachId': away['coachId'], 'game': ordinals[series]},
                'playedAt': ticks_to_time(reported),
                'replayId': originals[index]['replayId'] if originals and index < len(originals) else None,
                'sides': sides,
            })
    return games, rosters


def extra_postings(postings, rows, sheet, owner):
    """A paste the sheets or a #match-results table name that no #pastes message holds is its own posting."""
    posted = {posting['pasteId'] for posting in postings}
    trainers = {slug: trainer_people(slug) for slug in {entry['season'] for entry in sheet}}
    keys = {slug: team_keys(slug) for slug in {row['season'] for row in rows}}
    extra = {}
    for entry in sheet:
        paste_id = pastes_download_id(entry['url'])
        person = trainers[entry['season']].get(species.to_id(entry['trainer']))
        if paste_id is None or paste_id in posted or person is None:
            continue
        source = entry.get('source', {})
        extra.setdefault(paste_id, {
            'key': f"sheet:{entry['season']}:{source.get('tab')}!{source.get('cell')}",
            'source': 'sheet', 'pasteId': paste_id, 'url': pastes.PASTE_URL.format(id=paste_id),
            'authorId': person, 'author': entry['trainer'], 'postedAt': None, 'season': entry['season'],
            'messageId': None, 'messageUrl': None, 'label': f"Week {entry['week']}", 'linksInMessage': 1,
            'edited': False, 'sheetWeek': entry['week'],
        })
    for row in rows:
        coaches = {key: coach for coach, key in keys[row['season']].items()}
        for position, side in enumerate(row['sides']):
            coach = coaches.get(side['team'])
            if side['pasteId'] is None or side['pasteId'] in posted or coach is None:
                continue
            extra.setdefault(side['pasteId'], {
                'key': f"results:{row['messageId']}:{row['replayId']}:{position}",
                'source': 'match-results', 'pasteId': side['pasteId'],
                'url': pastes.PASTE_URL.format(id=side['pasteId']), 'authorId': owner.get(coach, coach),
                'author': side['team'], 'postedAt': row['postedAt'], 'season': row['season'],
                'messageId': row['messageId'], 'messageUrl': None, 'label': side['team'], 'linksInMessage': 1,
                'edited': False,
            })
    return [pastes.attach_paste(posting) for posting in extra.values()]


def pastes_download_id(url):
    ids = pastes_download.paste_ids(url)
    return ids[0] if ids else None


def evidence(rows, sheet):
    """Pairs the records state outright: (replay id, team coach) to a paste id, and (person, week) to paste ids."""
    trainers = {slug: trainer_people(slug) for slug in {entry['season'] for entry in sheet}}
    keys = {slug: team_keys(slug) for slug in {row['season'] for row in rows}}
    by_results = {}
    for row in rows:
        coaches = {key: coach for coach, key in keys[row['season']].items()}
        for side in row['sides']:
            if row['replayId'] and side['pasteId'] and side['team'] in coaches:
                by_results[(row['replayId'], coaches[side['team']])] = side['pasteId']
    by_sheet = collections.defaultdict(set)
    for entry in sheet:
        person = trainers[entry['season']].get(species.to_id(entry['trainer']))
        paste_id = pastes_download_id(entry['url'])
        if person and paste_id:
            by_sheet[(entry['season'], person, entry['week'])].add(paste_id)
    return by_results, by_sheet


def cost(game, side, posting, by_results, by_sheet):
    """How strongly a posting belongs to a game side: below zero when a record says so, else hours apart."""
    if (game['replayId']
            and posting['pasteId'] is not None
            and by_results.get((game['replayId'], side['coachId'])) == posting['pasteId']):
        return RESULTS_EVIDENCE_COST
    if any(posting['pasteId'] in by_sheet.get((game['slug'], person, game['key']['week']), ())
           for person in side['people']):
        return SHEET_EVIDENCE_COST
    if posting['time'] is None or game['playedAt'] is None:
        return UNTIMED_COST
    return abs(hours_between(posting['time'], game['playedAt']))


def offset(game, posting):
    if posting['time'] is None or game['playedAt'] is None:
        return None
    return round(hours_between(posting['time'], game['playedAt']), 1)


def link(game, side_name, posting, how):
    side = game['sides'][side_name]
    side['links'].append({'posting': posting, 'how': how, 'hours': offset(game, posting)})
    posting['games'].append({'game': game, 'side': side_name, 'how': how})


def beside(game, posting):
    hours = offset(game, posting)
    return hours is not None and abs(hours) <= BESIDE_HOURS


def same_team_pairs(games, postings, by_results, by_sheet, fits):
    pairs = []
    for game in games:
        for side_name, side in game['sides'].items():
            for posting in postings:
                if posting['season'] == game['slug'] and posting['fingerprint'] == side['fingerprint'] \
                        and side['fingerprint'] and fits(game, side, posting):
                    pairs.append((cost(game, side, posting, by_results, by_sheet), game['matchId'], side_name,
                                  posting['key'], game, posting))
    pairs.sort(key=lambda pair: pair[:4])
    return pairs


def how_of(spent):
    return 'results' if spent == RESULTS_EVIDENCE_COST else 'sheet' if spent == SHEET_EVIDENCE_COST else 'team'


def assign(games, postings, by_results, by_sheet):
    """Each side takes the nearest posting of the same six by its own people, or by anyone beside the game.

    A posting serves one side here; any left over that sits beside a side of the same six is that side's
    paste posted again; a side still without one takes the nearest posting of its own people of the same
    six, made for another game (the team was reused without being posted again).
    """
    def first(game, side, posting):
        return posting['person'] in side['people'] or beside(game, posting)

    for spent, _, side_name, _, game, posting in same_team_pairs(games, postings, by_results, by_sheet, first):
        if not game['sides'][side_name]['links'] and not posting['games']:
            link(game, side_name, posting, how_of(spent))
    for _, _, side_name, _, game, posting in same_team_pairs(
            games, postings, by_results, by_sheet, lambda game, side, posting: beside(game, posting)):
        if not posting['games']:
            link(game, side_name, posting, 'again')
    for _, _, side_name, _, game, posting in same_team_pairs(
            games, postings, by_results, by_sheet, lambda game, side, posting: posting['person'] in side['people']):
        if not game['sides'][side_name]['links']:
            link(game, side_name, posting, 'reused')


def assign_unseen(games, postings, rosters):
    """A side with no replay takes the one unused posting of its people beside the game that fits its roster."""
    for game in games:
        for side_name, side in game['sides'].items():
            if side['fingerprint'] or side['links'] or game['playedAt'] is None:
                continue
            roster = rosters.get((game['slug'], side['coachId']), frozenset())
            nearby = [posting for posting in postings
                      if posting['season'] == game['slug'] and posting['person'] in side['people']
                      and not posting['games'] and posting['time'] is not None and posting['fingerprint'] <= roster
                      and -NO_REPLAY_BEFORE_HOURS <= hours_between(posting['time'], game['playedAt'])
                      <= NO_REPLAY_AFTER_HOURS]
            if len(nearby) == 1:
                link(game, side_name, nearby[0], 'time')
            side['candidates'] = len(nearby)


def describe_game(game):
    key = game['key']
    if key['playoffRound']:
        return f"{game['season']} playoff round {key['playoffRound']} slot {key['playoffSlot']} game {key['game']}"
    return f"{game['season']} week {key['week']}"


def posting_label(posting):
    when = posting['postedAt'][:16].replace('T', ' ') if posting['postedAt'] else 'undated'
    return f"{posting['author']} {when} {posting['url'] or posting['messageUrl']}"


def describe_gap(game, side, postings):
    if not side['fingerprint']:
        if game['playedAt'] is None:
            return 'no replay and no date for the game'
        if side.get('candidates'):
            return f"no replay, and {side['candidates']} postings beside the game in time"
        return 'no replay, and nothing posted beside the game in time'
    mine = [posting for posting in postings
            if posting['season'] == game['slug'] and posting['person'] in side['people']]
    if not mine:
        return 'nothing posted by this coach this season'
    nearest = max(mine, key=lambda posting: (len(posting['fingerprint'] & side['fingerprint']),
                                             -abs(offset(game, posting) or UNTIMED_COST)))
    if len(nearest['fingerprint'] & side['fingerprint']) < NEAR_SHARED:
        return 'no posting of the six brought'
    missing = ', '.join(sorted(side['fingerprint'] - nearest['fingerprint']))
    extra = ', '.join(sorted(nearest['fingerprint'] - side['fingerprint']))
    return f"no posting of the six brought; the closest ({posting_label(nearest)}) has {extra} for {missing}"


def discards(postings):
    """Postings that look like mistakes: one of a person's pair posted close together that no game used."""
    out = {}
    own = collections.defaultdict(list)
    for posting in postings:
        if posting['time'] is not None and posting['source'] == 'discord':
            own[posting['person']].append(posting)
    for posting in postings:
        if posting['games']:
            continue
        if not posting['fetched']:
            out[posting['key']] = 'the paste no longer exists'
            continue
        if len(posting['sets']) != TEAM_SIZE:
            out[posting['key']] = f"{len(posting['sets'])} Pokemon, not a team of {TEAM_SIZE}"
            continue
        for other in own.get(posting['person'], []):
            if other is posting or posting['time'] is None:
                continue
            gap = other['time'] - posting['time']
            if abs(gap) > REPLACED_WITHIN:
                continue
            minutes = int(abs(gap).total_seconds() // SECONDS_PER_MINUTE)
            when = 'later' if gap > datetime.timedelta(0) else 'earlier'
            if other['fingerprint'] == posting['fingerprint']:
                out[posting['key']] = f"the same team was posted {minutes} min {when}"
                break
            if other['games']:
                changed = len(posting['fingerprint'] - other['fingerprint'])
                where = other['url'] or other['messageUrl']
                out[posting['key']] = (f"{where}, posted {minutes} min {when} with {changed} Pokemon "
                                       f"different, is the one {describe_game(other['games'][0]['game'])} used")
                break
    return out


def team_owner(posting):
    """The coach whose team the paste is: the side it was used by, else whoever posted it."""
    if posting['games']:
        first = posting['games'][0]
        return first['game']['sides'][first['side']]['coachId']
    return posting['person']


def stored_paste(posting):
    return {
        'key': posting['key'], 'source': posting['source'], 'season': posting['seasonName'],
        'coachId': team_owner(posting), 'authorId': posting['authorId'], 'author': posting['author'],
        'postedAt': posting['postedAt'], 'url': posting['url'], 'title': posting['title'],
        'messageUrl': posting['messageUrl'], 'label': posting['label'] or None,
        'export': pastes.export_of(posting['sets']),
        'games': [dict(used['game']['key'], side=used['side'], how=used['how']) for used in posting['games']],
    }


def gap_rows(games, postings, season):
    for game in games:
        if game['season'] != season:
            continue
        for side_name, side in game['sides'].items():
            if side['links'] or side['battleExport']:
                continue
            played = game['playedAt'].date() if game['playedAt'] else ''
            yield (f"| {describe_game(game)} | {played} | {side_name} | {side['coach']} | "
                   f"{describe_gap(game, side, postings)} |")


def write_report(path, games, postings, discarded):
    covered = sum(1 for game in games for side in game['sides'].values() if side['links'] or side['battleExport'])
    lines = ['# Team pastes', '',
             f"{len(postings)} postings, {len(discarded)} discarded as mistakes, "
             f"{covered} of {2 * len(games)} game sides have a paste.", '', '## Gaps', '']
    for season in dict.fromkeys(game['season'] for game in games):
        rows = list(gap_rows(games, postings, season))
        lines += [f"### {season}: {len(rows)} sides", '']
        if rows:
            lines += ['| Game | Played | Side | Coach | Why |', '| --- | --- | --- | --- | --- |'] + rows + ['']
    lines += ['## Reused teams', '', 'The side brought the same six as a paste its coach posted for another game.', '']
    for game in games:
        for side_name, side in game['sides'].items():
            for found in side['links']:
                if found['how'] == 'reused':
                    lines.append(f"- {describe_game(game)} {side_name} {side['coach']}: "
                                 f"{posting_label(found['posting'])}")
    lines += ['', '## Matched far from the game', '', f"The same six as the replay, posted over {FAR_HOURS} h away.", '']
    for game in games:
        for side_name, side in game['sides'].items():
            for found in side['links']:
                if found['how'] == 'team' and found['hours'] is not None and abs(found['hours']) > FAR_HOURS:
                    lines.append(f"- {describe_game(game)} {side_name} {side['coach']}: "
                                 f"{posting_label(found['posting'])}, {found['hours']} h")
    lines += ['', '## Discarded', '']
    by_key = {posting['key']: posting for posting in postings}
    lines += [f"- {posting_label(by_key[key])}: {why}" for key, why in discarded.items()]
    lines += ['', '## Stored, used by no game', '']
    lines += [f"- {posting['seasonName']} {posting_label(posting)}" + (f" \"{posting['label']}\"" if posting['label'] else '')
              for posting in postings if not posting['games'] and posting['key'] not in discarded]
    with open(path, 'w', encoding='utf-8', newline='\n') as f:
        f.write('\n'.join(lines) + '\n')


def prepare(postings, owner, names):
    for posting in postings:
        posting['person'] = owner.get(posting['authorId'], posting['authorId'])
        posting['seasonName'] = names.get(posting['season'])
        posting['fingerprint'] = fingerprint(entry['species'] for entry in posting['sets'])
        posting['time'] = pastes.parse_time(posting['postedAt']) if posting['postedAt'] else None
        posting['games'] = []
    postings.sort(key=lambda posting: (posting['postedAt'] or '', posting['key']))
    return postings


def match(games, rosters, postings, rows, sheet):
    by_results, by_sheet = evidence(rows, sheet)
    assign(games, postings, by_results, by_sheet)
    assign_unseen(games, postings, rosters)
    return discards(postings)


def main(database):
    sys.stdout.reconfigure(encoding='utf-8')
    owner = accounts()
    names = {season['slug']: season['name'] for season in sources.seasons()}
    with contextlib.closing(snapshot(database)) as db:
        games, rosters = load_games(db, owner)
    postings, rows, sheet = pastes.collect()
    postings = prepare(postings + extra_postings(postings, rows, sheet, owner), owner, names)
    discarded = match(games, rosters, postings, rows, sheet)

    folder = os.path.join(paths.data_root(), 'pastes')
    os.makedirs(folder, exist_ok=True)
    output = {
        'schema': SCHEMA,
        'pastes': [stored_paste(posting) for posting in postings if posting['key'] not in discarded],
        'discarded': [dict(stored_paste(posting), why=discarded[posting['key']])
                      for posting in postings if posting['key'] in discarded],
    }
    with open(os.path.join(folder, 'pastes.json'), 'w', encoding='utf-8', newline='\n') as f:
        json.dump(output, f, ensure_ascii=False, indent=1)
    write_report(os.path.join(folder, 'report.md'), games, postings, discarded)
    sides = collections.Counter(
        (game['slug'], side['links'][0]['how'] if side['links'] else 'battle' if side['battleExport'] else 'gap')
        for game in games for side in game['sides'].values())
    for item in sorted(sides.items()):
        print(*item)
    print('postings', len(postings), 'discarded', len(discarded),
          'unused', sum(1 for posting in postings if not posting['games'] and posting['key'] not in discarded))


if __name__ == '__main__':
    main(sys.argv[1])
