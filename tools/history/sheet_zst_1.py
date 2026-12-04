"""Stage 1 for ZST 1: reads the dumped sheet tabs and writes seasons/zst-1/sheet.json."""
import collections
import json
import os
import re
import sys

import paths
import tabs

SLUG = 'zst-1'
NAME = 'ZST 1'
BACKEND = 'backend-sheet'
PUBLIC = 'sheet'
OUTPUT_FILE = 'sheet.json'
SCHEMA_VERSION = 1
WEEKS_PLAYED = 11
DRAFT_TIERS = ('S', 'A', 'B', 'C')
PASS_MARK = '*'
NO_TIER_MARK = '-'
REPLAY_URL = re.compile(r'^https://replay\.pokemonshowdown\.com/[A-Za-z0-9_-]+$')
PASTE_URL = re.compile(r'^https://pokepast\.es/[0-9a-f]+$')
WEEK_LABEL = re.compile(r'^Week (\d+)$')
EXAMPLE_LIMIT = 5
NUMERIC_TOLERANCE = 1e-6
MEGA_PREFIX = 'M-'
WIPE_SIZE = 6
COMPARED_TABS = {'Draft': 1, 'Results': 1, 'Scrapes': 1, 'Team Info': 1, 'Pokedex': 2, 'Nicknames': 1}
MATCHES_PER_WEEK_ROWS = 6
MAIN_WEEK_BLOCK_WIDTH = 4

DRAFT_FIRST_OPTION_COLUMN = 9
DRAFT_OPTION_SLOTS = 7
DRAFT_COLUMNS = {'number': 0, 'tier': 1, 'pokemon': 2, 'tera': 3, 'trainer': 4, 'team': 5, 'abbreviation': 6}

RESULTS_COLUMNS = {
    'week': 0, 'homeTeam': 1, 'home': 2, 'homeScore': 3, 'awayScore': 4, 'away': 5, 'awayTeam': 6,
    'homeKills': 9, 'homeDeaths': 10, 'awayKills': 13, 'awayDeaths': 14,
}
STANDINGS_FIRST_COLUMN = 17
STANDINGS_FIELDS = ('team', 'abbreviation', 'wins', 'losses', 'kills', 'deaths', 'diff')

SCRAPE_COLUMNS = {
    'pokemon': 1, 'nickname': 2, 'kills': 3, 'deaths': 4, 'wins': 5, 'losses': 6, 'games': 7,
    'damageDealt': 8, 'damageTaken': 9, 'hpRecovered': 11, 'hpHealed': 12, 'crits': 13, 'week': 14, 'link': 15,
}
PASTE_COLUMNS = {'trainer': 17, 'week': 18, 'url': 19, 'note': 21}
CONTRIBUTOR_COLUMN = 17
CONTRIBUTOR_FIRST_ROW = 40
CONTRIBUTOR_LAST_ROW = 53

POKEDEX_HEADER_ROW = 1
POKEDEX_FIRST_ROW = 2

TEAM_INFO_COLUMNS = {'trainer': 1, 'team': 2, 'abbreviation': 3, 'colour': 5, 'quote': 6}


def number(text):
    text = text.strip()
    if not text:
        return None
    value = float(text)
    return int(value) if value == int(value) else value


def cell(row, column):
    return row[column].strip() if column < len(row) else ''


def blank_to_none(text):
    return text or None


def normal_name(text):
    return text.strip().lstrip('.').casefold()


class Season:
    def __init__(self):
        self.backend = tabs.Book(SLUG, BACKEND)
        self.public = tabs.Book(SLUG, PUBLIC)
        self.gaps = []
        self.extra = {}

    def gap(self, kind, detail, source=None):
        self.gaps.append({'kind': kind, 'detail': detail, 'source': source or {}})

    def src(self, tab, row, column, book=None):
        return (book or self.backend).source(tab, row, column)

    def build_teams(self):
        rows = self.backend.values('Team Info')
        teams = []
        for index, row in enumerate(rows[1:], 1):
            if not cell(row, TEAM_INFO_COLUMNS['abbreviation']):
                continue
            colour = blank_to_none(cell(row, TEAM_INFO_COLUMNS['colour']))
            team = {
                'trainer': cell(row, TEAM_INFO_COLUMNS['trainer']),
                'team': cell(row, TEAM_INFO_COLUMNS['team']),
                'abbreviation': cell(row, TEAM_INFO_COLUMNS['abbreviation']),
                'colour': colour,
                'quote': blank_to_none(cell(row, TEAM_INFO_COLUMNS['quote'])),
                'otherNames': [],
                'source': self.src('Team Info', index, 0),
            }
            if colour is None:
                self.gap('missing-colour', f"{team['team']} has no Color Hex in Team Info", self.src('Team Info', index, TEAM_INFO_COLUMNS['colour']))
            teams.append(team)
        self.teams = teams
        self.by_abbreviation = {t['abbreviation']: t for t in teams}
        self.by_normal_name = {normal_name(t['trainer']): t for t in teams}

    def note_trainer_spelling(self, spelling, source):
        spelling = spelling.strip()
        team = self.by_normal_name.get(normal_name(spelling))
        if team is None:
            self.gap('unknown-trainer', f'Trainer spelling {spelling!r} matches no Team Info trainer', source)
            return None
        if spelling != team['trainer'] and spelling not in team['otherNames']:
            team['otherNames'].append(spelling)
        return team

    def build_pool(self):
        rows = self.backend.values('Pokedex')
        header = rows[POKEDEX_HEADER_ROW]
        column = {}
        for index, name in enumerate(header):
            column.setdefault(name, index)
        pool = []
        tier_counts = collections.Counter()
        for index in range(POKEDEX_FIRST_ROW, len(rows)):
            row = rows[index]
            tier = cell(row, column['Tier'])
            if tier not in DRAFT_TIERS:
                continue
            abilities = [cell(row, column[k]) for k in ('Ability I', 'Ability II', 'Hidden Ability')]
            pool.append({
                'name': cell(row, column['Pokemon']),
                'tier': tier,
                'dex': number(cell(row, column['Dex'])),
                'showdownName': None,
                'spriteId': blank_to_none(cell(row, column['Raw (Showdown)'])),
                'type1': blank_to_none(cell(row, column['Type I'])),
                'type2': blank_to_none(cell(row, column['Type II'])),
                'hp': number(cell(row, column['HP'])),
                'atk': number(cell(row, column['Atk'])),
                'def': number(cell(row, column['Def'])),
                'spa': number(cell(row, column['SpA'])),
                'spd': number(cell(row, column['SpD'])),
                'spe': number(cell(row, column['Spe'])),
                'abilities': [a for a in abilities if a],
                'source': self.src('Pokedex', index, column['Pokemon']),
            })
            tier_counts[tier] += 1
        self.pool = pool
        self.pool_by_name = {p['name']: p for p in pool}
        self.pokedex_rows = rows
        self.pokedex_column = column
        if len(self.pool_by_name) != len(pool):
            self.gap('duplicate-pool-name', 'Pokedex lists a drafted-tier name more than once')
        tiers_outside = collections.Counter(
            cell(r, column['Tier']) for r in rows[POKEDEX_FIRST_ROW:] if cell(r, column['Tier']) not in DRAFT_TIERS)
        self.extra['undraftableTiers'] = {
            'detail': 'Pokedex Tier values outside S/A/B/C: X (41 mons, Tier List header calls them Banned) and Z (the rest, not in the tier list). Not in pool.',
            'counts': dict(tiers_outside),
            'bannedXMons': [cell(r, column['Pokemon']) for r in rows[POKEDEX_FIRST_ROW:] if cell(r, column['Tier']) == 'X'],
            'source': self.src('Pokedex', POKEDEX_HEADER_ROW, column['Tier']),
        }

    def build_draft(self):
        rows = self.backend.values('Draft')
        events = []
        last_data_row = 0
        previous_number = None
        for index, row in enumerate(rows):
            if index == 0:
                continue
            tier_text = cell(row, DRAFT_COLUMNS['tier'])
            pokemon = cell(row, DRAFT_COLUMNS['pokemon'])
            if not tier_text and not pokemon:
                continue
            last_data_row = index
            trainer = cell(row, DRAFT_COLUMNS['trainer'])
            self.note_trainer_spelling(trainer, self.src('Draft', index, DRAFT_COLUMNS['trainer']))
            abbreviation = cell(row, DRAFT_COLUMNS['abbreviation'])
            team = self.by_normal_name.get(normal_name(trainer))
            if team is not None and team['abbreviation'] != abbreviation:
                self.gap('draft-abbreviation-mismatch', f'Draft row {index + 1}: {trainer} has Abbv {abbreviation}, Team Info says {team["abbreviation"]}', self.src('Draft', index, 6))
            pick_number = number(cell(row, DRAFT_COLUMNS['number']))
            if pick_number is None:
                pick_number = previous_number + 1
                self.gap('inferred-pick-number', f'Draft row {index + 1} has no Pick # (between {previous_number} and the next row); assumed {pick_number}', self.src('Draft', index, 0))
            previous_number = pick_number
            offered = []
            for slot in range(DRAFT_OPTION_SLOTS):
                option = cell(row, DRAFT_FIRST_OPTION_COLUMN + 2 * slot)
                if option:
                    offered.append({'name': option, 'teraType': blank_to_none(cell(row, DRAFT_FIRST_OPTION_COLUMN + 2 * slot + 1))})
            source = self.src('Draft', index, 0)
            tier = tier_text.rstrip(PASS_MARK)
            is_pass = tier_text.endswith(PASS_MARK) or not pokemon
            if is_pass:
                event = {'kind': 'pass', 'number': pick_number, 'trainer': trainer, 'tier': None if tier == NO_TIER_MARK else tier, 'offered': offered, 'source': source}
                if tier == NO_TIER_MARK:
                    event['noTierMarker'] = True
            else:
                event = {
                    'kind': 'pick', 'number': pick_number, 'trainer': trainer, 'tier': tier, 'pokemon': pokemon,
                    'teraType': blank_to_none(cell(row, DRAFT_COLUMNS['tera'])), 'offered': offered, 'source': source,
                }
            events.append(event)
        self.draft_events = events
        self.draft_last_row = last_data_row
        self.derive_tier_rules()
        picks = [e for e in events if e['kind'] == 'pick']
        passes = [e for e in events if e['kind'] == 'pass']
        self.picks, self.passes = picks, passes
        no_tier = [e for e in passes if e['tier'] is None]
        self.draft_notes = [
            f'Draft rows 2 to {last_data_row + 1} hold data; later rows only carry a pre-filled pick number, trainer and team.',
            f'{len(picks)} picks, {len(passes)} passes ({len(passes) - len(no_tier)} marked with a trailing asterisk, {len(no_tier)} rows with tier "-" and no options).',
            'Rows with tier "-" are kept as passes with tier null, no options and noTierMarker true: the sheet shows no pokemon and no options for them.',
            'Tera types are only rolled for C tier options; Mega picks have a blank tera type even in C tier.',
        ]
        self.check_dash_rows()

    def derive_tier_rules(self):
        picks_per_team = collections.defaultdict(collections.Counter)
        options = collections.defaultdict(collections.Counter)
        abbreviation_of = {t['trainer']: t['abbreviation'] for t in self.teams}
        for event in self.draft_events:
            if event['tier'] is None:
                continue
            options[event['tier']][len(event['offered'])] += 1
            if event['kind'] == 'pick':
                team = self.by_normal_name.get(normal_name(event['trainer']))
                picks_per_team[team['abbreviation']][event['tier']] += 1
        rules = []
        for tier in DRAFT_TIERS:
            slots = collections.Counter(picks_per_team[t['abbreviation']][tier] for t in self.teams)
            slots_per_team = slots.most_common(1)[0][0]
            offered = options[tier].most_common(1)[0][0]
            rules.append({'tier': tier, 'slotsPerTeam': slots_per_team, 'optionsOffered': offered})
            for event in self.draft_events:
                if event['tier'] == tier and len(event['offered']) != offered:
                    self.gap('draft-option-count', f'Draft pick {event["number"]} ({tier} tier) shows {len(event["offered"])} options, the tier normally offers {offered}', event['source'])
        self.tier_rules = rules
        self.rule_by_tier = {r['tier']: r for r in rules}

    def check_dash_rows(self):
        size = collections.Counter()
        dash = []
        for event in self.draft_events:
            team = self.by_normal_name.get(normal_name(event['trainer']))['abbreviation']
            if event['kind'] == 'pick':
                size[team] += 1
            elif event['tier'] is None:
                dash.append((event['number'], team, size[team]))
        full = sum(1 for _, _, s in dash if s >= sum(r['slotsPerTeam'] for r in self.tier_rules))
        self.draft_notes.append(
            f'{len(dash)} "-" rows, {full} of them for a team that already had a full roster at that point: '
            + ', '.join(f'#{n} {t} ({s} picks)' for n, t, s in dash))

    def build_rosters(self):
        rosters = []
        total = sum(r['slotsPerTeam'] for r in self.tier_rules)
        for team in self.teams:
            mons = []
            for event in self.picks:
                owner = self.by_normal_name.get(normal_name(event['trainer']))
                if owner is team:
                    mons.append({'name': event['pokemon'], 'tier': event['tier'], 'teraType': event['teraType']})
            rosters.append({'trainer': team['trainer'], 'pokemon': mons})
            by_tier = collections.Counter(m['tier'] for m in mons)
            for rule in self.tier_rules:
                if by_tier[rule['tier']] != rule['slotsPerTeam']:
                    self.gap('roster-size', f"{team['trainer']} has {by_tier[rule['tier']]} {rule['tier']} tier picks, rule says {rule['slotsPerTeam']}")
            if len(mons) != total:
                self.gap('roster-size', f"{team['trainer']} has {len(mons)} picks, rules give {total}")
        self.rosters = rosters
        self.owner_of = {}
        for team, roster in zip(self.teams, rosters):
            for mon in roster['pokemon']:
                self.owner_of[mon['name']] = team['abbreviation']
        for event in self.picks:
            entry = self.pool_by_name.get(event['pokemon'])
            if entry is None:
                self.gap('pick-not-in-pool', f"{event['pokemon']} (pick {event['number']}) is not in the Pokedex tier list", event['source'])
            elif entry['tier'] != event['tier']:
                self.gap('pick-tier-differs', f"{event['pokemon']} drafted as {event['tier']} but Pokedex tier is {entry['tier']}", event['source'])
            for option in event['offered']:
                if option['name'] not in self.pool_by_name:
                    self.gap('option-not-in-pool', f"Option {option['name']} (pick {event['number']}) is not in the Pokedex tier list", event['source'])
        column = self.pokedex_column
        for index in range(POKEDEX_FIRST_ROW, len(self.pokedex_rows)):
            row = self.pokedex_rows[index]
            name = cell(row, column['Pokemon'])
            current = cell(row, column['Current Trainer'])
            owner = self.owner_of.get(name)
            expected = self.by_abbreviation[owner]['trainer'] if owner else ''
            if normal_name(current) != normal_name(expected):
                self.gap('pokedex-owner-differs', f'Pokedex says {name} belongs to {current or "nobody"}, the draft says {expected or "nobody"}', self.src('Pokedex', index, column['Current Trainer']))

    def build_matches(self):
        rows = self.backend.values('Results')
        matches = []
        unplayed = collections.defaultdict(list)
        for index, row in enumerate(rows):
            week = number(cell(row, RESULTS_COLUMNS['week'])) if index else None
            if week is None:
                continue
            home = cell(row, RESULTS_COLUMNS['home'])
            away = cell(row, RESULTS_COLUMNS['away'])
            home_score = number(cell(row, RESULTS_COLUMNS['homeScore']))
            away_score = number(cell(row, RESULTS_COLUMNS['awayScore']))
            source = self.src('Results', index, 0)
            if week > WEEKS_PLAYED:
                unplayed[week].append(f'{home} v {away}')
                continue
            match = {
                'stage': 'regular', 'week': week, 'home': home, 'away': away,
                'homeScore': home_score, 'awayScore': away_score, 'replays': [], 'source': source,
                'kills': {'home': number(cell(row, RESULTS_COLUMNS['homeKills'])), 'away': number(cell(row, RESULTS_COLUMNS['awayKills']))},
            }
            for abbreviation in (home, away):
                if abbreviation not in self.by_abbreviation:
                    self.gap('unknown-team', f'Results week {week} names unknown team {abbreviation}', source)
            if home_score is not None and home_score == away_score:
                self.gap('level-score-double-loss', f'Week {week} {home} v {away} is {home_score}-{away_score}: Results records a loss (W 0, L 1, K 6, D 6) for both teams and there is no replay, so it reads as a double forfeit; the standings count a loss for each', source)
            if home_score is None or away_score is None:
                self.gap('missing-score', f'Week {week} {home} v {away} has no score', source)
            matches.append(match)
        for week, listing in unplayed.items():
            self.gap('unplayed-week', f'Backend Results lists week {int(week)} ({len(listing)} fixtures: {", ".join(listing)}) with no scores; the public Main shows only weeks 1 to {WEEKS_PLAYED} and standings have {WEEKS_PLAYED} games per team, so it is treated as unplayed and left out of matches', self.src('Results', 0, 0))
        self.matches = matches
        self.match_index = {(m['week'], frozenset((m['home'], m['away']))): m for m in matches}
        self.weeks = max(m['week'] for m in matches)
        for week in range(1, self.weeks + 1):
            count = sum(1 for m in matches if m['week'] == week)
            if count != len(self.teams) // 2:
                self.gap('week-match-count', f'Week {week} has {count} matches, expected {len(self.teams) // 2}')

    def build_standings(self):
        rows = self.backend.values('Results')
        backend = {}
        for index, row in enumerate(rows[1:], 1):
            abbreviation = cell(row, STANDINGS_FIRST_COLUMN + 1)
            if not abbreviation:
                continue
            values = [cell(row, STANDINGS_FIRST_COLUMN + k) for k in range(len(STANDINGS_FIELDS))]
            entry = dict(zip(STANDINGS_FIELDS, values))
            for key in STANDINGS_FIELDS[2:]:
                entry[key] = number(entry[key])
            entry['source'] = self.src('Results', index, STANDINGS_FIRST_COLUMN)
            backend[abbreviation] = entry
        public = self.public.values('Main')
        ranked = []
        header_row = next(i for i, r in enumerate(public) if cell(r, 2) == 'Team' and cell(r, 4) == 'Abbv')
        for index in range(header_row + 1, len(public)):
            abbreviation = cell(public[index], 4)
            if not abbreviation:
                break
            ranked.append((abbreviation, index))
        standings = []
        for rank, (abbreviation, index) in enumerate(ranked, 1):
            entry = backend.get(abbreviation)
            if entry is None:
                self.gap('standings-missing', f'{abbreviation} is in the public Main standings but not the backend Results table', self.src('Main', index, 4, self.public))
                continue
            row = public[index]
            public_values = [number(cell(row, c)) for c in (5, 6, 7, 8, 9)]
            if public_values != [entry[k] for k in ('wins', 'losses', 'kills', 'deaths', 'diff')]:
                self.gap('standings-differ', f'{abbreviation} standings differ: public Main {public_values}, backend Results {[entry[k] for k in ("wins", "losses", "kills", "deaths", "diff")]}', self.src('Main', index, 4, self.public))
            standings.append({
                'abbreviation': abbreviation, 'wins': entry['wins'], 'losses': entry['losses'], 'kills': entry['kills'],
                'deaths': entry['deaths'], 'diff': entry['diff'], 'rank': rank, 'source': entry['source'],
            })
        if len(standings) != len(self.teams):
            self.gap('standings-count', f'{len(standings)} standings rows for {len(self.teams)} teams')
        self.standings = standings
        self.rank_note = 'Rank is the row order of the public Main "Team Standings" table (wins, then diff, then K); the sheet has no rank column.'

    def compare_matches_to_main(self):
        public = self.public.values('Main')
        main = {}
        for index, row in enumerate(public):
            for column, text in enumerate(row):
                found = WEEK_LABEL.match(text.strip())
                if not found:
                    continue
                week = int(found.group(1))
                for offset in range(1, MATCHES_PER_WEEK_ROWS + 1):
                    if index + offset >= len(public):
                        break
                    line = public[index + offset]
                    home, home_score, away_score, away = (cell(line, column + k) for k in range(MAIN_WEEK_BLOCK_WIDTH))
                    if home:
                        main[(week, frozenset((home, away)))] = (home, number(home_score), number(away_score), away, self.src('Main', index + offset, column, self.public))
        for key, (home, home_score, away_score, away, source) in main.items():
            match = self.match_index.get(key)
            if match is None:
                self.gap('main-match-differs', f'Public Main week {key[0]} lists {home} v {away}, absent from backend Results', source)
            elif (match['home'], match['homeScore'], match['awayScore'], match['away']) != (home, home_score, away_score, away):
                self.gap('main-match-differs', f'Week {key[0]} {home} v {away}: public Main {home_score}-{away_score}, backend Results {match["home"]} {match["homeScore"]}-{match["awayScore"]} {match["away"]}', source)
        for key, match in self.match_index.items():
            if key not in main:
                self.gap('main-match-differs', f'Backend Results week {key[0]} {match["home"]} v {match["away"]} is missing from the public Main', match['source'])
        self.main_match_count = len(main)

    def build_scrapes(self):
        rows = self.backend.values('Scrapes')
        links = self.backend.links('Scrapes')
        games = []
        current = None
        pastes = []
        paste_notes = []
        for index, row in enumerate(rows):
            if index == 0:
                continue
            trainer = cell(row, PASTE_COLUMNS['trainer'])
            if trainer:
                url = cell(row, PASTE_COLUMNS['url'])
                week = number(cell(row, PASTE_COLUMNS['week']))
                self.note_trainer_spelling(trainer, self.src('Scrapes', index, PASTE_COLUMNS['trainer']))
                link = links.get(tabs.cell_name(index, PASTE_COLUMNS['url']), url).strip()
                source = self.src('Scrapes', index, PASTE_COLUMNS['url'])
                if not link:
                    self.gap('missing-paste', f'{trainer} week {week} has no team paste', source)
                else:
                    if not PASTE_URL.match(link):
                        self.gap('bad-paste-url', f'{trainer} week {week} paste is not a pokepast.es URL: {link}', source)
                    pastes.append({'trainer': trainer, 'week': week, 'url': link, 'source': source})
                note = cell(row, PASTE_COLUMNS['note'])
                if note:
                    paste_notes.append({'trainer': trainer, 'week': week, 'note': note, 'source': self.src('Scrapes', index, PASTE_COLUMNS['note'])})
            pokemon = cell(row, SCRAPE_COLUMNS['pokemon'])
            link = cell(row, SCRAPE_COLUMNS['link'])
            link_cell = tabs.cell_name(index, SCRAPE_COLUMNS['link'])
            link = links.get(link_cell, link).strip()
            if not pokemon and not link:
                current = None
                continue
            if link or current is None:
                current = {'link': link or None, 'rows': [], 'firstRow': index}
                games.append(current)
            current['rows'].append((index, row))
        urls = collections.Counter(p['url'] for p in pastes)
        for paste in pastes:
            if urls[paste['url']] > 1:
                self.gap('duplicate-paste', f"{paste['trainer']} week {paste['week']} shares paste {paste['url']} with another trainer/week", paste['source'])
        self.pastes = pastes
        if paste_notes:
            self.extra['pasteNotes'] = paste_notes
        self.games = games
        self.kill_differences = []
        self.attach_games()
        self.report_kill_differences()

    def attach_games(self):
        stats = []
        for game in self.games:
            first = game['firstRow']
            source = self.src('Scrapes', first, SCRAPE_COLUMNS['link'])
            link = game['link']
            if link is None:
                self.gap('game-without-link', f'Scrapes rows {first + 1} to {game["rows"][-1][0] + 1} form a game with no replay link', source)
            elif not REPLAY_URL.match(link):
                self.gap('bad-replay-url', f'Scrapes game at row {first + 1} has a link that is not a replay URL: {link}', source)
            weeks = collections.Counter()
            candidates = []
            for index, row in game['rows']:
                weeks[number(cell(row, SCRAPE_COLUMNS['week']))] += 1
                candidates.append(self.owner_candidates(cell(row, SCRAPE_COLUMNS['pokemon'])))
            teams = collections.Counter(c[0][1] for c in candidates if len(c) == 1)
            game_teams = {abbreviation for abbreviation, _ in teams.most_common(2)}
            game['owners'] = []
            for (index, row), options in zip(game['rows'], candidates):
                pokemon = cell(row, SCRAPE_COLUMNS['pokemon'])
                chosen = [o for o in options if o[1] in game_teams] or options[:1]
                owner = chosen[0][1] if chosen else None
                game['owners'].append(owner)
                if owner is None:
                    self.gap('scrape-pokemon-unowned', f'Scrapes row {index + 1}: {pokemon} is on no drafted roster', self.src('Scrapes', index, SCRAPE_COLUMNS['pokemon']))
                    continue
                if chosen[0][0] != pokemon:
                    self.gap('scrape-name-resolved', f'Scrapes row {index + 1} names {pokemon}, read as {chosen[0][0]} of {owner}: the sheet dropped the Mega prefix', self.src('Scrapes', index, SCRAPE_COLUMNS['pokemon']))
                if owner not in teams:
                    teams[owner] += 1
                if pokemon not in self.pool_by_name:
                    self.gap('scrape-pokemon-not-in-pool', f'Scrapes row {index + 1}: {pokemon} is not in the pool', self.src('Scrapes', index, SCRAPE_COLUMNS['pokemon']))
                stat = {'replayUrl': link, 'week': number(cell(row, SCRAPE_COLUMNS['week'])), 'pokemon': pokemon, 'nickname': blank_to_none(cell(row, SCRAPE_COLUMNS['nickname'])), 'team': owner}
                for key in ('kills', 'deaths', 'wins', 'losses', 'damageDealt', 'damageTaken', 'hpRecovered', 'hpHealed', 'crits'):
                    stat[key] = number(cell(row, SCRAPE_COLUMNS[key]))
                stat['source'] = self.src('Scrapes', index, SCRAPE_COLUMNS['pokemon'])
                stats.append(stat)
            game['week'] = weeks.most_common(1)[0][0]
            game['teams'] = sorted(game_teams)
            if len(weeks) > 1:
                self.gap('game-week-mixed', f'Scrapes game at row {first + 1} has rows from several weeks: {dict(weeks)}', source)
            if len(game_teams) != 2:
                self.gap('game-team-count', f'Scrapes game at row {first + 1} has mons from {len(game_teams)} rosters: {dict(teams)}', source)
            self.map_game(game, source)
        self.stats = stats

    def report_kill_differences(self):
        if self.kill_differences:
            self.gap('game-kills-mismatch', f'{len(self.kill_differences)} team-games where the Scrapes kill total differs from Results K1/K2 (Results derives kills and deaths from the score, assuming the winner took all 6 and the loser {WIPE_SIZE} minus the winner score; Scrapes counts real kills): ' + '; '.join(d for d, _ in self.kill_differences), self.kill_differences[0][1])

    def owner_candidates(self, pokemon):
        options = []
        for name in (pokemon, MEGA_PREFIX + pokemon):
            owner = self.owner_of.get(name)
            if owner is not None:
                options.append((name, owner))
        return options

    def map_game(self, game, source):
        key = (game['week'], frozenset(game['teams']))
        match = self.match_index.get(key)
        game['match'] = match
        if match is None:
            self.gap('unmapped-game', f'Scrapes game at row {game["firstRow"] + 1} (week {game["week"]}, teams {"/".join(game["teams"])}) matches no Results fixture', source)
            return
        if game['link'] and REPLAY_URL.match(game['link']):
            if match['replays']:
                self.gap('multiple-games-for-match', f'Week {game["week"]} {match["home"]} v {match["away"]} has more than one Scrapes game', source)
            match['replays'].append({'url': game['link'], 'source': source})
        winners = collections.Counter()
        kills = collections.Counter()
        for (_, row), owner in zip(game['rows'], game['owners']):
            winners[owner] += number(cell(row, SCRAPE_COLUMNS['wins'])) or 0
            kills[owner] += number(cell(row, SCRAPE_COLUMNS['kills'])) or 0
        if match['homeScore'] is not None and match['awayScore'] is not None:
            winner = match['home'] if match['homeScore'] > match['awayScore'] else match['away']
            loser = match['away'] if winner == match['home'] else match['home']
            if winners[winner] <= winners[loser]:
                self.gap('game-winner-mismatch', f'Week {game["week"]} {match["home"]} v {match["away"]}: Scrapes wins do not favour the Results winner {winner} ({dict(winners)})', source)
        for side, abbreviation in (('home', match['home']), ('away', match['away'])):
            if match['kills'][side] is not None and kills[abbreviation] != match['kills'][side]:
                self.kill_differences.append((f'Week {game["week"]} {match["home"]} v {match["away"]}: {abbreviation} {kills[abbreviation]} in Scrapes vs {match["kills"][side]} in Results', source))

    def check_matches_have_games(self):
        for match in self.matches:
            if match['replays']:
                continue
            blocks = [g for g in self.games if g['match'] is match]
            if blocks:
                where = ', '.join(f'rows {g["firstRow"] + 1} to {g["rows"][-1][0] + 1}' for g in blocks)
                detail = f'Week {match["week"]} {match["home"]} v {match["away"]} has Scrapes stats ({where}) but no replay link'
            else:
                detail = f'Week {match["week"]} {match["home"]} v {match["away"]} has no Scrapes rows and no link'
            self.gap('missing-replay', detail, match['source'])
        seen = collections.Counter(r['url'] for m in self.matches for r in m['replays'])
        for url, count in seen.items():
            if count > 1:
                self.gap('duplicate-replay', f'{url} is attached to {count} matches')

    def compare_public_to_backend(self):
        self.compare_ok = []
        for tab, first_row in COMPARED_TABS.items():
            left = self.backend.values(tab)
            right = self.public.values(tab)
            differences = []
            total = 0
            for r in range(first_row, len(left)):
                row = left[r]
                other = right[r] if r < len(right) else []
                for c in range(len(row)):
                    a = row[c].strip()
                    b = other[c].strip() if c < len(other) else ''
                    if a == b or self.same_number(a, b):
                        continue
                    total += 1
                    if len(differences) < EXAMPLE_LIMIT:
                        differences.append(f'{tabs.cell_name(r, c)}: backend {a!r} public {b!r}')
            if len(right) != len(left):
                self.gap('public-backend-shape', f'{tab}: backend has {len(left)} rows, public has {len(right)}')
            if total:
                self.gap('public-backend-differ', f'{tab}: {total} cells differ below the header rows, e.g. ' + '; '.join(differences))
            else:
                self.compare_ok.append(tab)

    @staticmethod
    def same_number(a, b):
        try:
            return abs(float(a) - float(b)) <= NUMERIC_TOLERANCE
        except ValueError:
            return False

    def build_extra(self):
        public = self.public.values('Main')
        contributors = []
        for index in range(CONTRIBUTOR_FIRST_ROW, min(CONTRIBUTOR_LAST_ROW, len(public))):
            row = public[index]
            role = cell(row, CONTRIBUTOR_COLUMN - 6)
            name = cell(row, CONTRIBUTOR_COLUMN)
            if role.endswith(':') and name:
                contributors.append({'role': role.rstrip(':').strip(), 'name': name, 'source': self.src('Main', index, CONTRIBUTOR_COLUMN, self.public)})
                if normal_name(name) in self.by_normal_name:
                    self.note_trainer_spelling(name, contributors[-1]['source'])
        if contributors:
            self.extra['contributors'] = contributors
        quote_rows = [(i, cell(public[i], 11)) for i in (42, 45, 48) if cell(public[i], 11)]
        self.extra['mainPageText'] = {
            'detail': 'Public Main: title "hoZer\'s Showdown Throwdown!!!", an introduction paragraph, a link to the ruleset Google Doc, a Contributors box (quotes and the Trouble Double Drafts credit) and an MVP Standings table of 12 mons (one per team is a TODO).',
            'rulesetUrl': self.public.links('Main').get('B5'),
            'creditsUrl': self.public.links('Main').get('L53'),
            'quotes': [{'text': text, 'source': self.src('Main', i, 11, self.public)} for i, text in quote_rows],
            'mvpStandings': self.mvp_standings(public),
        }
        todo = [cell(row, 1) for row in self.backend.values('TODO') if cell(row, 1)]
        self.extra['todoTab'] = {'lines': todo, 'detail': 'Developer TODO list, identical in both books; no rules or season events.'}
        self.extra['absent'] = 'No playoffs, bracket, seeds, trades, free agency, captains, bans or champion text exists in any tab of either book (searched every public tab). Nicknames tab is header-only.'

    def mvp_standings(self, public):
        start = next(i for i, r in enumerate(public) if cell(r, 2) == 'Pokemon' and cell(r, 3) == 'Team')
        rows = []
        for index in range(start + 1, len(public)):
            row = public[index]
            if not cell(row, 2):
                break
            rows.append({
                'pokemon': cell(row, 2), 'team': cell(row, 3), 'gp': number(cell(row, 4)), 'w': number(cell(row, 5)),
                'k': number(cell(row, 7)), 'd': number(cell(row, 8)), 'diff': number(cell(row, 9)),
                'source': self.src('Main', index, 2, self.public),
            })
        return rows

    def finish_gaps(self):
        self.gap('winner-score-meaning', 'Match scores look like surviving mons of the winner (6v6, K/D in Results are per team); homeScore and awayScore are copied as the sheet gives them.')
        self.gap('showdown-name-unavailable', 'Pokedex has no Showdown display-name column, only the sprite id Raw (Showdown); showdownName is null, spriteId holds the Raw (Showdown) value.')
        self.gap('playoffs-absent', 'Neither book has a Playoffs tab or any bracket, seed or champion text; playoffs.teams, bestOf and seeds are null or empty.')

    def document(self):
        matches = []
        for match in self.matches:
            clean = {k: v for k, v in match.items() if k != 'kills'}
            matches.append(clean)
        return {
            'schema': SCHEMA_VERSION, 'slug': SLUG, 'name': NAME, 'weeks': self.weeks,
            'tierRules': self.tier_rules,
            'teams': self.teams,
            'pool': self.pool,
            'draft': {'events': self.draft_events, 'notes': self.draft_notes},
            'rosters': self.rosters,
            'transactions': [],
            'matches': matches,
            'pastes': self.pastes,
            'standings': self.standings,
            'playoffs': {'teams': None, 'bestOf': None, 'seeds': [], 'notes': ['No playoffs data exists in either sheet for this season.', self.rank_note]},
            'sheetGameStats': self.stats,
            'extra': self.extra,
            'gaps': self.gaps,
        }

    def validate(self):
        problems = []
        total = sum(r['slotsPerTeam'] for r in self.tier_rules)
        for roster in self.rosters:
            if len(roster['pokemon']) != total:
                problems.append(f'roster {roster["trainer"]} has {len(roster["pokemon"])}')
        per_week = collections.Counter(m['week'] for m in self.matches)
        for week, count in per_week.items():
            if count != len(self.teams) // 2:
                problems.append(f'week {week} has {count} matches')
        record = collections.defaultdict(lambda: [0, 0])
        for m in self.matches:
            if m['homeScore'] is None or m['awayScore'] is None:
                continue
            if m['homeScore'] == m['awayScore']:
                record[m['home']][1] += 1
                record[m['away']][1] += 1
                continue
            winner, loser = (m['home'], m['away']) if m['homeScore'] > m['awayScore'] else (m['away'], m['home'])
            record[winner][0] += 1
            record[loser][1] += 1
        for s in self.standings:
            if record[s['abbreviation']] != [s['wins'], s['losses']]:
                problems.append(f'standings {s["abbreviation"]}: matches give {record[s["abbreviation"]]}, sheet {[s["wins"], s["losses"]]}')
        urls = [r['url'] for m in self.matches for r in m['replays']]
        if len(urls) != len(set(urls)):
            problems.append('duplicate replay urls')
        names = {e['pokemon'] for e in self.picks} | {s['pokemon'] for s in self.stats}
        missing = sorted(n for n in names if n not in self.pool_by_name)
        if missing:
            problems.append(f'not in pool: {missing}')
        unmapped = [g for g in self.games if g['match'] is None]
        if unmapped:
            problems.append(f'{len(unmapped)} unmapped games')
        no_game = [m for m in self.matches if not m['replays']]
        if no_game:
            problems.append('matches without replay: ' + ', '.join(f'wk{m["week"]} {m["home"]}v{m["away"]}' for m in no_game))
        return problems

    def summary(self, problems):
        by_tier = collections.Counter(p['tier'] for p in self.pool)
        kinds = collections.Counter(g['kind'] for g in self.gaps)
        lines = [
            f'teams {len(self.teams)}; pool {len(self.pool)} {dict(sorted(by_tier.items()))}; picks {len(self.picks)}; passes {len(self.passes)}',
            f'matches {len(self.matches)} over {self.weeks} weeks; replays {sum(len(m["replays"]) for m in self.matches)}; scrape games {len(self.games)}; pastes {len(self.pastes)}; game-stat rows {len(self.stats)}',
            f'tier rules {self.tier_rules}',
            f'public tabs identical to backend: {getattr(self, "compare_ok", [])}',
            f'gaps {len(self.gaps)}: {dict(sorted(kinds.items()))}',
            'validation: ' + ('all checks pass' if not problems else '; '.join(problems)),
        ]
        return '\n'.join(lines)


def main():
    season = Season()
    season.build_teams()
    season.build_pool()
    season.build_draft()
    season.build_rosters()
    season.build_matches()
    season.build_standings()
    season.compare_matches_to_main()
    season.build_scrapes()
    season.check_matches_have_games()
    season.compare_public_to_backend()
    season.build_extra()
    season.finish_gaps()
    problems = season.validate()
    folder = paths.season_dir(SLUG)
    os.makedirs(folder, exist_ok=True)
    with open(os.path.join(folder, OUTPUT_FILE), 'w', encoding='utf-8') as f:
        json.dump(season.document(), f, indent=2, ensure_ascii=False)
        f.write('\n')
    print(season.summary(problems))


if __name__ == '__main__':
    sys.exit(main())
