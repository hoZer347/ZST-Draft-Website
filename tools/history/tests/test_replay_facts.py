import unittest

import replay_facts
from support import DataRootCase, log_of

ALICE = ('Alice', ['Pikachu', 'Snorlax'])
BOB = ('Bob', ['Gengar', 'Blissey'])
ROSTERS = {
    'AAA': {'pikachu': 'Pikachu', 'snorlax': 'Snorlax'},
    'BBB': {'gengar': 'Gengar', 'blissey': 'Blissey'},
}
UPLOADED = 1700000000
UPLOADED_TEXT = '2023-11-14T22:13:20Z'


class ParseLogTests(unittest.TestCase):
    def test_it_reads_who_played_what_they_brought_and_who_won(self):
        facts = replay_facts.parse_log(log_of(ALICE, BOB, winner='Alice', fainted=['p2']))

        self.assertEqual(facts['players'], {'p1': 'Alice', 'p2': 'Bob'})
        self.assertEqual(facts['brought'], {'p1': ['Pikachu', 'Snorlax'], 'p2': ['Gengar', 'Blissey']})
        self.assertEqual(facts['remaining'], {'p1': 2, 'p2': 1})
        self.assertEqual((facts['winner'], facts['winnerSide']), ('Alice', 'p1'))
        self.assertEqual((facts['tie'], facts['forfeit'], facts['inactivity']), (False, False, False))

    def test_the_winner_is_matched_to_a_side_whatever_the_case(self):
        facts = replay_facts.parse_log(log_of(ALICE, BOB, winner='bob'))

        self.assertEqual(facts['winnerSide'], 'p2')

    def test_a_mon_seen_again_on_a_switch_is_brought_once(self):
        facts = replay_facts.parse_log(log_of(ALICE, BOB, extra=['|switch|p1a: Sparky|Pikachu, L50|100/100']))

        self.assertEqual(facts['brought']['p1'], ['Pikachu', 'Snorlax'])

    def test_a_side_with_no_team_size_line_is_as_big_as_what_it_showed(self):
        log = '\n'.join(['|player|p1|Alice|1|', '|player|p2|Bob|2|', '|poke|p1|Pikachu|item',
                         '|switch|p2a: Gengar|Gengar|100/100', '|faint|p2a: Gengar'])

        facts = replay_facts.parse_log(log)

        self.assertEqual(facts['sizes'], {'p1': 1, 'p2': 1})
        self.assertEqual(facts['remaining'], {'p1': 1, 'p2': 0})

    def test_a_forfeit_a_timeout_and_a_tie_are_each_told_apart(self):
        forfeit = replay_facts.parse_log(log_of(ALICE, BOB, winner='Alice', extra=['|-message|Bob forfeited.']))
        timeout = replay_facts.parse_log(
            log_of(ALICE, BOB, winner='Alice', extra=['|-message|Bob lost due to inactivity.']))
        tie = replay_facts.parse_log(log_of(ALICE, BOB, extra=['|tie']))

        self.assertEqual((forfeit['forfeit'], forfeit['inactivity']), (True, False))
        self.assertEqual((timeout['forfeit'], timeout['inactivity']), (False, True))
        self.assertEqual((tie['tie'], tie['winnerSide']), (True, None))

    def test_the_turn_count_is_the_last_turn_line(self):
        facts = replay_facts.parse_log(log_of(ALICE, BOB, extra=['|turn|7', '|turn|8']))

        self.assertEqual(facts['turns'], 8)


class SideTeamTests(unittest.TestCase):
    def test_a_side_belongs_to_the_team_that_drafted_most_of_it(self):
        facts = replay_facts.parse_log(log_of(BOB, ALICE))

        self.assertEqual(replay_facts.side_team(facts, 'p1', ROSTERS), ('BBB', {'BBB': 2}))
        self.assertEqual(replay_facts.side_team(facts, 'p2', ROSTERS)[0], 'AAA')

    def test_an_even_split_between_two_teams_belongs_to_neither(self):
        facts = replay_facts.parse_log(log_of(('Alice', ['Pikachu', 'Gengar']), BOB))

        team, counts = replay_facts.side_team(facts, 'p1', ROSTERS)

        self.assertIsNone(team)
        self.assertEqual(counts, {'AAA': 1, 'BBB': 1})

    def test_a_side_of_mons_nobody_drafted_belongs_to_no_team(self):
        facts = replay_facts.parse_log(log_of(('Alice', ['Mew', 'Ditto']), BOB))

        self.assertEqual(replay_facts.side_team(facts, 'p1', ROSTERS), (None, {}))


class CacheTests(DataRootCase):
    def test_a_replay_id_is_the_last_part_of_its_link_in_lower_case(self):
        self.assertEqual(replay_facts.replay_id_of('https://replay.pokemonshowdown.com/Gen9OU-123?p2'), 'gen9ou-123')
        self.assertEqual(replay_facts.replay_id_of('https://replay.pokemonshowdown.com/gen9ou-123/'), 'gen9ou-123')

    def test_a_cached_replay_gives_its_facts_format_and_upload_time(self):
        self.replay('gen9test-1', log_of(ALICE, BOB, winner='Alice'), UPLOADED)

        facts = replay_facts.load('gen9test-1')

        self.assertEqual((facts['id'], facts['format'], facts['uploadedAt']), ('gen9test-1', 'gen9test', UPLOADED_TEXT))
        self.assertEqual(facts['winnerSide'], 'p1')

    def test_a_replay_that_was_never_downloaded_gives_nothing(self):
        self.assertIsNone(replay_facts.load('gen9test-404'))


if __name__ == '__main__':
    unittest.main()
