"""Stage 1 for ZST 2: reads the dumped tabs of the public sheet and its ZSTDB source and writes sheet.json."""
import collections
import json
import os
import re

import paths
import tabs

SLUG = 'zst-2'
SEASON_NAME = 'ZST 2'
PUBLIC = 'sheet'
BACKEND = 'backend-sheet'
SCHEMA_VERSION = 1

TEAM_SIZE = 6
TIERS = ('S', 'A', 'B', 'C')
PASS_SUFFIX = '*'
FIRST_DATA_ROW = 1
FLOAT_TOLERANCE = 1e-6

TEAM_INFO_BLOCKS = ((1, 7), (9, 15))
TEAM_INFO_TRAINER = 1
TEAM_INFO_TEAM = 2
TEAM_INFO_ABBREVIATION = 3
TEAM_INFO_QUOTE = 4
ALL_TEAMS_TRAINER = 6
ALL_TEAMS_ABBREVIATION = 8
ALL_TEAMS_SEASON = 9
ALL_TEAMS_COLOUR = 10
ALL_TEAMS_ROWS = (1, 15)

DRAFT_NUMBER = 0
DRAFT_TIER = 1
DRAFT_POKEMON = 2
DRAFT_TERA = 3
DRAFT_TRAINER = 4
DRAFT_ABBREVIATION = 6
DRAFT_FIRST_OPTION = 9
DRAFT_OPTION_STEP = 2

POKEDEX_COLUMNS = {
    'dex': 'Dex', 'name': 'Pokemon', 'raw': 'Raw (Showdown)', 'tier': 'Tier', 'hp': 'HP', 'atk': 'Atk',
    'def': 'Def', 'spa': 'SpA', 'spd': 'SpD', 'spe': 'Spe', 'type1': 'Type I', 'type2': 'Type II',
    'ability1': 'Ability I', 'ability2': 'Ability II', 'hidden': 'Hidden Ability',
}
BANNED_TIER = 'X'

SCRAPES_POKEMON = 1
SCRAPES_NICKNAME = 2
SCRAPES_KILLS = 3
SCRAPES_DEATHS = 4
SCRAPES_WINS = 5
SCRAPES_LOSSES = 6
SCRAPES_DAMAGE_DEALT = 8
SCRAPES_DAMAGE_TAKEN = 9
SCRAPES_HP_RECOVERED = 11
SCRAPES_HP_HEALED = 12
SCRAPES_CRITS = 13
SCRAPES_WEEK = 14
SCRAPES_LINK = 15
SCRAPES_PASTE_TRAINER = 17
SCRAPES_PASTE_WEEK = 18
SCRAPES_PASTE_URL = 19
REPLAY_URL = re.compile(r'^https://replay\.pokemonshowdown\.com/[A-Za-z0-9-]+$')
PASTE_URL = re.compile(r'^https://pokepast\.es/[0-9a-f]+$')

WEEKS = 7
SCHEDULE_BLOCK_WIDTH = 8
SCHEDULE_FIRST_COLUMN = 1
SCHEDULE_NUMBER_ROW = 1
SCHEDULE_LABEL_ROW = 2
SCHEDULE_DATE_ROW = 4
SCHEDULE_FIRST_MATCH_ROW = 5
SCHEDULE_MATCH_STEP = 3
SCHEDULE_MATCHES_PER_WEEK = 7
SCHEDULE_RIGHT_OFFSET = 4
SCHEDULE_SCORE_OFFSET = 3
SCHEDULE_SCORE_ROW_OFFSET = 2
DATE_TEXT = re.compile(r'^\d{4}-\d{2}-\d{2}')
DATE_LENGTH = 10

RESULTS_WEEK = 0
RESULTS_TRAINER_HOME = 1
RESULTS_ABBREVIATION_HOME = 3
RESULTS_SCORE_HOME = 4
RESULTS_SCORE_AWAY = 5
RESULTS_ABBREVIATION_AWAY = 6
RESULTS_TRAINER_AWAY = 8
RESULTS_KILLS_HOME = 9
RESULTS_KILLS_AWAY = 10
RESULTS_BOARD_ABBREVIATION = 13
RESULTS_BOARD_WINS = 14
RESULTS_BOARD_LOSSES = 15
RESULTS_BOARD_KILLS = 17
RESULTS_BOARD_DEATHS = 18
RESULTS_BOARD_ROWS = (1, 15)

MAIN_DIVISION_NAME_ROW = 5
MAIN_SCORE_ROW = 8
MAIN_DIFF_ROW = 11
MAIN_FIRST_TEAM_ROW = 15
MAIN_TEAM_STEP = 2
MAIN_TEAMS_PER_DIVISION = 7
MAIN_DIVISIONS = (
    {'name': 4, 'score': 10, 'rank': 3, 'abbreviation': 4, 'team': 6, 'wins': 6},
    {'name': 19, 'score': 19, 'rank': 27, 'abbreviation': 26, 'team': 19, 'wins': 19},
)
MAIN_STAT_LOSSES = 1
MAIN_STAT_KILLS = 3
MAIN_STAT_DEATHS = 4

PLAYOFF_BYE = 'Bye'
PLAYOFF_SERIES_ROW = 2
PLAYOFF_GAMES_ROW = 3
PLAYOFF_MAX_GAMES = 3
PLAYOFF_BEST_OF = 3
PLAYOFF_ROUNDS = (
    {'round': 1, 'first': 0, 'stride': 4, 'count': 8, 'left': 1, 'right': 5},
    {'round': 2, 'first': 2, 'stride': 8, 'count': 4, 'left': 9, 'right': 13},
    {'round': 3, 'first': 6, 'stride': 16, 'count': 2, 'left': 17, 'right': 21},
    {'round': 4, 'first': 14, 'stride': 0, 'count': 1, 'left': 25, 'right': 29},
)

TEAM_TAB_FIRST_TEAM = 7
TEAM_TAB_LAST_TEAM = 21
TEAM_TAB_ROSTER_ROW = 12
TEAM_TAB_ROSTER_STEP = 11
TEAM_TAB_ROSTER_ROWS = 5
TEAM_TAB_LEFT_NAME = 4
TEAM_TAB_LEFT_TIER = 9
TEAM_TAB_RIGHT_NAME = 12
TEAM_TAB_RIGHT_TIER = 11
TEAM_TAB_RIP_ROW = 71
TEAM_TAB_RIP_ROWS = 10
TEAM_TAB_BY_ROW = 5
TEAM_TAB_BY_COLUMN = 7
TEAM_TAB_BY_PREFIX = 'By:'

DRAFT_DISPLAY_LAST_PICK_NOTE = 'Pick numbers run 1 to the last row with data; the table is padded to row 1001 with numbered empty rows.'


def whole(text):
    value = number(text)
    return None if value is None else int(round(value))


def number(text):
    try:
        return float(text)
    except (TypeError, ValueError):
        return None


def clean(text):
    return text.strip() if text else ''


def text_or_none(text):
    return clean(text) or None


def cell(rows, row, column):
    if row < len(rows) and column < len(rows[row]):
        return rows[row][column]
    return ''


def close(left, right):
    left_number = number(left)
    right_number = number(right)
    if left_number is not None and right_number is not None:
        return abs(left_number - right_number) <= FLOAT_TOLERANCE
    return clean(left) == clean(right)


def key_of(name):
    return clean(name).casefold()


class Extractor:
    def __init__(self):
        self.public = tabs.Book(SLUG, PUBLIC)
        self.backend = tabs.Book(SLUG, BACKEND)
        self.gaps = []
        self.teams = []
        self.by_abbreviation = {}
        self.by_trainer = {}
        self.by_team_name = {}
        self.spellings = collections.defaultdict(set)
        self.pool = {}
        self.pool_rows = {}
        self.extra = {}

    def gap(self, kind, detail, source=None):
        entry = {'kind': kind, 'detail': detail}
        if source is not None:
            entry['source'] = source
        self.gaps.append(entry)

    def trainer_abbreviation(self, name):
        team = self.by_trainer.get(key_of(name))
        return team['abbreviation'] if team else None

    def see(self, name):
        text = clean(name)
        if text and key_of(text) in self.by_trainer:
            self.spellings[key_of(text)].add(text)

    def read_teams(self):
        rows = self.backend.values('Team Info')
        for first, last in TEAM_INFO_BLOCKS:
            for index in range(first, last + 1):
                team = {
                    'trainer': clean(cell(rows, index, TEAM_INFO_TRAINER)),
                    'team': clean(cell(rows, index, TEAM_INFO_TEAM)),
                    'abbreviation': clean(cell(rows, index, TEAM_INFO_ABBREVIATION)),
                    'colour': None,
                    'quote': text_or_none(cell(rows, index, TEAM_INFO_QUOTE)),
                    'otherNames': [],
                    'source': self.backend.source('Team Info', index, TEAM_INFO_TRAINER),
                }
                self.teams.append(team)
                self.by_abbreviation[team['abbreviation']] = team
                self.by_trainer[key_of(team['trainer'])] = team
                self.by_team_name[team['team']] = team
        listed = [row for row in range(ALL_TEAMS_ROWS[0], ALL_TEAMS_ROWS[1] + 1)]
        colours = 0
        for team, index in zip(self.teams, listed):
            trainer = clean(cell(rows, index, ALL_TEAMS_TRAINER))
            abbreviation = clean(cell(rows, index, ALL_TEAMS_ABBREVIATION))
            if trainer != team['trainer'] or abbreviation != team['abbreviation']:
                self.gap('team-info-mismatch', f"All_Teams row {index + 1} lists {trainer}/{abbreviation}, team blocks list {team['trainer']}/{team['abbreviation']}", self.backend.source('Team Info', index, ALL_TEAMS_TRAINER))
            colour = clean(cell(rows, index, ALL_TEAMS_COLOUR))
            if colour:
                team['colour'] = colour
                colours += 1
        self.gap('missing-colour', f"Team Info All_Teams 'Color Hex' column is empty for {len(self.teams) - colours} of {len(self.teams)} teams; colour is null")
        self.gap('team-info-columns', "Team Info All_Teams puts each team's quote under the 'Season' header; its 'Season' and 'Quote' columns hold no season or second quote. Quotes are taken from the two team blocks and keep their surrounding double quote characters", self.backend.source('Team Info', 0, ALL_TEAMS_SEASON))
        public_rows = self.public.values('Team Info')
        if public_rows != rows:
            self.gap('sheet-backend-difference', 'Public Team Info differs from the backend Team Info')
        for team in self.teams:
            self.see(team['trainer'])
        return rows

    def read_pool(self):
        rows = self.backend.values('Pokedex')
        header = {name: index for index, name in enumerate(rows[0])}
        columns = {key: header[name] for key, name in POKEDEX_COLUMNS.items()}
        self.pokedex_columns = columns
        banned = []
        tier_counts = collections.Counter()
        for index in range(FIRST_DATA_ROW, len(rows)):
            tier = clean(cell(rows, index, columns['tier']))
            tier_counts[tier] += 1
            name = clean(cell(rows, index, columns['name']))
            if tier == BANNED_TIER:
                banned.append({'name': name, 'source': self.backend.source('Pokedex', index, columns['name'])})
            if tier not in TIERS:
                continue
            abilities = [clean(cell(rows, index, columns[key])) for key in ('ability1', 'ability2', 'hidden')]
            entry = {
                'name': name,
                'tier': tier,
                'dex': whole(cell(rows, index, columns['dex'])),
                'showdownName': None,
                'spriteId': text_or_none(cell(rows, index, columns['raw'])),
                'type1': text_or_none(cell(rows, index, columns['type1'])),
                'type2': text_or_none(cell(rows, index, columns['type2'])),
                'hp': whole(cell(rows, index, columns['hp'])),
                'atk': whole(cell(rows, index, columns['atk'])),
                'def': whole(cell(rows, index, columns['def'])),
                'spa': whole(cell(rows, index, columns['spa'])),
                'spd': whole(cell(rows, index, columns['spd'])),
                'spe': whole(cell(rows, index, columns['spe'])),
                'abilities': [ability for ability in abilities if ability],
                'source': self.backend.source('Pokedex', index, columns['name']),
            }
            self.pool[name] = entry
            self.pool_rows[name] = index
        self.extra['bannedTier'] = {
            'tier': BANNED_TIER,
            'note': "Pokedex tier X holds the legendaries and megas the league banned; every other mon not in S, A, B or C has tier Z (not in the draft)",
            'pokemon': banned,
            'tierCounts': dict(tier_counts),
        }
        self.gap('pool-names', "The Pokedex has no cased Showdown name column: showdownName is null for every mon and spriteId is the 'Raw (Showdown)' id")
        self.compare_pokedex(rows)
        self.compare_tier_list()

    def compare_pokedex(self, rows):
        public = self.public.values('Pokedex')
        differences = 0
        first = None
        for index in range(FIRST_DATA_ROW, max(len(rows), len(public))):
            width = max(len(rows[index]) if index < len(rows) else 0, len(public[index]) if index < len(public) else 0)
            for column in range(width):
                if not close(cell(rows, index, column), cell(public, index, column)):
                    differences += 1
                    first = first or tabs.cell_name(index, column)
        if differences:
            self.gap('sheet-backend-difference', f'Public Pokedex differs from the backend Pokedex in {differences} cells (first {first})')

    def compare_tier_list(self):
        rows = self.public.values('Tier List')
        header = {name: index for index, name in enumerate(rows[0]) if name}
        self.tier_list = {}
        for tier in TIERS:
            names = {}
            for index in range(FIRST_DATA_ROW, len(rows)):
                name = clean(cell(rows, index, header[f'{tier} Tiers']))
                if name:
                    names[name] = clean(cell(rows, index, header[f'{tier} Drafted?']))
            self.tier_list[tier] = names
            pool_names = {name for name, entry in self.pool.items() if entry['tier'] == tier}
            if set(names) != pool_names:
                self.gap('sheet-backend-difference', f'Public Tier List {tier} column differs from the Pokedex tier {tier}: only in Tier List {sorted(set(names) - pool_names)}, only in Pokedex {sorted(pool_names - set(names))}')
        banned = {clean(cell(rows, index, header['Banned'])) for index in range(FIRST_DATA_ROW, len(rows))} - {''}
        listed = {entry['name'] for entry in self.extra['bannedTier']['pokemon']}
        if banned != listed:
            self.gap('sheet-backend-difference', f'Public Tier List Banned column differs from Pokedex tier X: only in Tier List {sorted(banned - listed)}, only in Pokedex {sorted(listed - banned)}')

    def read_draft(self):
        rows = self.backend.values('Draft')
        public = self.public.values('Draft')
        if public != rows:
            self.gap('sheet-backend-difference', 'Public Draft differs from the backend Draft')
        last = max(index for index, row in enumerate(rows) if index and any(clean(value) for value in row[DRAFT_TIER:]))
        events = []
        for index in range(FIRST_DATA_ROW, last + 1):
            row = rows[index]
            tier_text = clean(row[DRAFT_TIER])
            passed = tier_text.endswith(PASS_SUFFIX) or not clean(row[DRAFT_POKEMON])
            tier = tier_text.rstrip(PASS_SUFFIX)
            offered = []
            for column in range(DRAFT_FIRST_OPTION, len(row) - 1, DRAFT_OPTION_STEP):
                if clean(row[column]):
                    offered.append({'name': clean(row[column]), 'teraType': text_or_none(row[column + 1])})
            trainer = clean(row[DRAFT_TRAINER])
            self.see(trainer)
            expected = self.trainer_abbreviation(trainer)
            if expected != clean(row[DRAFT_ABBREVIATION]):
                self.gap('draft-team-mismatch', f"Draft pick {row[DRAFT_NUMBER]}: trainer {trainer} has abbreviation {clean(row[DRAFT_ABBREVIATION])}, Team Info says {expected}", self.backend.source('Draft', index, DRAFT_ABBREVIATION))
            source = self.backend.source('Draft', index, DRAFT_NUMBER)
            if passed:
                events.append({'kind': 'pass', 'number': whole(row[DRAFT_NUMBER]), 'trainer': trainer, 'tier': tier, 'offered': offered, 'source': source})
                continue
            tera = text_or_none(row[DRAFT_TERA])
            pick = clean(row[DRAFT_POKEMON])
            if tier == 'C' and tera is None:
                self.gap('missing-tera', f"Draft pick {row[DRAFT_NUMBER]} ({pick}, {trainer}) is a C tier pick with no Tera type, and its option has none either", self.backend.source('Draft', index, DRAFT_TERA))
            events.append({'kind': 'pick', 'number': whole(row[DRAFT_NUMBER]), 'trainer': trainer, 'tier': tier, 'pokemon': pick, 'teraType': tera, 'offered': offered, 'source': source})
        self.events = events
        self.read_tier_rules()
        self.draft_last_row = last + 1

    def read_tier_rules(self):
        per_team = collections.defaultdict(collections.Counter)
        offers = collections.defaultdict(collections.Counter)
        for event in self.events:
            offers[event['tier']][len(event['offered'])] += 1
            if event['kind'] == 'pick':
                per_team[event['trainer']][event['tier']] += 1
        self.tier_rules = []
        for tier in TIERS:
            slots = collections.Counter(counts[tier] for counts in per_team.values())
            common_slots = slots.most_common(1)[0][0]
            common_options = offers[tier].most_common(1)[0][0]
            self.tier_rules.append({'tier': tier, 'slotsPerTeam': common_slots, 'optionsOffered': common_options})
            if len(slots) > 1:
                self.gap('tier-rule-exception', f'Tier {tier} slot counts per team vary: {dict(slots)}')
            for count, rows in offers[tier].items():
                if count != common_options:
                    for event in self.events:
                        if event['tier'] == tier and len(event['offered']) == count:
                            self.gap('options-count-exception', f"Draft pick {event['number']} ({event['kind']}, tier {tier}) shows {count} options where the tier normally shows {common_options}", event['source'])

    def read_rosters(self):
        picks = collections.defaultdict(list)
        self.roster_of = {}
        for event in self.events:
            if event['kind'] != 'pick':
                continue
            picks[key_of(event['trainer'])].append({'name': event['pokemon'], 'tier': event['tier'], 'teraType': event['teraType']})
            team = self.by_trainer[key_of(event['trainer'])]
            if event['pokemon'] in self.roster_of:
                self.gap('duplicate-pick', f"{event['pokemon']} is drafted twice", event['source'])
            self.roster_of[event['pokemon']] = team['abbreviation']
        self.rosters = []
        expected = {rule['tier']: rule['slotsPerTeam'] for rule in self.tier_rules}
        self.roster_problems = []
        for team in self.teams:
            roster = picks[key_of(team['trainer'])]
            counts = collections.Counter(pick['tier'] for pick in roster)
            if dict(counts) != expected:
                self.roster_problems.append(team['abbreviation'])
                self.gap('incomplete-roster', f"{team['abbreviation']} drafted {dict(counts)}, tier rules expect {expected}")
            self.rosters.append({'trainer': team['trainer'], 'pokemon': roster})
        pool_missing = {event['pokemon'] for event in self.events if event['kind'] == 'pick'} - set(self.pool)
        offered_missing = {offer['name'] for event in self.events for offer in event['offered']} - set(self.pool)
        for name in sorted(pool_missing | offered_missing):
            role = 'drafted' if name in pool_missing else 'offered as a draft option'
            self.gap('not-in-pool', f'{name} is {role} but has no S/A/B/C tier in the Pokedex')

    def read_team_tabs(self):
        self.extra['currentRosters'] = []
        transactions = []
        for tab in self.public.tabs()[TEAM_TAB_FIRST_TEAM:TEAM_TAB_LAST_TEAM]:
            rows = self.public.values(tab)
            team = self.by_abbreviation[tab]
            by_text = clean(cell(rows, TEAM_TAB_BY_ROW, TEAM_TAB_BY_COLUMN))
            trainer = clean(by_text[len(TEAM_TAB_BY_PREFIX):]) if by_text.startswith(TEAM_TAB_BY_PREFIX) else by_text
            self.see(trainer)
            if key_of(trainer) != key_of(team['trainer']):
                self.gap('team-tab-mismatch', f'Tab {tab} says it is by {trainer}, Team Info says {team["trainer"]}', self.public.source(tab, TEAM_TAB_BY_ROW, TEAM_TAB_BY_COLUMN))
            current = []
            for slot in range(TEAM_TAB_ROSTER_ROWS):
                row = TEAM_TAB_ROSTER_ROW + TEAM_TAB_ROSTER_STEP * slot
                for name_column, tier_column in ((TEAM_TAB_LEFT_NAME, TEAM_TAB_LEFT_TIER), (TEAM_TAB_RIGHT_NAME, TEAM_TAB_RIGHT_TIER)):
                    name = clean(cell(rows, row, name_column))
                    if name:
                        current.append({'name': name, 'tier': clean(cell(rows, row, tier_column)), 'source': self.public.source(tab, row, name_column)})
            ripped = []
            for slot in range(TEAM_TAB_RIP_ROWS):
                row = TEAM_TAB_RIP_ROW + TEAM_TAB_ROSTER_STEP * slot
                name = clean(cell(rows, row, TEAM_TAB_LEFT_NAME))
                if name:
                    ripped.append({'name': name, 'tier': clean(cell(rows, row, TEAM_TAB_LEFT_TIER)), 'source': self.public.source(tab, row, TEAM_TAB_LEFT_NAME)})
            self.extra['currentRosters'].append({'abbreviation': tab, 'pokemon': current, 'ripZone': ripped})
            drafted = {pick['name'] for roster in self.rosters if key_of(roster['trainer']) == key_of(team['trainer']) for pick in roster['pokemon']}
            shown = {mon['name'] for mon in current}
            added = [mon for mon in current if mon['name'] not in drafted]
            dropped = [name for name in sorted(drafted - shown)]
            rip_names = [mon['name'] for mon in ripped]
            if len(shown) != len(drafted):
                self.gap('team-tab-roster-size', f'Tab {tab} shows {len(shown)} mons, the draft gave {len(drafted)}')
            if sorted(dropped) != sorted(rip_names):
                self.gap('rip-zone-mismatch', f'Tab {tab}: mons drafted but not shown {dropped}, Rip Zone lists {rip_names}')
            for mon in added:
                paired = [name for name in dropped if self.pool.get(name, {}).get('tier') == mon['tier']]
                if len(added) == 1 and len(dropped) == 1:
                    paired = dropped
                dropped_name = paired[0] if len(paired) == 1 else None
                transactions.append({
                    'kind': 'replacement',
                    'week': None,
                    'detail': f"{tab}: {dropped_name} (Rip Zone, tier {self.pool.get(dropped_name, {}).get('tier')}) is replaced on the team tab by {mon['name']} (tier {mon['tier']}); no week, reason or date is recorded",
                    'dropped': dropped_name,
                    'added': mon['name'],
                    'addedTier': mon['tier'],
                    'abbreviation': tab,
                    'source': mon['source'],
                })
            for entry in added:
                if entry['name'] not in self.pool:
                    self.gap('not-in-pool', f"{entry['name']} (team tab {tab} replacement) is not in the S/A/B/C pool")
        self.transactions = transactions
        self.gap('replacements-undated', f"{len(transactions)} team tabs show a mon in their Rip Zone replaced by a mon that is not in the Draft tab. The sheets record no week or reason; Pokedex 'Current Team' and Scrapes still show only the drafted mons, and the replacement mons have no scraped games")

    def read_schedule(self):
        rows = self.public.values('Schedule')
        weeks = []
        expected = set()
        for week in range(1, WEEKS + 1):
            base = SCHEDULE_FIRST_COLUMN + SCHEDULE_BLOCK_WIDTH * (week - 1)
            dates = []
            for column in range(base, base + SCHEDULE_BLOCK_WIDTH):
                text = clean(cell(rows, SCHEDULE_DATE_ROW, column))
                if DATE_TEXT.match(text):
                    dates.append(text[:DATE_LENGTH])
                expected.add((SCHEDULE_DATE_ROW, column))
            expected.add((SCHEDULE_NUMBER_ROW, base + 1))
            expected.add((SCHEDULE_LABEL_ROW, base + 1))
            matches = []
            for slot in range(SCHEDULE_MATCHES_PER_WEEK):
                row = SCHEDULE_FIRST_MATCH_ROW + SCHEDULE_MATCH_STEP * slot
                left = clean(cell(rows, row, base))
                right = clean(cell(rows, row, base + SCHEDULE_RIGHT_OFFSET))
                score_row = row + SCHEDULE_SCORE_ROW_OFFSET
                left_score = whole(cell(rows, score_row, base + SCHEDULE_SCORE_OFFSET))
                right_score = whole(cell(rows, score_row, base + SCHEDULE_RIGHT_OFFSET))
                for position in ((row, base), (row, base + SCHEDULE_RIGHT_OFFSET), (row + 1, base + SCHEDULE_SCORE_OFFSET), (score_row, base + SCHEDULE_SCORE_OFFSET), (score_row, base + SCHEDULE_RIGHT_OFFSET)):
                    expected.add(position)
                self.see(left)
                self.see(right)
                matches.append({'home': self.trainer_abbreviation(left), 'away': self.trainer_abbreviation(right), 'homeScore': left_score, 'awayScore': right_score, 'source': self.public.source('Schedule', row, base)})
            weeks.append({'week': week, 'start': dates[0] if dates else None, 'end': dates[1] if len(dates) > 1 else None, 'matches': matches})
        for index, row in enumerate(rows):
            for column, value in enumerate(row):
                if clean(value) and (index, column) not in expected:
                    self.gap('stray-cell', f"Schedule {tabs.cell_name(index, column)} holds {clean(value)!r} outside the schedule layout; ignored", self.public.source('Schedule', index, column))
        self.schedule = weeks
        self.extra['weekDates'] = [{'week': entry['week'], 'start': entry['start'], 'end': entry['end']} for entry in weeks]
        for entry in weeks:
            if not entry['start'] or not entry['end']:
                self.gap('missing-week-dates', f"Schedule week {entry['week']} has no start and end date")

    def read_results(self):
        rows = self.public.values('Results')
        matches = []
        kills = []
        for index in range(FIRST_DATA_ROW, len(rows)):
            row = rows[index]
            if not clean(cell(rows, index, RESULTS_WEEK)):
                continue
            home = clean(row[RESULTS_ABBREVIATION_HOME])
            away = clean(row[RESULTS_ABBREVIATION_AWAY])
            for trainer, abbreviation in ((row[RESULTS_TRAINER_HOME], home), (row[RESULTS_TRAINER_AWAY], away)):
                self.see(trainer)
                if self.trainer_abbreviation(trainer) != abbreviation:
                    self.gap('results-team-mismatch', f'Results row {index + 1}: {clean(trainer)} is listed with {abbreviation}', self.public.source('Results', index, RESULTS_TRAINER_HOME))
            source = self.public.source('Results', index, RESULTS_WEEK)
            matches.append({
                'stage': 'regular', 'week': whole(row[RESULTS_WEEK]), 'home': home, 'away': away,
                'homeScore': whole(row[RESULTS_SCORE_HOME]), 'awayScore': whole(row[RESULTS_SCORE_AWAY]),
                'replays': [], 'source': source,
            })
            kills.append({'homeKills': whole(row[RESULTS_KILLS_HOME]), 'awayKills': whole(row[RESULTS_KILLS_AWAY])})
        self.regular = matches
        self.regular_kills = kills
        self.extra['matchKills'] = [
            {'week': match['week'], 'home': match['home'], 'away': match['away'], 'homeKills': kill['homeKills'], 'awayKills': kill['awayKills'], 'source': match['source']}
            for match, kill in zip(matches, kills)
        ]
        self.compare_schedule()
        self.compare_backend_results()

    def compare_schedule(self):
        by_week = collections.defaultdict(list)
        for match in self.regular:
            by_week[match['week']].append(match)
        for entry in self.schedule:
            results = {(match['home'], match['away']): match for match in by_week[entry['week']]}
            if len(results) != len(entry['matches']):
                self.gap('schedule-results-mismatch', f"Week {entry['week']}: Schedule has {len(entry['matches'])} matches, Results has {len(results)}")
            for item in entry['matches']:
                match = results.get((item['home'], item['away']))
                if match is None:
                    self.gap('schedule-results-mismatch', f"Week {entry['week']}: Schedule match {item['home']} v {item['away']} is not in Results", item['source'])
                elif (match['homeScore'], match['awayScore']) != (item['homeScore'], item['awayScore']):
                    self.gap('schedule-results-mismatch', f"Week {entry['week']} {item['home']} v {item['away']}: Schedule score {item['homeScore']}-{item['awayScore']}, Results {match['homeScore']}-{match['awayScore']}", item['source'])

    def compare_backend_results(self):
        rows = self.backend.values('Results')
        pairs = collections.Counter()
        for index in range(FIRST_DATA_ROW, len(rows)):
            if clean(cell(rows, index, 0)):
                pairs[(whole(rows[index][0]), clean(rows[index][2]), clean(rows[index][5]))] += 1
        played = collections.Counter((match['week'], match['home'], match['away']) for match in self.regular)
        scored = sum(1 for index in range(FIRST_DATA_ROW, len(rows)) if clean(cell(rows, index, 3)))
        self.gap('sheet-backend-difference', f"Backend Results holds {sum(pairs.values())} rows with {scored} scores and pairs {sum((pairs & played).values())} of the {len(self.regular)} played matches the same way: it is an older, unplayed schedule. Public Results and Schedule are used")

    def read_standings(self):
        rows = self.public.values('Main')
        self.divisions = []
        standings = []
        for division_index, layout in enumerate(MAIN_DIVISIONS):
            name = clean(cell(rows, MAIN_DIVISION_NAME_ROW, layout['name']))
            members = []
            for slot in range(MAIN_TEAMS_PER_DIVISION):
                row = MAIN_FIRST_TEAM_ROW + MAIN_TEAM_STEP * slot
                team_name = clean(cell(rows, row, layout['team']))
                listed = clean(cell(rows, row, layout['abbreviation']))
                team = self.by_team_name.get(team_name)
                if team is None:
                    self.gap('main-team-unknown', f'Main {tabs.cell_name(row, layout["team"])} names {team_name!r}, not a Team Info team', self.public.source('Main', row, layout['team']))
                    continue
                if team['abbreviation'] != listed:
                    self.gap('main-abbreviation-mismatch', f"Main lists team {team_name!r} with abbreviation {listed} but Team Info and Results give {team['abbreviation']}; the team name and its stats row agree with Results, so {team['abbreviation']} is used", self.public.source('Main', row, layout['abbreviation']))
                stats = row + 1
                first = layout['wins']
                standings.append({
                    'abbreviation': team['abbreviation'],
                    'wins': whole(cell(rows, stats, first)),
                    'losses': whole(cell(rows, stats, first + MAIN_STAT_LOSSES)),
                    'kills': whole(cell(rows, stats, first + MAIN_STAT_KILLS)),
                    'deaths': whole(cell(rows, stats, first + MAIN_STAT_DEATHS)),
                    'diff': whole(cell(rows, stats, first + MAIN_STAT_KILLS)) - whole(cell(rows, stats, first + MAIN_STAT_DEATHS)),
                    'rank': whole(cell(rows, row, layout['rank'])),
                    'source': self.public.source('Main', row, layout['team']),
                    'division': division_index,
                })
                members.append(team['abbreviation'])
            self.divisions.append({
                'name': name, 'teams': members,
                'wins': whole(cell(rows, MAIN_SCORE_ROW, layout['score'])),
                'killDiff': whole(cell(rows, MAIN_DIFF_ROW, layout['score'])),
                'source': self.public.source('Main', MAIN_DIVISION_NAME_ROW, layout['name']),
            })
        self.standings = standings

    def read_playoffs(self):
        rows = self.public.values('Playoffs')
        series = {}
        for layout in PLAYOFF_ROUNDS:
            for slot in range(layout['count']):
                row = layout['first'] + layout['stride'] * slot
                left_name = clean(cell(rows, row, layout['left']))
                right_name = clean(cell(rows, row, layout['right']))
                if not left_name and not right_name:
                    continue
                for name in (left_name, right_name):
                    self.see(name)
                series_row = row + PLAYOFF_SERIES_ROW
                series_left = cell(rows, series_row, layout['right'] - 1)
                series_right = cell(rows, series_row, layout['right'])
                games = []
                for game in range(PLAYOFF_MAX_GAMES):
                    column = layout['left'] + 1 + 2 * game
                    left_score = number(cell(rows, row + PLAYOFF_GAMES_ROW, column))
                    right_score = number(cell(rows, row + PLAYOFF_GAMES_ROW, column + 1))
                    if left_score is not None and right_score is not None:
                        games.append({'game': game + 1, 'homeScore': int(left_score), 'awayScore': int(right_score), 'source': self.public.source('Playoffs', row + PLAYOFF_GAMES_ROW, column)})
                series[(layout['round'], slot + 1)] = {
                    'round': layout['round'], 'slot': slot + 1,
                    'home': self.trainer_abbreviation(left_name), 'away': self.trainer_abbreviation(right_name),
                    'homeTrainer': left_name, 'awayTrainer': right_name,
                    'bye': right_name == PLAYOFF_BYE,
                    'seriesText': [clean(series_left), clean(series_right)],
                    'games': games,
                    'source': self.public.source('Playoffs', row, layout['left']),
                    'seriesSource': self.public.source('Playoffs', series_row, layout['right'] - 1),
                }
        self.series = series
        self.resolve_series()

    def resolve_series(self):
        for key, entry in sorted(self.series.items()):
            home_text, away_text = entry['seriesText']
            entry['homeWins'] = whole(home_text)
            entry['awayWins'] = whole(away_text)
            tally_home = sum(1 for game in entry['games'] if game['homeScore'] > game['awayScore'])
            tally_away = sum(1 for game in entry['games'] if game['awayScore'] > game['homeScore'])
            if entry['bye']:
                entry['outcome'] = 'bye'
                entry['winner'] = entry['home']
                entry['away'] = None
                continue
            if entry['homeWins'] is None or entry['awayWins'] is None:
                entry['outcome'] = home_text or away_text
                round_number, slot = key
                nxt = self.series.get((round_number + 1, (slot + 1) // 2))
                advanced = {nxt['home'], nxt['away']} & {entry['home'], entry['away']} if nxt else set()
                entry['winner'] = next(iter(advanced)) if len(advanced) == 1 else None
                self.gap('playoff-series-no-score', f"Playoff round {round_number} slot {slot} {entry['home']} v {entry['away']} shows {entry['outcome']!r} instead of a score and has no game scores; the winner ({entry['winner']}) is the team that appears in the next round, and the sheet does not say which team forfeited or was disqualified", entry['seriesSource'])
                continue
            entry['outcome'] = 'played'
            entry['winner'] = entry['home'] if entry['homeWins'] > entry['awayWins'] else entry['away']
            if entry['games']:
                if (tally_home, tally_away) != (entry['homeWins'], entry['awayWins']):
                    self.gap('playoff-series-mismatch', f"Playoff round {entry['round']} slot {entry['slot']}: series {entry['homeWins']}-{entry['awayWins']} but game scores give {tally_home}-{tally_away}", entry['seriesSource'])
            else:
                self.gap('playoff-games-missing', f"Playoff round {entry['round']} slot {entry['slot']} ({entry['home']} v {entry['away']}) shows the series score {entry['homeWins']}-{entry['awayWins']} but no game scores; {entry['homeWins'] + entry['awayWins']} games were played and their order and scores are unknown, so no game matches are emitted for it", entry['seriesSource'])
        for key, entry in self.series.items():
            if entry['outcome'] == 'bye':
                continue
            round_number, slot = key
            nxt = self.series.get((round_number + 1, (slot + 1) // 2))
            if nxt:
                if entry['winner'] not in (nxt['home'], nxt['away']):
                    self.gap('playoff-bracket-mismatch', f"Round {round_number} slot {slot} winner {entry['winner']} is not in the round {round_number + 1} series {nxt['home']} v {nxt['away']}", entry['source'])

    def build_playoffs(self):
        self.playoff_matches = []
        for key, entry in sorted(self.series.items()):
            for game in entry['games']:
                self.playoff_matches.append({
                    'stage': 'playoff', 'round': entry['round'], 'roundName': None, 'slot': entry['slot'], 'game': game['game'],
                    'home': entry['home'], 'away': entry['away'], 'homeScore': game['homeScore'], 'awayScore': game['awayScore'],
                    'replays': [], 'source': game['source'],
                })
        seeds = []
        by_division = {}
        for division_index, division in enumerate(self.divisions):
            ranked = sorted((item for item in self.standings if item['division'] == division_index), key=lambda item: item['rank'])
            for seed, item in enumerate(ranked, start=1):
                seeds.append({'seed': seed, 'abbreviation': item['abbreviation'], 'division': division['name']})
            by_division[division['name']] = [item['abbreviation'] for item in ranked]
        final = self.series.get((PLAYOFF_ROUNDS[-1]['round'], 1))
        self.champion = final['winner'] if final else None
        round_one = [entry for key, entry in sorted(self.series.items()) if entry['round'] == 1]
        byes = [entry['home'] for entry in round_one if entry['bye']]
        self.playoffs = {
            'teams': len(self.teams),
            'bestOf': PLAYOFF_BEST_OF,
            'seeds': seeds,
            'champion': self.champion,
            'series': [self.series_entry(entry) for key, entry in sorted(self.series.items())],
            'notes': [
                'The Playoffs tab shows no seed numbers and no round names. Seeds here are each team\'s rank within its division on Main, which matches the bracket: seed 1 of each division has a bye, then 2 v 7, 3 v 6, 4 v 5 inside the division.',
                f'All {len(self.teams)} teams qualified; round 1 has {len(round_one)} bracket slots of which byes: {byes}. Round 2 and 3 pair winners down the bracket; round 4 is the final between the two divisions\' survivors.',
                'Games are scored like the regular season: each side\'s number is the mons it had left, the loser always shows 0. A series is first to 2 wins. Left name is home and right name is away.',
                'Round 1 Jihoonaah v CAMKART100 shows DQ and MonkeyRanger v Be. De shows CD in the series score cell, with no games.',
                f'The final shows the series score only (no game scores). Champion as the bracket shows it: {self.champion}.',
            ],
            'divisionSeeds': by_division,
        }

    def series_entry(self, entry):
        return {
            'round': entry['round'], 'slot': entry['slot'], 'home': entry['home'], 'away': entry['away'],
            'homeTrainer': entry['homeTrainer'], 'awayTrainer': entry['awayTrainer'],
            'outcome': entry['outcome'], 'homeWins': entry['homeWins'], 'awayWins': entry['awayWins'],
            'winner': entry['winner'], 'games': len(entry['games']), 'source': entry['source'],
        }

    def read_scrapes(self):
        rows = self.backend.values('Scrapes')
        public = self.public.values('Scrapes')
        differing = sum(1 for index in range(FIRST_DATA_ROW, max(len(rows), len(public))) for column in range(20) if not close(cell(rows, index, column), cell(public, index, column)))
        if differing:
            self.gap('sheet-backend-difference', f'Public Scrapes differs from the backend Scrapes in {differing} cells')
        links = self.backend.links('Scrapes')
        starts = [index for index in range(FIRST_DATA_ROW, len(rows)) if clean(cell(rows, index, SCRAPES_LINK))]
        last = max(index for index in range(FIRST_DATA_ROW, len(rows)) if clean(cell(rows, index, SCRAPES_POKEMON)))
        first_mon = min(index for index in range(FIRST_DATA_ROW, len(rows)) if clean(cell(rows, index, SCRAPES_POKEMON)))
        if first_mon < starts[0]:
            self.gap('game-without-link', f'Scrapes rows {first_mon + 1} to {starts[0]} hold mons before the first replay link')
        self.games = []
        for number_, (begin, end) in enumerate(zip(starts, starts[1:] + [last + 1])):
            url = clean(rows[begin][SCRAPES_LINK])
            source = self.backend.source('Scrapes', begin, SCRAPES_LINK)
            if not REPLAY_URL.match(url):
                self.gap('bad-replay-link', f'Scrapes {source["cell"]} is not a replay URL: {url!r}', source)
            if tabs.cell_name(begin, SCRAPES_LINK) not in links:
                self.gap('link-not-hyperlinked', f'Scrapes {source["cell"]} holds the replay URL as plain text, not a hyperlink; the text is used', source)
            stats = []
            for index in range(begin, end):
                row = rows[index]
                if not clean(row[SCRAPES_POKEMON]):
                    continue
                stats.append({
                    'replayUrl': url, 'week': whole(row[SCRAPES_WEEK]), 'pokemon': clean(row[SCRAPES_POKEMON]),
                    'nickname': text_or_none(row[SCRAPES_NICKNAME]),
                    'kills': whole(row[SCRAPES_KILLS]), 'deaths': whole(row[SCRAPES_DEATHS]),
                    'wins': whole(row[SCRAPES_WINS]), 'losses': whole(row[SCRAPES_LOSSES]),
                    'damageDealt': whole(row[SCRAPES_DAMAGE_DEALT]), 'damageTaken': whole(row[SCRAPES_DAMAGE_TAKEN]),
                    'hpRecovered': whole(row[SCRAPES_HP_RECOVERED]), 'hpHealed': whole(row[SCRAPES_HP_HEALED]),
                    'crits': whole(row[SCRAPES_CRITS]), 'source': self.backend.source('Scrapes', index, SCRAPES_POKEMON),
                })
            self.games.append({'url': url, 'source': source, 'stats': stats, 'week': stats[0]['week'] if stats else None})
        self.sheet_game_stats = [stat for game in self.games for stat in game['stats']]
        for stat in self.sheet_game_stats:
            if stat['pokemon'] not in self.pool:
                self.gap('not-in-pool', f"{stat['pokemon']} in game stats is not in the S/A/B/C pool", stat['source'])
        self.read_pastes(rows)

    def read_pastes(self, rows):
        links = self.backend.links('Scrapes')
        self.pastes = []
        seen = collections.defaultdict(set)
        for index in range(FIRST_DATA_ROW, len(rows)):
            trainer = clean(cell(rows, index, SCRAPES_PASTE_TRAINER))
            if not trainer:
                continue
            self.see(trainer)
            week = whole(cell(rows, index, SCRAPES_PASTE_WEEK))
            url = clean(cell(rows, index, SCRAPES_PASTE_URL))
            seen[week].add(key_of(trainer))
            source = self.backend.source('Scrapes', index, SCRAPES_PASTE_URL)
            if not url:
                self.gap('missing-paste', f'Week {week} paste for {trainer} has no URL', source)
                continue
            if not PASTE_URL.match(url):
                self.gap('bad-paste-link', f'Scrapes {source["cell"]} is not a pokepast.es URL: {url!r}', source)
            if source['cell'] not in links:
                self.gap('link-not-hyperlinked', f'Scrapes {source["cell"]} holds the paste URL as plain text', source)
            self.pastes.append({'trainer': trainer, 'week': week, 'url': url, 'source': source})
        rows_seen = collections.Counter((key_of(paste['trainer']), paste['week']) for paste in self.pastes)
        for (trainer, week), count in sorted(rows_seen.items()):
            if count > 1:
                cells = [paste['source']['cell'] for paste in self.pastes if (key_of(paste['trainer']), paste['week']) == (trainer, week)]
                self.gap('duplicate-paste-row', f'Week {week} has {count} paste rows for {trainer} ({", ".join(cells)}); all kept')
        urls_seen = collections.defaultdict(list)
        for paste in self.pastes:
            urls_seen[paste['url']].append(paste)
        for url, items in urls_seen.items():
            if len(items) > 1:
                where = ', '.join(f"{item['trainer']} week {item['week']} ({item['source']['cell']})" for item in items)
                self.gap('duplicate-paste-url', f'The same paste {url} is listed for {where}')
        for week in range(1, WEEKS + 1):
            missing = [team['trainer'] for team in self.teams if key_of(team['trainer']) not in seen[week]]
            if missing and len(missing) == len(self.teams):
                self.gap('missing-pastes', f'Week {week}: no team pastes in the Scrapes paste table')
            elif missing:
                self.gap('missing-pastes', f'Week {week}: no paste row for {", ".join(missing)}')

    def aliases(self, name):
        names = [name, 'M-' + name, 'M-' + name + '-X', 'M-' + name + '-Y']
        if name.startswith('M-'):
            names.append(name[2:])
        elif '-' in name:
            family = name.rsplit('-', 1)[0]
            names.extend(other for other in self.roster_of if other.rsplit('-', 1)[0] == family)
        return [candidate for candidate in names if candidate in self.roster_of]

    def assign(self, game, match):
        pair = (match['home'], match['away'])
        assigned = []
        for stat in game['stats']:
            exact = self.roster_of.get(stat['pokemon'])
            if exact in pair:
                assigned.append([exact, stat['pokemon']])
                continue
            options = {self.roster_of[candidate]: candidate for candidate in self.aliases(stat['pokemon']) if self.roster_of[candidate] in pair}
            if not options:
                return None
            assigned.append([None, options] if len(options) > 1 else [next(iter(options)), next(iter(options.values()))])
        counts = collections.Counter(team for team, _ in assigned if team)
        if any(count > TEAM_SIZE for count in counts.values()):
            return None
        for item in assigned:
            if item[0] is None:
                room = [team for team in pair if counts[team] < TEAM_SIZE]
                if len(room) != 1:
                    return None
                item[1] = item[1][room[0]]
                item[0] = room[0]
                counts[room[0]] += 1
        if any(counts[team] != TEAM_SIZE for team in pair):
            return None
        return assigned

    def map_games(self):
        used = collections.defaultdict(list)
        self.game_match = {}
        self.stat_team = {}
        aliased = collections.defaultdict(list)
        for game in self.games:
            if len(game['stats']) != 2 * TEAM_SIZE:
                self.gap('game-row-count', f"Scrapes game at {game['source']['cell']} has {len(game['stats'])} mon rows, expected {2 * TEAM_SIZE}", game['source'])
            weeks = {stat['week'] for stat in game['stats']}
            if len(weeks) != 1:
                self.gap('game-week-inconsistent', f"Scrapes game at {game['source']['cell']} lists weeks {sorted(weeks)}", game['source'])
            fits = [(match, assigned) for match in self.regular for assigned in [self.assign(game, match)] if assigned]
            same_week = [fit for fit in fits if fit[0]['week'] == game['week']]
            if len(same_week) == 1:
                match, assigned = same_week[0]
            elif len(fits) == 1:
                match, assigned = fits[0]
                self.gap('game-week-mismatch', f"Scrapes game at {game['source']['cell']} says week {game['week']} but {match['home']} v {match['away']} is a week {match['week']} match; mapped by the two rosters", game['source'])
            else:
                self.gap('unmapped-game', f"Scrapes game at {game['source']['cell']} ({game['url']}) fits {len(fits)} matches by roster (week {game['week']})", game['source'])
                continue
            for stat, (team, roster_name) in zip(game['stats'], assigned):
                self.stat_team[id(stat)] = team
                if roster_name != stat['pokemon']:
                    aliased[(stat['pokemon'], roster_name, team)].append(stat['source']['cell'])
            used[id(match)].append(game)
            self.game_match[game['url']] = match
            match['replays'].append({'url': game['url'], 'source': game['source']})
        for (scraped, roster_name, team), cells in sorted(aliased.items()):
            self.gap('scrape-name-alias', f"Scrapes lists {scraped!r} for {team}'s drafted {roster_name!r} ({len(cells)} rows, first {cells[0]}); the game was mapped to its match with that reading, the stats keep the sheet's spelling")
        for match in self.regular:
            games = used.get(id(match), [])
            if len(games) > 1:
                self.gap('match-with-several-games', f"Week {match['week']} {match['home']} v {match['away']} has {len(games)} Scrapes games", match['source'])
            if not games:
                self.gap('missing-replay', f"Week {match['week']} {match['home']} v {match['away']} has no Scrapes game or link", match['source'])
        for match in self.playoff_matches:
            self.gap('missing-replay', f"Playoff round {match['round']} slot {match['slot']} game {match['game']} {match['home']} v {match['away']} has no replay link: the Playoffs tab has no hyperlinks and the Scrapes tab holds no playoff games", match['source'])
        for entry in self.series.values():
            if entry['outcome'] != 'bye' and not entry['games']:
                self.gap('missing-replay', f"Playoff round {entry['round']} slot {entry['slot']} {entry['home']} v {entry['away']} ({entry['outcome']}) has no game scores and no replay", entry['source'])
        self.check_game_statistics()

    def check_game_statistics(self):
        mismatches = 0
        cases = []
        for game in self.games:
            match = self.game_match.get(game['url'])
            if match is None:
                continue
            kills_row = self.regular_kills[self.regular.index(match)]
            totals = collections.Counter()
            winners = collections.Counter()
            for stat in game['stats']:
                team = self.stat_team[id(stat)]
                totals[team] += stat['kills'] or 0
                winners[team] += stat['wins'] or 0
            home_won = match['homeScore'] > match['awayScore']
            checks = [
                (totals[match['home']], kills_row['homeKills'], 'home kills'),
                (totals[match['away']], kills_row['awayKills'], 'away kills'),
                (winners[match['home']], TEAM_SIZE if home_won else 0, 'home mons with a win flag'),
                (winners[match['away']], 0 if home_won else TEAM_SIZE, 'away mons with a win flag'),
            ]
            for scraped, expected, label in checks:
                if scraped != expected:
                    mismatches += 1
                    cases.append(f"week {match['week']} {match['home']} v {match['away']}: Scrapes {label} {scraped}, Results {expected} ({game['source']['cell']})")
            loser_kills = kills_row['awayKills'] if home_won else kills_row['homeKills']
            winner_score = match['homeScore'] if home_won else match['awayScore']
            if loser_kills != TEAM_SIZE - winner_score:
                self.gap('results-inconsistent', f"Week {match['week']} {match['home']} v {match['away']}: score {match['homeScore']}-{match['awayScore']} but kills {kills_row['homeKills']}-{kills_row['awayKills']}", match['source'])
        self.stat_mismatches = mismatches
        if cases:
            entry = {'kind': 'stat-mismatch', 'detail': f"{len(cases)} team-sides disagree between the Scrapes kill totals and the Results K columns (the Scrapes total is {'always' if all('Scrapes' in case for case in cases) else 'often'} lower, typically by 1, which fits kills the scraper does not credit to a mon)", 'cases': cases}
            self.gaps.append(entry)

    def check_standings(self):
        wins = collections.Counter()
        losses = collections.Counter()
        kills = collections.Counter()
        deaths = collections.Counter()
        for match, kill in zip(self.regular, self.regular_kills):
            home_won = match['homeScore'] > match['awayScore']
            wins[match['home' if home_won else 'away']] += 1
            losses[match['away' if home_won else 'home']] += 1
            kills[match['home']] += kill['homeKills']
            kills[match['away']] += kill['awayKills']
            deaths[match['home']] += kill['awayKills']
            deaths[match['away']] += kill['homeKills']
        self.standing_failures = 0
        for item in self.standings:
            team = item['abbreviation']
            computed = (wins[team], losses[team], kills[team], deaths[team])
            if computed != (item['wins'], item['losses'], item['kills'], item['deaths']):
                self.standing_failures += 1
                self.gap('standings-mismatch', f"{team}: Main shows {item['wins']}-{item['losses']} K{item['kills']} D{item['deaths']}, matches give {computed[0]}-{computed[1]} K{computed[2]} D{computed[3]}", item['source'])
        division_wins = {division['name']: sum(wins[team] for team in division['teams']) for division in self.divisions}
        for division in self.divisions:
            if division_wins[division['name']] != division['wins']:
                self.gap('standings-mismatch', f"Division {division['name']}: Main shows {division['wins']} wins, matches give {division_wins[division['name']]}", division['source'])
        board = self.public.values('Results')
        for index in range(RESULTS_BOARD_ROWS[0], RESULTS_BOARD_ROWS[1] + 1):
            team = clean(cell(board, index, RESULTS_BOARD_ABBREVIATION))
            if not team:
                continue
            listed = tuple(whole(cell(board, index, column)) for column in (RESULTS_BOARD_WINS, RESULTS_BOARD_LOSSES, RESULTS_BOARD_KILLS, RESULTS_BOARD_DEATHS))
            if listed != (wins[team], losses[team], kills[team], deaths[team]):
                self.gap('standings-mismatch', f"Results scoreboard for {team} shows {listed}, matches give {(wins[team], losses[team], kills[team], deaths[team])}", self.public.source('Results', index, RESULTS_BOARD_ABBREVIATION))
        for division_index in range(len(self.divisions)):
            ranked = sorted((item for item in self.standings if item['division'] == division_index), key=lambda item: item['rank'])
            order = sorted(ranked, key=lambda item: (-item['wins'], -item['diff']))
            if [item['abbreviation'] for item in order] != [item['abbreviation'] for item in ranked]:
                self.gap('rank-order', f"Division {self.divisions[division_index]['name']}: Main's rank order is not wins then kill difference; ranks are copied as shown (ties are broken by something the sheet does not show)")

    def other_names(self):
        for team in self.teams:
            spellings = self.spellings[key_of(team['trainer'])]
            team['otherNames'] = sorted(name for name in spellings if name != team['trainer'])

    def check_weeks(self):
        self.week_failures = []
        counts = collections.Counter(match['week'] for match in self.regular)
        expected = len(self.teams) // 2
        for week in range(1, WEEKS + 1):
            if counts[week] != expected:
                self.week_failures.append(week)
                self.gap('week-match-count', f'Week {week} has {counts[week]} matches, expected {expected}')
        pairs = collections.Counter(frozenset((match['home'], match['away'])) for match in self.regular)
        repeated = [sorted(pair) for pair, count in pairs.items() if count > 1]
        crossing = all(sum(1 for team in match_teams if team in self.divisions[0]['teams']) == 1 for match_teams in pairs)
        self.extra['schedule'] = {
            'weeks': WEEKS,
            'matchesPerWeek': expected,
            'note': f"Every regular-season match is between the two divisions; each team plays each team of the other division once ({len(pairs)} distinct pairings, repeated pairings: {repeated}, all cross-division: {crossing}). Week 5 spans two calendar weeks ({self.schedule[4]["start"]} to {self.schedule[4]["end"]}); every other week is seven days.",
        }
        self.regular_counts = counts

    def build(self):
        self.read_teams()
        self.read_pool()
        self.read_draft()
        self.read_rosters()
        self.read_team_tabs()
        self.read_schedule()
        self.read_results()
        self.read_standings()
        self.read_playoffs()
        self.build_playoffs()
        self.read_scrapes()
        self.map_games()
        self.check_standings()
        self.check_weeks()
        self.other_names()
        self.read_extra_tabs()
        return self.document()

    def read_extra_tabs(self):
        testing_links = self.public.links('Testing')
        self.extra['scratchTabs'] = {
            'Testing': {
                'note': 'Random tier-roll scratch: three formulas pick a random undrafted C tier mon and a type per column. Its 17 hyperlinks are pokemondb.net type pages (E4 to E20), not replays or pastes.',
                'links': [{'cell': name, 'url': url} for name, url in testing_links.items()],
            },
            'Sheet29': 'Scratch tab: a list of C tier mons next to RAND() values and a shuffled copy; no replays, no results.',
            'TODO': 'Public TODO holds only the headings ASAP (Get scrapes set up), Features (Finish the TODOs in Type Analysis) and Next Season Plans; the backend TODO tab is empty.',
            'Nicknames': 'Backend and public Nicknames hold only the header row; nicknames are in the Scrapes tab column C.',
            'Team Sheet': 'Template copy of a team tab (dropdown driven), holds no season data.',
            'Team Sheet Book': 'Template copy of a team tab for a team named in H6, holds no season data.',
        }
        self.extra['derivedTabs'] = 'Draft Statistics, Stat Leaders, Tier List, Type Analysis and Types are formula views of the Pokedex, Draft and Scrapes tabs; nothing in them is read except Tier List, which is compared with the Pokedex.'
        self.extra['divisions'] = [{
            'name': division['name'], 'teams': division['teams'], 'wins': division['wins'], 'killDiff': division['killDiff'],
            'source': division['source'],
        } for division in self.divisions]
        self.extra['divisionNote'] = "The season was split into two divisions of 7 named on Main after cars ('95 Mazda MX-5 Miata and The 2005 Pontiac Aztek). They match the two Team Info blocks (rows 2-8 and 10-16). The Schedule pairs every team with a team of the other division each week, Main adds up each division's wins as a score (the divisions compete against each other), and the playoff bracket seeds and byes are per division."
        self.extra['notFound'] = 'No trades, free agency, bans beyond the tier X list, captains, MVPs or hall of fame are recorded in any tab; the only roster change is the six undated Rip Zone replacements in transactions.'
        self.extra['draftOrder'] = 'Pick order and tier are not a fixed round pattern: tiers and trainers interleave from pick 1; the sheet does not record how either was chosen.'

    def document(self):
        standings = [{key: value for key, value in item.items() if key not in ('source', 'division')} for item in self.standings]
        order = {team['abbreviation']: index for index, team in enumerate(self.teams)}
        standings.sort(key=lambda item: order[item['abbreviation']])
        return {
            'schema': SCHEMA_VERSION,
            'slug': SLUG,
            'name': SEASON_NAME,
            'weeks': WEEKS,
            'tierRules': self.tier_rules,
            'teams': self.teams,
            'pool': [{key: value for key, value in entry.items() if key != 'source'} for entry in self.pool.values()],
            'draft': {
                'events': self.events,
                'notes': [
                    f'{sum(1 for event in self.events if event["kind"] == "pick")} picks and {sum(1 for event in self.events if event["kind"] == "pass")} passes in rows 2 to {self.draft_last_row} of the backend Draft tab; the public Draft is identical.',
                    DRAFT_DISPLAY_LAST_PICK_NOTE,
                    "A tier ending in * with no Pokemon is a pass: the options were shown and none taken. Only C tier options carry Tera types.",
                    'The Tera Type of a pick is the type shown beside it among the options.',
                    self.extra['draftOrder'],
                ],
            },
            'rosters': self.rosters,
            'transactions': self.transactions,
            'matches': self.regular + self.playoff_matches,
            'pastes': self.pastes,
            'standings': sorted(standings, key=lambda item: (self.division_of(item['abbreviation']), item['rank'])),
            'playoffs': self.playoffs,
            'sheetGameStats': self.sheet_game_stats,
            'extra': self.extra,
            'gaps': self.gaps,
        }

    def division_of(self, abbreviation):
        for index, division in enumerate(self.divisions):
            if abbreviation in division['teams']:
                return index
        return len(self.divisions)

    def summary(self, document):
        picks = [event for event in document['draft']['events'] if event['kind'] == 'pick']
        passes = [event for event in document['draft']['events'] if event['kind'] == 'pass']
        regular = [match for match in document['matches'] if match['stage'] == 'regular']
        playoff = [match for match in document['matches'] if match['stage'] == 'playoff']
        urls = [replay['url'] for match in document['matches'] for replay in match['replays']]
        pool_tiers = collections.Counter(entry['tier'] for entry in document['pool'])
        named = {event['pokemon'] for event in picks} | {offer['name'] for event in document['draft']['events'] for offer in event['offered']} | {stat['pokemon'] for stat in document['sheetGameStats']}
        kinds = collections.Counter(entry['kind'] for entry in document['gaps'])
        lines = [
            f"teams {len(document['teams'])}, pool {dict(pool_tiers)} ({len(document['pool'])}), picks {len(picks)}, passes {len(passes)}",
            f"matches regular {len(regular)}, playoff games {len(playoff)}, playoff series {len(document['playoffs']['series'])}, replay links {len(urls)}, pastes {len(document['pastes'])}, game-stat rows {len(document['sheetGameStats'])}",
            f"check full rosters: {'ok' if not self.roster_problems else 'FAILED ' + str(self.roster_problems)}",
            f"check matches per week: {'ok' if not self.week_failures else 'FAILED weeks ' + str(self.week_failures)}",
            f"check standings from matches: {'ok' if not self.standing_failures else 'FAILED ' + str(self.standing_failures) + ' rows'}",
            f"check unique replay urls: {'ok' if len(urls) == len(set(urls)) else 'FAILED'}",
            f"check every named mon in pool: {'ok' if named <= set(self.pool) else str(len(named - set(self.pool))) + ' names outside the pool, each recorded as a not-in-pool gap: ' + str(sorted(named - set(self.pool)))}",
            f"check games to matches: {len(self.game_match)} of {len(self.games)} games mapped, {sum(1 for match in regular if match['replays'])} of {len(regular)} regular matches have a game, scrape stat mismatches {self.stat_mismatches}",
            f"gaps {len(document['gaps'])}: {dict(kinds)}",
        ]
        return '\n'.join(lines)


def main():
    extractor = Extractor()
    document = extractor.build()
    folder = paths.season_dir(SLUG)
    os.makedirs(folder, exist_ok=True)
    with open(os.path.join(folder, 'sheet.json'), 'w', encoding='utf-8') as handle:
        json.dump(document, handle, ensure_ascii=False, indent=2)
        handle.write('\n')
    print(extractor.summary(document))


if __name__ == '__main__':
    main()
