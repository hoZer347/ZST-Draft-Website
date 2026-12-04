import os
import unittest

import assemble
import replay_facts
import species
from season_sources import Gaps
from support import DataRootCase

ALICE, BOB = 'u1', 'u2'
POOL = ('Pikachu', 'Snorlax', 'Gengar', 'Blissey', 'Eevee')
EARLY, LATE = '2024-10-01T00:00:00Z', '2024-10-02T00:00:00Z'


def swap(team, user, dropped, added, when, certainty=assemble.CONFIRMED):
    return {'team': team, 'userId': user, 'dropped': dropped, 'added': added, 'tier': 'C', 'teraType': None,
            'at': when, 'certainty': certainty, 'source': 'https://discord.test/1', 'note': 'seen in a later replay'}


class FakeSeason:
    def __init__(self, swaps=(), sheet_rosters=None):
        self.gaps = Gaps()
        self.swaps = {'swaps': list(swaps)}
        self.team_of = {ALICE: 'AAA', BOB: 'BBB'}
        self.teams = {'AAA': {}, 'BBB': {}}
        self.names = {species.to_id(name): name for name in POOL}
        self.sheet = {
            'teams': [{'trainer': 'Alice', 'abbreviation': 'AAA', 'otherNames': ['alice k']},
                      {'trainer': 'Bob', 'abbreviation': 'BBB'}],
            'rosters': [{'trainer': trainer, 'pokemon': [{'name': name} for name in names]}
                        for trainer, names in (sheet_rosters or {}).items()],
        }

    def resolve(self, name):
        return self.names.get(species.to_id(name))

    def details(self, section):
        return [gap['detail'] for gap in self.gaps.items if gap['section'] == section]


def draft():
    return {'picks': [{'team': 'AAA', 'pokemon': 'Pikachu'}, {'team': 'AAA', 'pokemon': 'Snorlax'},
                      {'team': 'BBB', 'pokemon': 'Gengar'}, {'team': 'BBB', 'pokemon': 'Blissey'}]}


class SwapTests(unittest.TestCase):
    def test_swaps_run_in_time_order_under_pool_names(self):
        season = FakeSeason([swap('BBB', BOB, 'gengar', 'Pikachu', LATE), swap('AAA', ALICE, 'pikachu', 'Eevee', EARLY)])

        swaps = assemble.swaps_of(season, draft())

        self.assertEqual([(s['team'], s['dropped'], s['added'], s['at']) for s in swaps],
                         [('AAA', 'Pikachu', 'Eevee', EARLY), ('BBB', 'Gengar', 'Pikachu', LATE)])
        self.assertEqual([s['takenFrom'] for s in swaps], [None, None])

    def test_a_mon_taken_while_another_team_still_holds_it_says_whose_it_was(self):
        season = FakeSeason([swap('AAA', ALICE, 'Pikachu', 'Gengar', EARLY)])

        self.assertEqual(assemble.swaps_of(season, draft())[0]['takenFrom'], 'BBB')

    def test_dropping_a_mon_the_team_does_not_hold_stops_the_build(self):
        season = FakeSeason([swap('AAA', ALICE, 'Gengar', 'Eevee', EARLY)])

        with self.assertRaises(ValueError):
            assemble.swaps_of(season, draft())

    def test_a_swap_for_a_team_that_is_not_the_coachs_stops_the_build(self):
        season = FakeSeason([swap('AAA', BOB, 'Pikachu', 'Eevee', EARLY)])

        with self.assertRaises(ValueError):
            assemble.swaps_of(season, draft())

    def test_a_mon_the_pool_does_not_know_stops_the_build(self):
        season = FakeSeason([swap('AAA', ALICE, 'Pikachu', 'Missingno', EARLY)])

        with self.assertRaises(ValueError):
            assemble.swaps_of(season, draft())

    def test_an_inferred_swap_is_imported_and_reported(self):
        season = FakeSeason([swap('AAA', ALICE, 'Pikachu', 'Eevee', EARLY, certainty='inferred')])

        self.assertEqual(len(assemble.swaps_of(season, draft())), 1)
        self.assertEqual(len(season.details(assemble.SWAPS)), 1)


class RosterCheckTests(unittest.TestCase):
    def test_a_sheet_roster_equal_to_the_draft_says_nothing(self):
        season = FakeSeason(sheet_rosters={'alice k': ['pikachu', 'Snorlax'], 'Bob': ['Gengar', 'Blissey']})

        assemble.check_rosters(season, draft(), [])

        self.assertEqual(season.gaps.items, [])

    def test_a_sheet_that_already_shows_a_swap_is_explained_by_it(self):
        season = FakeSeason(sheet_rosters={'Alice': ['Eevee', 'Snorlax'], 'Bob': ['Gengar', 'Blissey']})

        assemble.check_rosters(season, draft(), [{'team': 'AAA', 'dropped': 'Pikachu', 'added': 'Eevee'}])

        self.assertEqual(season.gaps.items, [])

    def test_a_difference_no_swap_explains_is_reported(self):
        season = FakeSeason(sheet_rosters={'Alice': ['Eevee', 'Snorlax'], 'Bob': ['Gengar', 'Blissey']})

        assemble.check_rosters(season, draft(), [])

        self.assertEqual(len(season.details(assemble.DRAFT)), 1)
        self.assertIn("['Pikachu']", season.details(assemble.DRAFT)[0])


class ReplayFolderTests(DataRootCase):
    def cached(self, replay_id):
        for extension in assemble.REPLAY_EXTENSIONS:
            path = replay_facts.cache_path(replay_id, extension)
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, 'w', encoding='utf-8') as f:
                f.write(replay_id + extension)

    def test_replays_are_laid_out_by_what_they_were_and_a_rerun_clears_what_is_no_longer_wanted(self):
        season = FakeSeason()
        season.dir = os.path.join(self.root, 'seasons', 'test-1')
        for replay_id in ('regular-1', 'playoff-1', 'remake-1', 'stale-1'):
            self.cached(replay_id)
        stale = os.path.join(season.dir, assemble.REPLAYS, 'regular-season', 'stale-1.json')
        os.makedirs(os.path.dirname(stale))
        with open(stale, 'w', encoding='utf-8') as f:
            f.write('from an earlier run')
        rows = [{'replayId': 'regular-1', 'stage': 'regular'}, {'replayId': 'playoff-1', 'stage': 'playoff'},
                {'replayId': None, 'stage': 'regular'}]
        extras = [{'replayId': 'remake-1', 'folder': 'remakes'}, {'replayId': 'dead-1', 'folder': None}]

        placed = assemble.copy_replays(season, rows, extras)

        self.assertEqual(placed, {'regular-1': 'replays/regular-season/regular-1.json',
                                  'playoff-1': 'replays/playoffs/playoff-1.json',
                                  'remake-1': 'replays/remakes/remake-1.json'})
        found = sorted(os.path.relpath(os.path.join(folder, name), season.dir).replace(os.sep, '/')
                       for folder, _, names in os.walk(season.dir) for name in names)
        self.assertEqual(found, sorted(f'replays/{folder}/{replay_id}{extension}'
                                       for folder, replay_id in (('regular-season', 'regular-1'),
                                                                 ('playoffs', 'playoff-1'), ('remakes', 'remake-1'))
                                       for extension in assemble.REPLAY_EXTENSIONS))

    def test_a_source_reads_as_its_cell_or_its_link(self):
        cell = {'kind': 'sheet', 'book': 'sheet', 'tab': 'Results', 'cell': 'A2'}

        self.assertEqual(assemble.source_text(cell), ' (sheet sheet, tab Results, cell A2)')
        self.assertEqual(assemble.source_text({'kind': 'discord', 'url': 'https://discord.test/1'}),
                         ' (https://discord.test/1)')
        self.assertEqual(assemble.source_text('https://discord.test/2'), ' (https://discord.test/2)')
        self.assertEqual(assemble.source_text(None), '')


if __name__ == '__main__':
    unittest.main()
