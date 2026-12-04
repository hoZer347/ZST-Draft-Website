import unittest

import season_matches
from season_sources import Gaps
from support import DataRootCase, log_of

REPLAY_SITE = 'https://replay.pokemonshowdown.com/'
ALPHA_MONS = ['Pikachu', 'Snorlax']
BETA_MONS = ['Gengar', 'Blissey']
ALICE = ('Alice', ALPHA_MONS)
BOB = ('Bob', BETA_MONS)
SHEET_CELL = {'kind': 'sheet', 'book': 'sheet', 'tab': 'Results', 'cell': 'A2'}
UPLOADED = 1700000000


class FakeSeason:
    def __init__(self, matches, posts=None):
        self.gaps = Gaps()
        self.sheet = {'weeks': 3, 'matches': matches}
        self.timeline = {'playoffs': {'series': []}}
        self.posts = posts or {}
        self.teams = {'AAA': {}, 'BBB': {}}
        self.sprites = {name: name.lower() for name in ALPHA_MONS + BETA_MONS + ['Eevee', 'M-Gengar']}
        self.sprites['M-Gengar'] = 'gengar-mega'
        self.coach_of = {'AAA': 'alice-id', 'BBB': 'bob-id'}
        self.showdown = {'alice': 'alice-id', 'bob': 'bob-id', 'carol': 'carol-id'}
        self.names = {'alice-id': 'alice', 'bob-id': 'bob', 'carol-id': 'carol'}

    def username(self, person_id):
        return self.names[person_id]

    def gaps_in(self, section):
        return [gap['detail'] for gap in self.gaps.items if gap['section'] == section]


def sheet_match(week, home, away, score, *replay_ids):
    return {'stage': 'regular', 'week': week, 'home': home, 'away': away, 'homeScore': score[0], 'awayScore': score[1],
            'replays': [{'url': REPLAY_SITE + replay_id, 'source': SHEET_CELL} for replay_id in replay_ids],
            'source': SHEET_CELL}


def discord_post(replay_id):
    return {'id': replay_id, 'idKind': 'showdown', 'posts': [{
        'channel': 'replays', 'messageUrl': 'https://discord.test/replays/' + replay_id,
        'postedAt': '2024-07-07T00:00:00+00:00', 'author': 'alice'}]}


def draft_of(alpha=ALPHA_MONS, beta=BETA_MONS):
    return {'picks': [{'team': 'AAA', 'pokemon': mon} for mon in alpha] + [{'team': 'BBB', 'pokemon': mon} for mon in beta]}


class RosterTests(unittest.TestCase):
    def test_a_team_holds_every_mon_it_drafted_or_swapped_in_under_name_and_sprite(self):
        season = FakeSeason([])

        rosters = season_matches.rosters(season, draft_of(), [{'team': 'BBB', 'added': 'Eevee'}])

        self.assertEqual(rosters['AAA'], {'pikachu': 'Pikachu', 'snorlax': 'Snorlax'})
        self.assertEqual(rosters['BBB'], {'gengar': 'Gengar', 'blissey': 'Blissey', 'eevee': 'Eevee'})

    def test_two_mons_of_one_species_on_a_team_are_reported_as_one_a_replay_cannot_tell_apart(self):
        season = FakeSeason([])

        season_matches.rosters(season, draft_of(beta=['Gengar', 'M-Gengar']), [])

        self.assertEqual(len(season.gaps_in(season_matches.REGULAR)), 1)


class RegularSeasonTests(DataRootCase):
    def games(self, matches, posts=None):
        season = FakeSeason(matches, posts)
        games = season_matches.Games(season, season_matches.rosters(season, draft_of(), []))
        games.regular()
        return season, games.rows

    def test_a_linked_replay_decides_the_match_with_home_and_away_found_by_roster(self):
        self.replay('gen9test-1', log_of(BOB, ALICE, winner='Alice', fainted=['p1']), UPLOADED)

        season, rows = self.games([sheet_match(1, 'AAA', 'BBB', (2, 1), 'gen9test-1')])

        row = rows[0]
        self.assertEqual((row['result'], row['homeScore'], row['awayScore']), (season_matches.HOME_WIN, 2, 1))
        self.assertEqual((row['replayId'], row['replayUrl']), ('gen9test-1', REPLAY_SITE + 'gen9test-1'))
        self.assertEqual(row['playedAt'], '2023-11-14T22:13:20Z')
        self.assertEqual(row['homePlayer'], {'id': 'alice-id', 'name': 'Alice'})
        self.assertEqual(row['awayPlayer'], {'id': 'bob-id', 'name': 'Bob'})
        self.assertEqual(season.gaps.items, [])

    def test_the_replay_wins_over_a_sheet_that_disagrees_and_the_difference_is_reported(self):
        self.replay('gen9test-1', log_of(ALICE, BOB, winner='Bob', fainted=['p1', 'p1']), UPLOADED)

        season, rows = self.games([sheet_match(1, 'AAA', 'BBB', (2, 0), 'gen9test-1')])

        self.assertEqual((rows[0]['result'], rows[0]['homeScore'], rows[0]['awayScore']), (season_matches.AWAY_WIN, 0, 2))
        self.assertEqual(len(season.gaps_in(season_matches.SHEET)), 1)

    def test_someone_elses_showdown_name_credits_the_game_to_them_and_says_so(self):
        self.replay('gen9test-1', log_of(('Carol', ALPHA_MONS), BOB, winner='Carol', fainted=['p2']), UPLOADED)

        season, rows = self.games([sheet_match(1, 'AAA', 'BBB', (2, 1), 'gen9test-1')])

        self.assertEqual(rows[0]['homePlayer'], {'id': 'carol-id', 'name': 'Carol'})
        self.assertEqual(len(season.gaps_in(season_matches.PEOPLE)), 1)

    def test_an_unknown_showdown_name_leaves_the_player_to_the_coach(self):
        self.replay('gen9test-1', log_of(('Stranger', ALPHA_MONS), BOB, winner='Bob', fainted=['p1', 'p1']), UPLOADED)

        season, rows = self.games([sheet_match(1, 'AAA', 'BBB', (0, 2), 'gen9test-1')])

        self.assertEqual(rows[0]['homePlayer'], {'id': None, 'name': 'Stranger'})
        self.assertEqual(len(season.gaps_in(season_matches.PEOPLE)), 1)

    def test_a_replay_between_other_teams_is_not_this_match(self):
        self.replay('gen9test-1', log_of(('Dan', ['Mew', 'Ditto']), BOB, winner='Bob'), UPLOADED)

        season, rows = self.games([sheet_match(1, 'AAA', 'BBB', (0, 2), 'gen9test-1')])

        self.assertIsNone(rows[0]['replayId'])
        self.assertEqual(rows[0]['result'], season_matches.AWAY_WIN)
        self.assertTrue(any('not to this match' in detail for detail in season.gaps_in(season_matches.REGULAR)))

    def test_a_dead_link_falls_back_to_the_sheets_result_without_a_replay(self):
        season, rows = self.games([sheet_match(1, 'AAA', 'BBB', (3, 0), 'gen9test-dead')])

        row = rows[0]
        self.assertEqual((row['result'], row['homeScore'], row['awayScore'], row['replayId']),
                         (season_matches.HOME_WIN, 3, 0, None))
        self.assertTrue(any('dead link' in detail for detail in season.gaps_in(season_matches.REGULAR)))

    def test_the_only_discord_replay_between_two_teams_stands_in_for_a_missing_link(self):
        self.replay('gen9test-7', log_of(ALICE, BOB, winner='Alice', fainted=['p2', 'p2']), UPLOADED)

        season, rows = self.games([sheet_match(2, 'AAA', 'BBB', (2, 0))], {'gen9test-7': discord_post('gen9test-7')})

        row = rows[0]
        self.assertEqual((row['result'], row['replayId']), (season_matches.HOME_WIN, 'gen9test-7'))
        self.assertEqual(row['note'], 'replay found in Discord, not linked on the sheet')
        self.assertEqual(row['sources'][-1]['url'], 'https://discord.test/replays/gen9test-7')
        self.assertEqual(len(season.gaps_in(season_matches.REGULAR)), 1)

    def test_two_discord_replays_between_the_teams_are_too_many_to_choose_from(self):
        for replay_id in ('gen9test-7', 'gen9test-8'):
            self.replay(replay_id, log_of(ALICE, BOB, winner='Alice', fainted=['p2', 'p2']), UPLOADED)
        posts = {replay_id: discord_post(replay_id) for replay_id in ('gen9test-7', 'gen9test-8')}

        season, rows = self.games([sheet_match(2, 'AAA', 'BBB', (2, 0))], posts)

        self.assertIsNone(rows[0]['replayId'])
        self.assertTrue(any('none chosen' in detail for detail in season.gaps_in(season_matches.REGULAR)))

    def test_a_replay_already_used_for_one_match_is_not_offered_to_another(self):
        self.replay('gen9test-7', log_of(ALICE, BOB, winner='Alice', fainted=['p2', 'p2']), UPLOADED)

        _, rows = self.games([sheet_match(1, 'AAA', 'BBB', (2, 0)), sheet_match(2, 'BBB', 'AAA', (0, 2))],
                             {'gen9test-7': discord_post('gen9test-7')})

        self.assertEqual([row['replayId'] for row in rows], ['gen9test-7', None])

    def test_a_match_nobody_played_scored_level_has_no_result(self):
        season, rows = self.games([sheet_match(3, 'AAA', 'BBB', (0, 0))])

        self.assertIsNone(rows[0]['result'])
        self.assertTrue(any('double' in detail for detail in season.gaps_in(season_matches.REGULAR)))

    def test_a_tie_in_the_replay_is_a_draw(self):
        self.replay('gen9test-1', log_of(ALICE, BOB, fainted=['p1', 'p1', 'p2', 'p2'], extra=['|tie']), UPLOADED)

        _, rows = self.games([sheet_match(1, 'AAA', 'BBB', (0, 0), 'gen9test-1')])

        self.assertEqual((rows[0]['result'], rows[0]['homeScore'], rows[0]['awayScore']), (season_matches.DRAW, 0, 0))


if __name__ == '__main__':
    unittest.main()
