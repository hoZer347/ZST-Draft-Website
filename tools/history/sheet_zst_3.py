"""Stage 1 for ZST 3: reads only the dumped tabs and writes seasons/zst-3/sheet.json."""
import collections
import json
import os
import re

import paths
import tabs

SLUG = 'zst-3'
NAME = 'ZST 3'
OUTPUT = 'sheet.json'
SCHEMA = 1
BACKEND = 'backend-sheet'
PUBLIC = 'sheet'
REPLAY_PREFIX = 'https://replay.pokemonshowdown.com/'
PASTE_PREFIX = 'https://pokepast.es/'
TIERS = ['S', 'A', 'B', 'C']
BANNED_TIER = 'X'
MEGA_PREFIX = 'M-'
TEAM_SIZE = 6
MIN_COVERED_ROWS = 10
EXPECTED_ROWS_PER_GAME = 12

TEAM_INFO_FIRST_ROW = 1
TEAM_INFO_TRAINER, TEAM_INFO_TEAM, TEAM_INFO_ABBREVIATION, TEAM_INFO_QUOTE = 1, 2, 3, 4

DRAFT_FIRST_ROW = 1
DRAFT_PICK, DRAFT_TIER, DRAFT_POKEMON, DRAFT_TERA, DRAFT_TRAINER, DRAFT_TEAM = 0, 1, 2, 3, 4, 5
DRAFT_COLUMNS_COMPARED = 7

BOT_FIRST_ROW = 1
BOT_USERNAME = 1
BOT_FIRST_MON = 2
BOT_FIRST_TERA = 12
BOT_SLOT_TIERS = ['S', 'A', 'A', 'B', 'B', 'B', 'C', 'C', 'C', 'C']
BOT_C_TABLE_MON, BOT_C_TABLE_TERA = 1, 2

POKEDEX_DEX, POKEDEX_TIER, POKEDEX_NAME = 0, 1, 2
POKEDEX_SHOWDOWN_RAW = 6
POKEDEX_TEAM, POKEDEX_TRAINER = 9, 10
POKEDEX_STATS = {'hp': 23, 'atk': 24, 'def': 25, 'spa': 26, 'spd': 27, 'spe': 28}
POKEDEX_TYPE1, POKEDEX_TYPE2 = 30, 31
POKEDEX_ABILITIES = [32, 33, 34]
POKEDEX_STAT_COLUMNS_COMPARED = 38

TIER_LIST_COLUMNS = {'S': (3, 4), 'A': (6, 7), 'B': (9, 10), 'C': (12, 13)}
TIER_LIST_BANNED = 15

SCHEDULE_WEEK_ROW = 1
SCHEDULE_DATE_ROW = 4
SCHEDULE_FIRST_MATCH_ROW = 5
SCHEDULE_MATCH_ROW_STRIDE = 3
SCHEDULE_SCORE_ROW_OFFSET = 2
SCHEDULE_WEEK_STRIDE = 8
SCHEDULE_WEEK_COLUMN = 2
SCHEDULE_DATE_END_COLUMN = 6
SCHEDULE_HOME_COLUMN, SCHEDULE_AWAY_COLUMN = 1, 5
SCHEDULE_HOME_SCORE_COLUMN, SCHEDULE_AWAY_SCORE_COLUMN = 4, 5

RESULTS_WEEK, RESULTS_HOME, RESULTS_HOME_SCORE, RESULTS_AWAY_SCORE, RESULTS_AWAY = 0, 1, 3, 4, 6
RESULTS_TABLE_TRAINER, RESULTS_TABLE_WINS, RESULTS_TABLE_LOSSES, RESULTS_TABLE_KILLS, RESULTS_TABLE_DEATHS = 8, 9, 10, 11, 12
RESULTS_SWAP_TRAINER, RESULTS_SWAP_REMOVED, RESULTS_SWAP_ADDED = 1, 2, 3
RESULTS_ABSTAIN = 'Abstain'
RESULTS_SWAP_NOTE = re.compile(r'^(.*?)\s*\[([^\]]+)\]$')

MAIN_FIRST_ROW = 4
MAIN_TITLE = (1, 1)
MAIN_STANDINGS = {'trainer': 2, 'wins': 3, 'losses': 4, 'kills': 5, 'deaths': 6, 'diff': 7}

PLAYOFF_ROUNDS = [
    {'round': 1, 'name': 'Quarters', 'rows': [5, 11, 17, 23], 'columns': (0, 5), 'score': 3},
    {'round': 2, 'name': 'Semis', 'rows': [8, 20], 'columns': (10, 15), 'score': 13},
    {'round': 3, 'name': 'Finals', 'rows': [14], 'columns': (20, 25), 'score': 23},
]
PLAYOFF_GAMES = 3
PLAYOFF_UNPLAYED = '-'
PLAYOFF_TEAMS = 8
PLAYOFF_BEST_OF = 3

SCRAPES_FIRST_ROW = 1
SCRAPES_POKEMON = 1
SCRAPES_STATS = {'kills': 2, 'deaths': 3, 'wins': 4, 'losses': 5, 'damageDealt': 7, 'damageTaken': 8,
                 'hpRecovered': 10, 'hpHealed': 11, 'crits': 12}
SCRAPES_WEEK, SCRAPES_LINK = 13, 14
SCRAPES_PASTE_TRAINER, SCRAPES_PASTE_WEEK, SCRAPES_PASTE_URL = 16, 17, 18

TEAM_TAB_OLD_MARKER = 'OLD NEWS'
TEAM_TAB_AUTHOR_PREFIX = 'By: '
TEAM_TAB_AUTHOR_SEARCH_ROWS = 10
TEAM_TAB_SLOTS = [(9, 4), (11, 12)]

TODO_RANDOM_PICKER_NOTE = 'columns H to K hold RANDBETWEEN picks from columns B to E, no season data'


def number(text):
    if text is None or text == '':
        return None
    value = float(text)
    return int(value) if value == int(value) else value


def blank_to_none(text):
    return text if text else None


def cell(grid, row, column):
    if row < len(grid) and column < len(grid[row]):
        return grid[row][column]
    return ''


def date_only(text):
    return text.split(' ')[0] if text else None


def squash(name):
    base = RESULTS_SWAP_NOTE.sub(r'\1', name)
    return re.sub(r'[\s-]+', '-', base.strip()).casefold()


class Sheet:
    def __init__(self):
        self.backend = tabs.Book(SLUG, BACKEND)
        self.public = tabs.Book(SLUG, PUBLIC)
        self.gaps = []
        self.notes = []
        self.extra = {}
        self.checks = []

    def gap(self, kind, detail, source=None):
        self.gaps.append({'kind': kind, 'detail': detail, 'source': source or {}})

    def check(self, label, ok, detail=''):
        self.checks.append((label, ok, detail))
        if not ok:
            self.gap('validation-failed', f'{label}: {detail}')

    def build(self):
        self.read_teams()
        self.read_draft()
        self.read_bot()
        self.read_pool()
        self.compare_pool_sources()
        self.read_schedule()
        self.read_results_swaps()
        self.read_standings()
        self.read_playoffs()
        self.read_scrapes()
        self.read_team_tabs()
        self.read_extras()
        self.finish_trainer_names()
        self.validate()
        return self.document()

    def read_teams(self):
        grid = self.backend.values('Team Info')
        self.teams = []
        for row in range(TEAM_INFO_FIRST_ROW, len(grid)):
            trainer = cell(grid, row, TEAM_INFO_TRAINER)
            if not trainer:
                continue
            self.teams.append({
                'trainer': trainer,
                'team': cell(grid, row, TEAM_INFO_TEAM),
                'abbreviation': cell(grid, row, TEAM_INFO_ABBREVIATION),
                'colour': None,
                'quote': cell(grid, row, TEAM_INFO_QUOTE),
                'otherNames': [],
                'source': self.backend.source('Team Info', row, TEAM_INFO_TRAINER),
            })
        self.team_by_trainer = {team['trainer']: team for team in self.teams}
        self.team_by_name = {team['team']: team for team in self.teams}
        self.abbreviation_by_trainer = {team['trainer']: team['abbreviation'] for team in self.teams}
        self.spellings = collections.defaultdict(set)
        public_grid = self.public.values('Team Info')
        if public_grid != grid:
            self.gap('sheet-backend-difference', 'Team Info differs between the public sheet and the backend')
        self.gap('missing-team-colour', 'Team Info has a Color Hex column but no value for any team; colour is null for every team')

    def read_draft(self):
        grid = self.backend.values('Draft')
        public = self.public.values('Draft')
        differences = [
            row for row in range(DRAFT_FIRST_ROW, len(grid))
            if [cell(grid, row, c) for c in range(DRAFT_COLUMNS_COMPARED)] != [cell(public, row, c) for c in range(DRAFT_COLUMNS_COMPARED)]
        ]
        if differences:
            self.gap('sheet-backend-difference', f'Draft rows differ between public and backend: {differences[:5]}')
        self.draft_rows = []
        for row in range(DRAFT_FIRST_ROW, len(grid)):
            if cell(grid, row, DRAFT_POKEMON):
                self.draft_rows.append(row)
        trailing = [row for row in range(DRAFT_FIRST_ROW, len(grid))
                    if row not in self.draft_rows and any(cell(grid, row, c) for c in range(1, DRAFT_COLUMNS_COMPARED))]
        self.check('Draft has no data rows past the picks', not trailing, str(trailing[:3]))
        self.draft_grid = grid
        self.events = []
        self.rosters = []
        self.trainer_order = []
        roster_by_trainer = {}
        for row in self.draft_rows:
            tier = cell(grid, row, DRAFT_TIER)
            trainer = cell(grid, row, DRAFT_TRAINER)
            pokemon = cell(grid, row, DRAFT_POKEMON)
            tera = blank_to_none(cell(grid, row, DRAFT_TERA))
            self.events.append({
                'kind': 'pick',
                'number': int(float(cell(grid, row, DRAFT_PICK))),
                'trainer': trainer,
                'tier': tier,
                'pokemon': pokemon,
                'teraType': tera,
                'offered': [],
                'source': self.backend.source('Draft', row, DRAFT_POKEMON),
            })
            if trainer not in roster_by_trainer:
                roster_by_trainer[trainer] = []
                self.trainer_order.append(trainer)
            roster_by_trainer[trainer].append({'name': pokemon, 'tier': tier, 'teraType': tera})
            self.spellings[trainer.casefold()].add(trainer)
        self.rosters = [{'trainer': trainer, 'pokemon': roster_by_trainer[trainer]} for trainer in self.trainer_order]
        self.roster_by_trainer = roster_by_trainer
        self.draft_trainer_team = {}
        for row in self.draft_rows:
            self.draft_trainer_team.setdefault(cell(grid, row, DRAFT_TRAINER), cell(grid, row, DRAFT_TEAM))
        for trainer, team_name in self.draft_trainer_team.items():
            team = self.team_by_trainer.get(trainer)
            if team is None or team['team'] != team_name:
                self.gap('team-name-mismatch', f'Draft lists {trainer} as team "{team_name}" but Team Info differs')
        counts = {trainer: collections.Counter(p['tier'] for p in picks) for trainer, picks in roster_by_trainer.items()}
        distinct = {tuple(sorted(c.items())) for c in counts.values()}
        self.tier_rules = []
        if len(distinct) == 1:
            for tier, slots in sorted(dict(distinct.pop()).items(), key=lambda item: TIERS.index(item[0])):
                self.tier_rules.append({'tier': tier, 'slotsPerTeam': slots, 'optionsOffered': None})
        else:
            self.gap('tier-rules-vary', f'teams hold different tier mixes: {distinct}')
        self.gap('unknown-options-offered', 'The sheets record no draft options, so optionsOffered is null for every tier')
        self.draft_notes = [
            'The Draft tab lists final rosters: rows are grouped by trainer in tier order (S, A, A, B, B, B, C, C, C, C), '
            'not in pick order.',
            'Column C is a Flatten(Bot!C2:L15) formula, so the rows are the Bot tab read left to right, trainer by trainer; '
            'Pick # is only the row number, 1 to 140.',
            'Trainer, Team and Tera Type are typed values. Option 1..7 / Type 1..7 are empty for every row, and the '
            'Draft Statistics tab is #N/A throughout: no pick order, options, rejections or passes exist in the sheets.',
            'Tera Type is filled for C tier picks only.',
        ]
        self.gap('unknown-pick-order', 'The Draft tab is grouped by trainer, so the real pick order, the options offered, '
                 'the rejections and the passes are not in the sheets', self.backend.source('Draft', 0, 0))
        self.draft_pick_count = len(self.draft_rows)

    def read_bot(self):
        grid = self.backend.values('Bot')
        self.discord = {}
        by_roster = {}
        for trainer, picks in self.roster_by_trainer.items():
            by_roster[tuple(p['name'] for p in picks)] = trainer
        c_table = {}
        row = BOT_FIRST_ROW
        while cell(grid, row, BOT_USERNAME):
            username = cell(grid, row, BOT_USERNAME)
            roster = tuple(cell(grid, row, BOT_FIRST_MON + i) for i in range(len(BOT_SLOT_TIERS)))
            trainer = by_roster.get(roster)
            source = self.backend.source('Bot', row, BOT_USERNAME)
            if trainer is None:
                self.gap('bot-roster-not-in-draft', f'Bot row for {username} matches no Draft roster', source)
            else:
                self.discord[trainer] = username
                if not self.spelled_like(trainer, username):
                    self.spellings[trainer.casefold()].add(username)
                self.compare_tera(trainer, grid, row)
            row += 1
        self.check('Bot rosters equal the Draft rosters', len(self.discord) == len(self.roster_by_trainer) and row - BOT_FIRST_ROW == len(self.discord),
                   f'{len(self.discord)} of {len(self.roster_by_trainer)}')
        header_row = next((r for r in range(row, len(grid)) if cell(grid, r, BOT_C_TABLE_MON) == 'C'), None)
        if header_row is None:
            self.gap('missing-bot-c-table', 'Bot has no second (C, CT) table')
            return
        mismatches = []
        listed = []
        for r in range(header_row + 1, len(grid)):
            mon = cell(grid, r, BOT_C_TABLE_MON)
            if not mon:
                continue
            listed.append(mon)
            c_table[mon] = cell(grid, r, BOT_C_TABLE_TERA)
        draft_c = {}
        for trainer, picks in self.roster_by_trainer.items():
            for pick in picks:
                if pick['tier'] == 'C':
                    draft_c[pick['name']] = pick['teraType'] or ''
        if sorted(listed) != sorted(draft_c):
            mismatches.append(f'C table lists {len(listed)} mons against {len(draft_c)} drafted C mons')
        for mon, tera in draft_c.items():
            if c_table.get(mon, tera) != tera:
                mismatches.append(f'{mon}: C table {c_table.get(mon)!r}, Draft {tera!r}')
        for message in mismatches:
            self.gap('bot-c-table-difference', message)
        self.check('Bot C/CT table agrees with Draft Tera Types', not mismatches, '; '.join(mismatches[:3]))

    def compare_tera(self, trainer, grid, row):
        picks = [p for p in self.roster_by_trainer[trainer] if p['tier'] == 'C']
        for index, pick in enumerate(picks):
            bot_tera = cell(grid, row, BOT_FIRST_TERA + index)
            if (pick['teraType'] or '') != bot_tera:
                self.gap('tera-difference', f'{trainer} {pick["name"]}: Draft Tera {pick["teraType"]!r}, Bot {bot_tera!r}',
                         self.backend.source('Bot', row, BOT_FIRST_TERA + index))
            if not pick['teraType']:
                self.gap('missing-tera-type', f'{trainer} {pick["name"]} (C tier) has no Tera Type in Draft or Bot',
                         self.backend.source('Bot', row, BOT_FIRST_TERA + index))

    def spelled_like(self, trainer, other):
        return trainer.casefold() == other.casefold()

    def read_pool(self):
        grid = self.backend.values('Pokedex')
        self.pool = []
        self.pool_by_name = {}
        self.banned = []
        self.pokedex_current = {}
        for row in range(1, len(grid)):
            tier = cell(grid, row, POKEDEX_TIER)
            name = cell(grid, row, POKEDEX_NAME)
            if cell(grid, row, POKEDEX_TRAINER):
                self.pokedex_current[name] = (cell(grid, row, POKEDEX_TRAINER), cell(grid, row, POKEDEX_TEAM))
            if tier == BANNED_TIER:
                self.banned.append({'name': name, 'source': self.backend.source('Pokedex', row, POKEDEX_NAME)})
            if tier not in TIERS:
                continue
            entry = {
                'name': name,
                'tier': tier,
                'dex': number(cell(grid, row, POKEDEX_DEX)),
                'showdownName': None,
                'spriteId': blank_to_none(cell(grid, row, POKEDEX_SHOWDOWN_RAW)),
                'type1': blank_to_none(cell(grid, row, POKEDEX_TYPE1)),
                'type2': blank_to_none(cell(grid, row, POKEDEX_TYPE2)),
            }
            for key, column in POKEDEX_STATS.items():
                entry[key] = number(cell(grid, row, column))
            entry['abilities'] = [a for a in (cell(grid, row, c) for c in POKEDEX_ABILITIES) if a]
            self.pool.append(entry)
            self.pool_by_name[name] = entry
        self.pool_squash = {squash(name): name for name in self.pool_by_name}
        self.gap('no-showdown-name', 'Pokedex has Raw (Showdown), a lower-case sprite id such as "venusaur-mega", but no '
                 'Showdown species name column: spriteId is filled from it and showdownName is null for every mon')
        self.pool_check('draft', [e['pokemon'] for e in self.events])
        wrong_tier = [e for e in self.events if e['pokemon'] in self.pool_by_name and self.pool_by_name[e['pokemon']]['tier'] != e['tier']]
        self.check('Draft tiers equal Pokedex tiers', not wrong_tier, str(wrong_tier[:2]))
        for event in wrong_tier:
            self.gap('tier-difference', f'{event["pokemon"]} drafted as {event["tier"]}, Pokedex tier {self.pool_by_name[event["pokemon"]]["tier"]}', event['source'])
        mismatched = [name for name, (trainer, team) in self.pokedex_current.items()
                      if self.roster_owner(name) != trainer]
        self.check('Pokedex Current Trainer equals the Draft', not mismatched, str(mismatched[:3]))
        for name in mismatched:
            self.gap('pokedex-current-trainer-difference', f'{name}: Pokedex says {self.pokedex_current[name][0]}, Draft says {self.roster_owner(name)}')

    def roster_owner(self, name):
        for trainer, picks in self.roster_by_trainer.items():
            if any(p['name'] == name for p in picks):
                return trainer
        return None

    def pool_check(self, where, names):
        missing = sorted({n for n in names if n not in self.pool_by_name})
        self.check(f'every {where} Pokemon is in the pool', not missing, ', '.join(missing))
        for name in missing:
            self.gap('pokemon-not-in-pool', f'"{name}" named in {where} is not a drafted-tier mon in the Pokedex pool')

    def compare_pool_sources(self):
        public = self.public.values('Pokedex')
        backend = self.backend.values('Pokedex')
        differences = 0
        for row in range(1, len(backend)):
            for column in range(POKEDEX_STAT_COLUMNS_COMPARED):
                left, right = cell(public, row, column), cell(backend, row, column)
                if left != right and number_or_text(left) != number_or_text(right):
                    differences += 1
        if differences:
            self.gap('sheet-backend-difference', f'Pokedex has {differences} differing cells between public and backend')
        grid = self.public.values('Tier List')
        drafted_by = {}
        listed = collections.defaultdict(set)
        for tier, (name_column, trainer_column) in TIER_LIST_COLUMNS.items():
            for row in range(1, len(grid)):
                name = cell(grid, row, name_column)
                if not name:
                    continue
                listed[tier].add(name)
                owner = cell(grid, row, trainer_column)
                if owner:
                    drafted_by[name] = owner
        banned = {cell(grid, row, TIER_LIST_BANNED) for row in range(1, len(grid)) if cell(grid, row, TIER_LIST_BANNED)}
        self.tier_list_banned = sorted(banned)
        for tier in TIERS:
            expected = {e['name'] for e in self.pool if e['tier'] == tier}
            if listed[tier] != expected:
                self.gap('tier-list-difference', f'Tier List {tier} tier differs from Pokedex: only in Tier List {sorted(listed[tier] - expected)}, only in Pokedex {sorted(expected - listed[tier])}')
        expected_owners = {e['pokemon']: e['trainer'] for e in self.events}
        if drafted_by != expected_owners:
            self.gap('tier-list-difference', f'Tier List drafted-by differs from Draft: {sorted(set(drafted_by.items()) ^ set(expected_owners.items()))[:6]}')
        if banned != {b['name'] for b in self.banned}:
            self.gap('tier-list-difference', f'Tier List banned {sorted(banned)} differs from Pokedex tier X {sorted(b["name"] for b in self.banned)}')

    def read_schedule(self):
        grid = self.public.values('Schedule')
        results = self.public.values('Results')
        self.matches = []
        self.week_dates = []
        week_columns = [c for c in range(len(grid[SCHEDULE_WEEK_ROW])) if cell(grid, SCHEDULE_WEEK_ROW, c)]
        self.weeks = len(week_columns)
        per_week = len(self.teams) // 2
        result_rows = collections.defaultdict(list)
        for row in range(1, len(results)):
            week = number(cell(results, row, RESULTS_WEEK))
            if week is not None and cell(results, row, RESULTS_HOME):
                result_rows[week].append(row)
        for index, column in enumerate(week_columns):
            week = number(cell(grid, SCHEDULE_WEEK_ROW, column))
            self.week_dates.append({'week': week, 'start': date_only(cell(grid, SCHEDULE_DATE_ROW, column)),
                                    'end': date_only(cell(grid, SCHEDULE_DATE_ROW, column + SCHEDULE_DATE_END_COLUMN - SCHEDULE_WEEK_COLUMN))})
            shift = SCHEDULE_WEEK_STRIDE * index
            for slot in range(per_week):
                row = SCHEDULE_FIRST_MATCH_ROW + SCHEDULE_MATCH_ROW_STRIDE * slot
                home = cell(grid, row, SCHEDULE_HOME_COLUMN + shift)
                away = cell(grid, row, SCHEDULE_AWAY_COLUMN + shift)
                home_score = number(cell(grid, row + SCHEDULE_SCORE_ROW_OFFSET, SCHEDULE_HOME_SCORE_COLUMN + shift))
                away_score = number(cell(grid, row + SCHEDULE_SCORE_ROW_OFFSET, SCHEDULE_AWAY_SCORE_COLUMN + shift))
                source = self.public.source('Schedule', row, SCHEDULE_HOME_COLUMN + shift)
                self.remember_trainer(home)
                self.remember_trainer(away)
                self.matches.append({
                    'stage': 'regular', 'week': week,
                    'home': self.abbreviation(home, source), 'away': self.abbreviation(away, source),
                    'homeScore': home_score, 'awayScore': away_score,
                    'replays': [], 'source': source,
                    'trainers': (home, away),
                })
                result_row = result_rows[week][slot] if slot < len(result_rows[week]) else None
                if result_row is None:
                    self.gap('schedule-results-difference', f'Week {week} slot {slot + 1} {home} v {away} has no Results row', source)
                    continue
                expected = (cell(results, result_row, RESULTS_HOME), cell(results, result_row, RESULTS_AWAY),
                            number(cell(results, result_row, RESULTS_HOME_SCORE)), number(cell(results, result_row, RESULTS_AWAY_SCORE)))
                if expected != (home, away, home_score, away_score):
                    same_pair = expected[:2] == (home, away)
                    if same_pair:
                        self.matches[-1]['homeScore'], self.matches[-1]['awayScore'] = expected[2], expected[3]
                    self.gap('schedule-results-difference',
                             f'Week {week} Schedule {home} {home_score}-{away_score} {away} but Results {expected[0]} {expected[2]}-{expected[3]} {expected[1]}'
                             + ('; the Results score is used because the standings and Main weekly grids are built from it' if same_pair else ''), source)
                self.remember_trainer(cell(results, result_row, RESULTS_HOME))
                self.remember_trainer(cell(results, result_row, RESULTS_AWAY))
        counts = collections.Counter(m['week'] for m in self.matches)
        self.check(f'{self.weeks} weeks of {per_week} matches', all(counts[w['week']] == per_week for w in self.week_dates),
                   str(dict(counts)))
        self.check('every team plays once a week', all(
            sorted(t for m in self.matches if m['week'] == w['week'] for t in m['trainers']) == sorted(self.team_by_trainer)
            for w in self.week_dates), '')
        unscored = [m for m in self.matches if m['homeScore'] is None or m['awayScore'] is None]
        self.check('every regular match has a score', not unscored, str(len(unscored)))
        self.notes_schedule = (
            'Regular season scores are the winner\'s surviving Pokemon against 0 for the loser (never both above 0); '
            'the Results side table derives kills as 6 minus the opponent\'s score.')

    def remember_trainer(self, name):
        if not name:
            return
        folded = name.casefold()
        if folded not in {t.casefold() for t in self.team_by_trainer}:
            self.gap('unknown-trainer-name', f'"{name}" matches no Team Info trainer')
            return
        self.spellings[folded].add(name)

    def abbreviation(self, trainer, source):
        abbreviation = self.abbreviation_by_trainer.get(trainer)
        if abbreviation is None:
            self.gap('unknown-trainer-name', f'"{trainer}" matches no Team Info trainer exactly', source)
        return abbreviation

    def read_results_swaps(self):
        grid = self.public.values('Results')
        first = next((r for r in range(len(grid))
                      if cell(grid, r, RESULTS_SWAP_TRAINER) in self.team_by_trainer and not cell(grid, r, RESULTS_WEEK)
                      and cell(grid, r, RESULTS_SWAP_REMOVED)), None)
        self.transactions = []
        self.swap_tabs = {}
        if first is None:
            return
        for row in range(first, len(grid)):
            trainer = cell(grid, row, RESULTS_SWAP_TRAINER)
            if not trainer:
                continue
            removed = cell(grid, row, RESULTS_SWAP_REMOVED)
            added = cell(grid, row, RESULTS_SWAP_ADDED)
            source = self.public.source('Results', row, RESULTS_SWAP_REMOVED)
            self.remember_trainer(trainer)
            if removed == RESULTS_ABSTAIN:
                self.transactions.append({'kind': 'ranch-abstain', 'week': None, 'trainer': trainer,
                                          'detail': f'{trainer} abstained from the ranch swap', 'source': source})
                continue
            match = RESULTS_SWAP_NOTE.match(added)
            added_name = match.group(1) if match else added
            tera = match.group(2) if match else None
            pool_name = self.pool_squash.get(squash(added_name))
            tier_out = self.pool_by_name.get(removed, {}).get('tier')
            tier_in = self.pool_by_name.get(pool_name, {}).get('tier')
            self.transactions.append({
                'kind': 'ranch-swap', 'week': None, 'trainer': trainer,
                'removed': removed, 'added': added, 'addedName': added_name, 'addedPoolName': pool_name, 'addedTeraType': tera,
                'removedTier': tier_out, 'addedTier': tier_in,
                'detail': f'{trainer}: "{removed}" taken to the ranch, replaced with "{added}"',
                'source': source,
            })
            if removed not in {p['name'] for p in self.roster_by_trainer.get(trainer, [])}:
                self.gap('ranch-swap-difference', f'{trainer} swapped out "{removed}", who is not on their Draft roster', source)
            if pool_name is None:
                self.gap('ranch-swap-name', f'ranch replacement "{added}" ({trainer}) matches no pool name', source)
            else:
                if pool_name != added:
                    self.gap('name-spelling', f'ranch replacement is spelled "{added}" on Results, the pool spells it "{pool_name}": the exact spelling is kept in the transaction', source)
                if tier_out != tier_in:
                    self.gap('ranch-swap-tier', f'{trainer}: "{removed}" is tier {tier_out}, replacement "{pool_name}" tier {tier_in}', source)
        self.gap('undated-transactions', 'Results lists the ranch swaps without a week; no replacement appears in any regular-season Scrapes game, '
                 'so they are taken to fall after week 8 (before the playoffs), which is an inference')

    def read_standings(self):
        grid = self.public.values('Main')
        self.standings = []
        self.extra['seasonTitle'] = {'text': cell(grid, *MAIN_TITLE), 'source': self.public.source('Main', *MAIN_TITLE)}
        rank = 0
        for row in range(MAIN_FIRST_ROW, len(grid)):
            trainer = cell(grid, row, MAIN_STANDINGS['trainer'])
            if not trainer or cell(grid, row, MAIN_STANDINGS['wins']) == '':
                continue
            rank += 1
            self.remember_trainer(trainer)
            source = self.public.source('Main', row, MAIN_STANDINGS['trainer'])
            self.standings.append({
                'abbreviation': self.abbreviation(trainer, source),
                'wins': number(cell(grid, row, MAIN_STANDINGS['wins'])),
                'losses': number(cell(grid, row, MAIN_STANDINGS['losses'])),
                'kills': number(cell(grid, row, MAIN_STANDINGS['kills'])),
                'deaths': number(cell(grid, row, MAIN_STANDINGS['deaths'])),
                'diff': number(cell(grid, row, MAIN_STANDINGS['diff'])),
                'rank': rank,
                'source': source,
            })
        results = self.public.values('Results')
        table = {}
        for row in range(1, len(results)):
            trainer = cell(results, row, RESULTS_TABLE_TRAINER)
            if trainer in self.team_by_trainer:
                table[self.abbreviation_by_trainer[trainer]] = {
                    'wins': number(cell(results, row, RESULTS_TABLE_WINS)), 'losses': number(cell(results, row, RESULTS_TABLE_LOSSES)),
                    'kills': number(cell(results, row, RESULTS_TABLE_KILLS)), 'deaths': number(cell(results, row, RESULTS_TABLE_DEATHS)),
                    'source': self.public.source('Results', row, RESULTS_TABLE_TRAINER)}
        self.results_table = table
        self.extra['resultsTableStandings'] = {
            'note': 'Results!I:N, formulas over the Results scores: K is 6 minus the opponent score, D is 6 minus own score.',
            'rows': [dict(abbreviation=abbreviation, **{k: v for k, v in values.items() if k != 'source'}, source=values['source'])
                     for abbreviation, values in table.items()]}

    def read_playoffs(self):
        grid = self.public.values('Playoffs')
        links = self.public.links('Playoffs')
        self.playoff_series = []
        self.playoff_matches = []
        for definition in PLAYOFF_ROUNDS:
            for slot, name_row in enumerate(definition['rows'], start=1):
                left_column, right_column = definition['columns']
                home, away = cell(grid, name_row, left_column), cell(grid, name_row, right_column)
                self.remember_trainer(home)
                self.remember_trainer(away)
                wins = [0, 0]
                games = 0
                for game in range(1, PLAYOFF_GAMES + 1):
                    row = name_row + game
                    score_column = definition['score']
                    left, right = cell(grid, row, score_column), cell(grid, row, score_column + 2)
                    if left == PLAYOFF_UNPLAYED and right == PLAYOFF_UNPLAYED:
                        continue
                    link_cell = tabs.cell_name(row, score_column + 1)
                    url = links.get(link_cell)
                    source = self.public.source('Playoffs', row, score_column)
                    home_score, away_score = number(left), number(right)
                    replays = [{'url': url, 'source': self.public.source('Playoffs', row, score_column + 1)}] if url else []
                    if not url:
                        self.gap('missing-replay', f'Playoff {definition["name"]} {slot} game {game} {home} v {away} has no replay link', source)
                    if home_score is None or away_score is None or home_score == away_score:
                        self.gap('unclear-playoff-score', f'Playoff {definition["name"]} {slot} game {game} scores {left}-{right}', source)
                    else:
                        wins[0 if home_score > away_score else 1] += 1
                    games += 1
                    self.playoff_matches.append({
                        'stage': 'playoff', 'round': definition['round'], 'roundName': definition['name'], 'slot': slot, 'game': game,
                        'home': self.abbreviation(home, source), 'away': self.abbreviation(away, source),
                        'homeScore': home_score, 'awayScore': away_score, 'replays': replays, 'source': source,
                    })
                winner = home if wins[0] > wins[1] else away
                self.playoff_series.append({'round': definition['round'], 'roundName': definition['name'], 'slot': slot,
                                            'home': home, 'away': away, 'homeGameWins': wins[0], 'awayGameWins': wins[1],
                                            'games': games, 'winner': winner,
                                            'source': self.public.source('Playoffs', name_row, left_column)})
        self.extra['playoffSeries'] = self.playoff_series
        final = self.playoff_series[-1]
        self.extra['champion'] = {'trainer': final['winner'], 'abbreviation': self.abbreviation_by_trainer.get(final['winner']), 'source': final['source']}
        self.playoff_notes = []
        finals_row = {s['round']: [] for s in self.playoff_series}
        for series in self.playoff_series:
            finals_row[series['round']].append(series)
        for round_number in (2, 3):
            winners = [s['winner'] for s in finals_row[round_number - 1]]
            names = [t for s in finals_row[round_number] for t in (s['home'], s['away'])]
            if winners != names:
                self.gap('bracket-feed-difference', f'Round {round_number} names {names} differ from the previous round winners {winners}')
        for series in self.playoff_series:
            if series['games'] == PLAYOFF_BEST_OF and 0 in (series['homeGameWins'], series['awayGameWins']):
                text = (f'{series["roundName"]} {series["slot"]}: {series["home"]} v {series["away"]} was played to three games '
                        f'although {series["winner"]} won all three ({series["homeGameWins"]}-{series["awayGameWins"]}), '
                        'so game 3 was played after the series was decided')
                self.playoff_notes.append(text)
                self.gap('playoff-extra-game', text, series['source'])
        self.playoff_notes.append('Playoff game scores are copied as written; unlike the regular season they are often both above 0 (for example 4-2), '
                                  'so the number is not the winner\'s survivors against 0. The higher number is read as the winner.')

    def derive_seeds(self):
        top = [s['abbreviation'] for s in sorted(self.standings, key=lambda s: s['rank'])[:PLAYOFF_TEAMS]]
        seeds = [{'seed': index, 'abbreviation': abbreviation} for index, abbreviation in enumerate(top, start=1)]
        quarters = [s for s in self.playoff_series if s['round'] == 1]
        pairs = {frozenset((self.abbreviation_by_trainer[s['home']], self.abbreviation_by_trainer[s['away']])) for s in quarters}
        expected = {frozenset((top[i], top[PLAYOFF_TEAMS - 1 - i])) for i in range(PLAYOFF_TEAMS // 2)}
        ok = pairs == expected
        self.check('inferred seeds reproduce the quarter-final bracket (1v8, 2v7, 3v6, 4v5)', ok, f'{pairs} vs {expected}')
        if ok:
            self.playoff_notes.append(
                'The Playoffs tab shows no seeds. Seeds are inferred from the Main standings order (the top 8 by rank); that order '
                'reproduces the quarter-finals as 1v8, 4v5, 3v6, 2v7, which is what makes the inference safe. '
                'Ranks 5 to 8 are all 4-4 and ordered by the sheet\'s own diff order.')
            self.gap('inferred-seeds', 'Seeds 1 to 8 are inferred from Main standings order and the bracket pairings, not written on the sheet')
            return seeds
        self.gap('unknown-seeds', 'The top 8 of the standings do not reproduce the quarter-final pairs, so seeds are left empty')
        return []

    def read_scrapes(self):
        grid = self.backend.values('Scrapes')
        public = self.public.values('Scrapes')
        links = self.backend.links('Scrapes')
        public_links = self.public.links('Scrapes')
        if links != public_links:
            self.gap('sheet-backend-difference', 'Scrapes hyperlinks differ between public and backend')
        body_differences = [
            r for r in range(SCRAPES_FIRST_ROW, len(grid))
            if any(not same_value(cell(grid, r, c), cell(public, r, c)) for c in range(len(grid[r])))
        ]
        if body_differences:
            self.gap('sheet-backend-difference', f'Scrapes data rows differ between public and backend: {body_differences[:5]}')
        self.gap('header-difference', 'The public Scrapes header has a Nickname column that holds no data and shifts the headings one place; '
                 'the backend header has Link in column O. Data rows are identical, so nickname is null for every game-stat row.')
        link_rows = sorted(tabs.cell_position(c)[0] for c in links if c.startswith('O'))
        link_rows = [r for r in link_rows if r >= SCRAPES_FIRST_ROW]
        self.game_blocks = []
        first_mon_row = next((r for r in range(SCRAPES_FIRST_ROW, len(grid)) if cell(grid, r, SCRAPES_POKEMON)), None)
        if link_rows and first_mon_row is not None and first_mon_row < link_rows[0]:
            self.gap('game-without-link', f'Scrapes rows from {first_mon_row + 1} have no replay link above them',
                     self.backend.source('Scrapes', first_mon_row, SCRAPES_POKEMON))
        for index, start in enumerate(link_rows):
            end = link_rows[index + 1] if index + 1 < len(link_rows) else len(grid)
            rows = [r for r in range(start, end) if cell(grid, r, SCRAPES_POKEMON)]
            url = links[tabs.cell_name(start, SCRAPES_LINK)]
            self.game_blocks.append({'start': start, 'rows': rows, 'url': url})
        self.stats = []
        self.map_games(grid)
        self.read_pastes(grid)

    def candidate_coverage(self, match, names):
        owned = {p['name'] for trainer in match['trainers'] for p in self.roster_by_trainer.get(trainer, [])}
        covered = sum(1 for n in names if n in owned or MEGA_PREFIX + n in owned)
        return covered

    def map_games(self, grid):
        self.game_for_match = collections.defaultdict(list)
        self.game_rows = {}
        odd_names = collections.defaultdict(list)
        seen_urls = collections.Counter(b['url'] for b in self.game_blocks)
        for block in self.game_blocks:
            names = [cell(grid, r, SCRAPES_POKEMON) for r in block['rows']]
            weeks = {number(cell(grid, r, SCRAPES_WEEK)) for r in block['rows']}
            source = self.backend.source('Scrapes', block['start'], SCRAPES_LINK)
            label = next(iter(weeks)) if len(weeks) == 1 else None
            if len(weeks) != 1:
                self.gap('game-week-inconsistent', f'Scrapes game at row {block["start"] + 1} carries weeks {sorted(w for w in weeks if w is not None)}', source)
            if not block['url'].startswith(REPLAY_PREFIX):
                self.gap('not-a-replay-link', f'Scrapes game at row {block["start"] + 1} links {block["url"]}, which is not a replay URL', source)
            if seen_urls[block['url']] > 1:
                self.gap('duplicate-replay-link', f'{block["url"]} appears {seen_urls[block["url"]]} times in Scrapes', source)
            if len(block['rows']) != EXPECTED_ROWS_PER_GAME:
                self.gap('game-row-count', f'Scrapes game at row {block["start"] + 1} has {len(block["rows"])} Pokemon rows, not {EXPECTED_ROWS_PER_GAME}', source)
            scored = [(self.candidate_coverage(m, names), m) for m in self.matches]
            same_week = [(c, m) for c, m in scored if m['week'] == label]
            best_here = max((c for c, _ in same_week), default=0)
            chosen = None
            if best_here >= MIN_COVERED_ROWS:
                chosen = max(same_week, key=lambda item: (item[0], -len(self.game_for_match[id(item[1])])))[1]
                ties = [m for c, m in same_week if c == best_here]
                if len(ties) > 1:
                    self.gap('ambiguous-game', f'Scrapes game at row {block["start"] + 1} fits {len(ties)} week {label} matches equally', source)
            else:
                best_any = max(scored, key=lambda item: item[0])
                if best_any[0] >= MIN_COVERED_ROWS:
                    chosen = best_any[1]
                    self.gap('game-week-mismatch',
                             f'Scrapes game at row {block["start"] + 1} is labelled week {label} but its rosters are those of the week {chosen["week"]} '
                             f'match {chosen["trainers"][0]} v {chosen["trainers"][1]}: attached to that match (no week {label} match has these rosters)', source)
            if chosen is None:
                self.gap('game-without-match', f'Scrapes game at row {block["start"] + 1} (week {label}) maps to no match', source)
            else:
                owned = {p['name'] for trainer in chosen['trainers'] for p in self.roster_by_trainer.get(trainer, [])}
                odd = [n for n in names if n not in owned]
                for name in sorted(set(odd)):
                    odd_names[name].append((block['start'], chosen, source))
                self.game_rows[block['url']] = (chosen, block['rows'])
                chosen['replays'].append({'url': block['url'], 'source': source})
                self.game_for_match[id(chosen)].append(block['url'])
            for r in block['rows']:
                entry = {'replayUrl': block['url'], 'week': number(cell(grid, r, SCRAPES_WEEK)),
                         'pokemon': cell(grid, r, SCRAPES_POKEMON), 'nickname': None}
                for key, column in SCRAPES_STATS.items():
                    entry[key] = number(cell(grid, r, column))
                entry['source'] = self.backend.source('Scrapes', r, SCRAPES_POKEMON)
                self.stats.append(entry)
        for name, games in odd_names.items():
            where = '; '.join(f'row {start + 1} week {m["week"]} {m["trainers"][0]} v {m["trainers"][1]}' for start, m, _ in games)
            mega = all(
                MEGA_PREFIX + name in {p['name'] for trainer in m['trainers'] for p in self.roster_by_trainer[trainer]}
                for _, m, _ in games)
            reading = (f'the roster holds "{MEGA_PREFIX}{name}", so it is assumed to be that Pokemon read before it Mega Evolved'
                       if mega else 'it is not a Mega alias of any rostered name, so the Pokemon it belongs to is unresolved by name')
            self.gap('game-pokemon-name',
                     f'Scrapes names "{name}" in {len(games)} game(s) but it is on neither exact roster of the match ({where}); {reading}; no name is rewritten',
                     games[0][2])
        for match in self.matches:
            count = len(match['replays'])
            names = f'{match["trainers"][0]} ({match["home"]}) v {match["trainers"][1]} ({match["away"]})'
            if count == 0:
                self.gap('missing-replay', f'Week {match["week"]} {names} has no Scrapes link', match['source'])
            elif count > 1:
                self.gap('multiple-replays', f'Week {match["week"]} {names} has {count} Scrapes games', match['source'])
        self.pool_check('game stats', [s['pokemon'] for s in self.stats])

    def read_pastes(self, grid):
        links = self.backend.links('Scrapes')
        self.pastes = []
        self.paste_rows = 0
        for row in range(SCRAPES_FIRST_ROW, len(grid)):
            trainer = cell(grid, row, SCRAPES_PASTE_TRAINER)
            if not trainer:
                continue
            self.paste_rows += 1
            self.remember_trainer(trainer)
            week = number(cell(grid, row, SCRAPES_PASTE_WEEK))
            url = cell(grid, row, SCRAPES_PASTE_URL)
            source = self.backend.source('Scrapes', row, SCRAPES_PASTE_URL)
            if not url:
                self.gap('missing-paste', f'{trainer} week {week} has no team paste', source)
                continue
            if not url.startswith(PASTE_PREFIX) or links.get(tabs.cell_name(row, SCRAPES_PASTE_URL), url) != url:
                self.gap('not-a-paste-link', f'{trainer} week {week} paste cell holds {url}', source)
            self.pastes.append({'trainer': trainer, 'week': week, 'url': url, 'source': source})

    def read_team_tabs(self):
        for team in self.teams:
            abbreviation = team['abbreviation']
            if abbreviation not in self.public.tabs():
                self.gap('missing-team-tab', f'no {abbreviation} tab on the public sheet')
                continue
            grid = self.public.values(abbreviation)
            old_row = next((r for r in range(len(grid)) if TEAM_TAB_OLD_MARKER in grid[r]), len(grid))
            author = next((cell(grid, r, c)[len(TEAM_TAB_AUTHOR_PREFIX):] for r in range(TEAM_TAB_AUTHOR_SEARCH_ROWS)
                           for c in range(len(grid[r])) if cell(grid, r, c).startswith(TEAM_TAB_AUTHOR_PREFIX)), None)
            if author:
                self.remember_trainer(author)
            current, old = set(), set()
            for row in range(len(grid)):
                for label_column, name_column in TEAM_TAB_SLOTS:
                    if cell(grid, row, label_column) in TIERS and cell(grid, row, name_column):
                        (old if row > old_row else current).add(cell(grid, row, name_column))
            trainer = team['trainer']
            swap = next((t for t in self.transactions if t['trainer'] == trainer and t['kind'] == 'ranch-swap'), None)
            draft = {p['name'] for p in self.roster_by_trainer.get(trainer, [])}
            expected_current, expected_old = set(draft), set()
            if swap:
                expected_current = (draft - {swap['removed']}) | {swap['added']}
                expected_old = {swap['removed']}
            if {squash(n) for n in current} != {squash(n) for n in expected_current} or {squash(n) for n in old} != {squash(n) for n in expected_old}:
                self.gap('team-tab-difference', f'{abbreviation} tab shows {sorted(current)} with old {sorted(old)}, '
                         f'but Draft plus Results swap gives {sorted(expected_current)} with old {sorted(expected_old)}')
            if swap:
                spelled = next((n for n in current if squash(n) == squash(swap['addedName'])), None)
                if spelled is not None and spelled != swap['added']:
                    self.gap('name-spelling', f'{abbreviation} tab spells the ranch replacement "{spelled}", Results spells it "{swap["added"]}"')

    def read_extras(self):
        self.extra['banned'] = {
            'note': 'Pokedex tier X (not draftable); the Tier List tab "Banned" column lists the same mons.',
            'pokemon': [b['name'] for b in self.banned], 'source': self.backend.source('Pokedex', 0, POKEDEX_TIER)}
        self.extra['weekDates'] = self.week_dates
        todo = self.public.values('TODO')
        counts = {tier: sum(1 for r in range(len(todo)) if cell(todo, r, index + 1)) for index, tier in enumerate(TIERS)}
        undrafted = {tier: len([e for e in self.pool if e['tier'] == tier]) - sum(1 for p in self.events if p['tier'] == tier) for tier in TIERS}
        self.check('TODO tier columns equal the undrafted pool', counts == undrafted, f'{counts} vs {undrafted}')
        self.extra['todoTab'] = {
            'description': 'Public TODO is not a to-do list: columns B to E are formulas listing the Tier List mons whose Drafted? cell '
                           'is empty, one column per tier S, A, B, C, so it is the undrafted pool. ' + TODO_RANDOM_PICKER_NOTE + '.',
            'undraftedCounts': counts, 'backendTodoRows': len(self.backend.values('TODO')),
            'source': self.public.source('TODO', 0, 1)}
        self.extra['draftStatistics'] = {'note': 'Draft Statistics (picks, rejections, insta-locks, Tera frequencies) is #N/A for every cell: no draft log exists for this season.'}
        self.extra['unusedTabs'] = {'note': 'Nicknames, backend Results and backend TODO are empty templates (backend Results rows are #REF! with no scores); '
                                    'Stat Leaders, Type Analysis, Team Sheet and Team Sheet Book are formula views of the data above.'}
        self.extra['noMentions'] = 'No captains, trades, free agency, hall of fame or MVP data was found in any tab; the only roster change is the ranch swap under transactions.'

    def finish_trainer_names(self):
        for team in self.teams:
            names = self.spellings.get(team['trainer'].casefold(), set())
            others = sorted(n for n in names if n != team['trainer'])
            username = self.discord.get(team['trainer'])
            team['otherNames'] = others
            team['discordUsername'] = username
            if username and username not in others and not self.spelled_like(team['trainer'], username):
                team['otherNames'].append(username)
        for team in self.teams:
            if not team['discordUsername']:
                self.gap('missing-discord-username', f'{team["trainer"]} has no Bot row')

    def validate(self):
        pool_counts = collections.Counter(e['tier'] for e in self.pool)
        rules = {r['tier']: r['slotsPerTeam'] for r in self.tier_rules}
        full = all(collections.Counter(p['tier'] for p in picks) == collections.Counter(rules)
                   for picks in self.roster_by_trainer.values())
        self.check('every team has a full roster under the tier rules', full and len(self.roster_by_trainer) == len(self.teams), str(rules))
        self.pool_check('rosters', [p['name'] for r in self.rosters for p in r['pokemon']])
        wins, losses = collections.Counter(), collections.Counter()
        for match in self.matches:
            if match['homeScore'] is None or match['awayScore'] is None or match['homeScore'] == match['awayScore']:
                continue
            winner, loser = (match['home'], match['away']) if match['homeScore'] > match['awayScore'] else (match['away'], match['home'])
            wins[winner] += 1
            losses[loser] += 1
        wl_ok = True
        for standing in self.standings:
            abbreviation = standing['abbreviation']
            if (wins[abbreviation], losses[abbreviation]) != (standing['wins'], standing['losses']):
                wl_ok = False
                self.gap('standings-difference', f'{abbreviation} standings {standing["wins"]}-{standing["losses"]}, matches give {wins[abbreviation]}-{losses[abbreviation]}', standing['source'])
        self.check('standings W-L recomputed from matches', wl_ok and len(self.standings) == len(self.teams), '')
        kills, deaths = collections.Counter(), collections.Counter()
        for match in self.matches:
            kills[match['home']] += TEAM_SIZE - match['awayScore']
            kills[match['away']] += TEAM_SIZE - match['homeScore']
            deaths[match['home']] += TEAM_SIZE - match['homeScore']
            deaths[match['away']] += TEAM_SIZE - match['awayScore']
        table_ok = all((self.results_table[a]['kills'], self.results_table[a]['deaths']) == (kills[a], deaths[a]) for a in self.results_table)
        table_differences = [a for a in self.results_table if (self.results_table[a]['kills'], self.results_table[a]['deaths']) != (kills[a], deaths[a])]
        self.check('Results side table cached K/D equal its formulas applied to the match scores', table_ok,
                   f'{len(table_differences)} teams differ, e.g. ' + ', '.join(
                       f'{a} table {self.results_table[a]["kills"]}/{self.results_table[a]["deaths"]} against {kills[a]}/{deaths[a]}'
                       for a in table_differences[:3]))
        kd_differences = [s for s in self.standings if (s['kills'], s['deaths']) != (kills[s['abbreviation']], deaths[s['abbreviation']])]
        self.check('Main standings K/D equal the score-derived K/D', not kd_differences, f'{len(kd_differences)} teams differ')
        for standing in kd_differences:
            a = standing['abbreviation']
            self.gap('standings-kd-difference', f'{a}: Main K/D {standing["kills"]}/{standing["deaths"]}, K/D derived from the Results scores '
                     f'{kills[a]}/{deaths[a]} (Results side table {self.results_table[a]["kills"]}/{self.results_table[a]["deaths"]}); '
                     'Main K/D are typed values', standing['source'])
        diff_bad = [s for s in self.standings if s['diff'] != s['kills'] - s['deaths']]
        self.check('Main diff equals its own K minus D', not diff_bad, str([s['abbreviation'] for s in diff_bad]))
        urls = [r['url'] for m in self.matches + self.playoff_matches for r in m['replays']]
        self.check('every match replay URL is unique', len(urls) == len(set(urls)), f'{len(urls) - len(set(urls))} repeated')
        self.check_survivors()
        block_urls = [b['url'] for b in self.game_blocks]
        used = {r['url'] for m in self.matches for r in m['replays']}
        self.check('every Scrapes game maps to exactly one match', len(used) == len(block_urls) == len(set(block_urls)), f'{len(used)} of {len(block_urls)}')
        multi = [m for m in self.matches if len(m['replays']) > 1]
        self.check('every match has at most one Scrapes game', not multi, str(len(multi)))
        no_game = [m for m in self.matches if not m['replays']]
        self.check('every match has a Scrapes game', not no_game, ', '.join(f'wk{m["week"]} {m["home"]}v{m["away"]}' for m in no_game))
        playoff_gap = [m for m in self.playoff_matches if not m['replays']]
        self.check('every playoff game has a replay', not playoff_gap, str(len(playoff_gap)))
        self.check('every ranch replacement is a pool Pokemon (spelling aside)',
                   all(t['addedPoolName'] for t in self.transactions if t['kind'] == 'ranch-swap'), '')
        self.pool_counts = pool_counts

    def check_survivors(self):
        grid = self.backend.values('Scrapes')
        bad = []
        for url, (match, rows) in self.game_rows.items():
            home_owned = {p['name'] for p in self.roster_by_trainer[match['trainers'][0]]}
            away_owned = {p['name'] for p in self.roster_by_trainer[match['trainers'][1]]}
            survivors = [0, 0]
            for row in rows:
                name = cell(grid, row, SCRAPES_POKEMON)
                alive = number(cell(grid, row, SCRAPES_STATS['deaths'])) == 0
                if not alive:
                    continue
                side = 0 if name in home_owned or (name not in away_owned and MEGA_PREFIX + name in home_owned) else 1
                survivors[side] += 1
            if tuple(survivors) != (match['homeScore'], match['awayScore']):
                bad.append(match)
                self.gap('score-differs-from-scrapes',
                         f'Week {match["week"]} {match["trainers"][0]} {match["homeScore"]}-{match["awayScore"]} {match["trainers"][1]} on the sheet, '
                         f'but the Scrapes rows of {url.rsplit("/", 1)[-1]} leave {survivors[0]}-{survivors[1]} Pokemon with 0 deaths',
                         match['source'])
        self.check("winner score equals the survivors in the match's Scrapes game", not bad, str(len(bad)))

    def document(self):
        seeds = self.derive_seeds()
        matches = []
        for match in self.matches:
            matches.append({k: v for k, v in match.items() if k != 'trainers'})
        matches += self.playoff_matches
        transactions = [{'kind': t['kind'], 'week': t['week'], 'detail': t['detail'], 'source': t['source'],
                         **{k: v for k, v in t.items() if k not in ('kind', 'week', 'detail', 'source')}} for t in self.transactions]
        return {
            'schema': SCHEMA, 'slug': SLUG, 'name': NAME, 'weeks': self.weeks,
            'tierRules': self.tier_rules,
            'teams': [{k: team[k] for k in ('trainer', 'team', 'abbreviation', 'colour', 'quote', 'otherNames', 'discordUsername', 'source')}
                      for team in self.teams],
            'pool': self.pool,
            'draft': {'orderKnown': False, 'events': self.events, 'notes': self.draft_notes},
            'rosters': self.rosters,
            'transactions': transactions,
            'matches': matches,
            'pastes': self.pastes,
            'standings': self.standings,
            'playoffs': {'teams': PLAYOFF_TEAMS, 'bestOf': PLAYOFF_BEST_OF, 'seeds': seeds, 'notes': self.playoff_notes},
            'sheetGameStats': self.stats,
            'extra': self.extra,
            'gaps': self.gaps,
        }


def number_or_text(text):
    try:
        return round(float(text), 6)
    except ValueError:
        return text


def same_value(left, right):
    return left == right or number_or_text(left) == number_or_text(right)


def summary(document, sheet):
    matches = collections.Counter(m['stage'] for m in document['matches'])
    pool = collections.Counter(e['tier'] for e in document['pool'])
    replays = sum(len(m['replays']) for m in document['matches'])
    picks = sum(1 for e in document['draft']['events'] if e['kind'] == 'pick')
    passes = sum(1 for e in document['draft']['events'] if e['kind'] == 'pass')
    print(f'teams {len(document["teams"])}, pool {len(document["pool"])} {dict(sorted(pool.items()))}, picks {picks}, passes {passes}')
    print(f'matches {dict(matches)}, replays {replays}, pastes {len(document["pastes"])} (of {sheet.paste_rows} rows), '
          f'game-stat rows {len(document["sheetGameStats"])}, transactions {len(document["transactions"])}, gaps {len(document["gaps"])}')
    print('gaps by kind: ' + ', '.join(f'{k} {v}' for k, v in sorted(collections.Counter(g['kind'] for g in document['gaps']).items())))
    failed = 0
    for label, ok, detail in sheet.checks:
        failed += 0 if ok else 1
        print(f'{"PASS" if ok else "FAIL"}  {label}' + ('' if ok or not detail else f'  [{detail}]'))
    print(f'{len(sheet.checks) - failed} of {len(sheet.checks)} checks passed; every failure is recorded in gaps')


def main():
    sheet = Sheet()
    document = sheet.build()
    folder = paths.season_dir(SLUG)
    os.makedirs(folder, exist_ok=True)
    with open(os.path.join(folder, OUTPUT), 'w', encoding='utf-8', newline='\n') as f:
        json.dump(document, f, ensure_ascii=False, indent=2)
        f.write('\n')
    summary(document, sheet)


if __name__ == '__main__':
    main()
