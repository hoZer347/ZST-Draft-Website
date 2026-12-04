import unittest

import season_draft
import species
from season_sources import Gaps
from support import at

ALICE, BOB = 'u1', 'u2'
POOL = ('Snorlax', 'Mew', 'Mewtwo', 'Blissey', 'Ditto', 'Gengar', 'Eevee', 'Pikachu', 'M-Banette')
MEGAS = ('M-Banette',)


def option(name, tera=None):
    return {'name': name, 'teraType': tera}


def pick(number, user, tier, mon, offered, offered_minute, picked_minute, tera=None, kind='pick'):
    return {'kind': kind, 'number': number, 'userId': user, 'tier': tier, 'pokemon': mon, 'teraType': tera,
            'offered': offered, 'offeredAt': at(offered_minute), 'pickedAt': at(picked_minute),
            'messageIds': [f'pick-{number}']}


def held(number, mon, tier, tera=None, replacements=()):
    return {'pickNumber': number, 'pokemon': mon, 'tier': tier, 'teraType': tera, 'replacements': list(replacements)}


class FakeSeason:
    slug = 'test-1'

    def __init__(self, log):
        self.draft = log
        self.gaps = Gaps()
        self.team_of = {ALICE: 'AAA', BOB: 'BBB'}
        self.people = {ALICE: {'discordId': 'alice-id', 'username': 'alice'},
                       BOB: {'discordId': 'bob-id', 'username': 'bob'}}
        self.names = {species.to_id(name): name for name in POOL}

    def resolve(self, name):
        return self.names.get(species.to_id(name))

    def tera_allowed(self, name):
        return name not in MEGAS

    def username(self, person_id):
        return self.people[person_id]['username']

    def message_url(self, channel, message_id):
        return f'https://discord.test/{channel}/{message_id}'

    def details(self):
        return [gap['detail'] for gap in self.gaps.items]


def draft_log():
    """Alice takes Snorlax, Bob passes, Bob's Gengar is removed by an admin, Bob takes a mega, and Alice's
    Pikachu is replaced by Eevee by hand."""
    return {
        'order': [ALICE, BOB],
        'slotRules': {'S': 1, 'C': 1},
        'skipsPerCoach': 1,
        'startedAt': at(0),
        'events': [
            pick(1, ALICE, 'S', 'Snorlax', [option('Snorlax'), option('Mew'), option('Blissey')], 1, 2),
            {'kind': 'pass', 'userId': BOB, 'tier': 'S', 'offered': [option('Mew'), option('Blissey'), option('Ditto')],
             'offeredAt': at(3), 'at': at(3), 'messageIds': ['pass-1']},
            pick(2, BOB, 'C', 'Gengar', [option('Gengar', 'Ghost'), option('Eevee', 'Fire')], 4, 5, 'Ghost'),
            pick(3, BOB, 'C', 'M-Banette', [option('M-Banette', 'Dark'), option('Ditto', 'Water')], 6, 7, 'Dark', 'auto'),
            pick(4, ALICE, 'C', 'Pikachu', [option('Pikachu', 'Electric'), option('Ditto', 'Water')], 8, 9, 'Electric'),
        ],
        'rosters': {
            ALICE: [held(1, 'Snorlax', 'S'), held(4, 'Eevee', 'C', 'Fire', [{'by': 'message'}])],
            BOB: [held(3, 'M-Banette', 'C', 'Dark')],
        },
    }


class SnakeTests(unittest.TestCase):
    def test_every_other_round_runs_backwards(self):
        self.assertEqual(season_draft.snake(['a', 'b', 'c'], 3), ['a', 'b', 'c', 'c', 'b', 'a', 'a', 'b', 'c'])


class BuildTests(unittest.TestCase):
    def setUp(self):
        self.season = FakeSeason(draft_log())
        self.built = season_draft.build(self.season)

    def test_the_turn_order_is_a_snake_over_every_roster_slot_and_skip(self):
        self.assertEqual(self.built['slots'], ['AAA', 'BBB', 'BBB', 'AAA', 'AAA', 'BBB'])
        self.assertEqual(self.built['startedAt'], '2024-07-07T00:00:00Z')

    def test_picks_are_the_final_rosters_renumbered_in_the_order_they_were_made(self):
        picks = self.built['picks']

        self.assertEqual([(p['number'], p['botNumber'], p['team'], p['pokemon']) for p in picks],
                         [(1, 1, 'AAA', 'Snorlax'), (2, 3, 'BBB', 'M-Banette'), (3, 4, 'AAA', 'Eevee')])
        self.assertEqual([p['coachId'] for p in picks], ['alice-id', 'bob-id', 'alice-id'])
        self.assertEqual([p['auto'] for p in picks], [False, True, False])
        self.assertEqual(picks[0]['madeAt'], '2024-07-07T00:02:00Z')

    def test_a_pick_an_admin_removed_is_reported_and_is_not_a_pick(self):
        self.assertNotIn('Gengar', [p['pokemon'] for p in self.built['picks']])
        self.assertTrue(any('pick 2 (Gengar, bob) was removed by an admin' in detail for detail in self.season.details()))

    def test_the_rejected_options_are_what_was_shown_less_what_was_taken(self):
        picks = self.built['picks']

        self.assertEqual(picks[0]['passed'], [option('Mew'), option('Blissey')])
        self.assertEqual(picks[1]['passed'], [option('Ditto', 'Water')])

    def test_a_mon_replaced_by_hand_is_the_pick_and_neither_it_nor_the_bots_choice_is_a_rejection(self):
        replaced = self.built['picks'][2]

        self.assertEqual((replaced['pokemon'], replaced['teraType']), ('Eevee', 'Fire'))
        self.assertEqual(replaced['passed'], [option('Ditto', 'Water')])
        self.assertTrue(any('the bot recorded Pikachu, the roster holds Eevee (message)' in detail
                            for detail in self.season.details()))

    def test_a_mega_never_keeps_the_tera_type_the_bot_gave_it(self):
        mega = self.built['picks'][1]

        self.assertIsNone(mega['teraType'])
        self.assertTrue(any('gave M-Banette the Tera type Dark' in detail for detail in self.season.details()))

    def test_a_skip_sits_after_the_picks_made_before_it_and_uses_up_a_skip(self):
        self.assertEqual(self.built['skips'], [{
            'team': 'BBB', 'afterPick': 1, 'madeAt': '2024-07-07T00:03:00Z', 'auto': False,
            'passed': [option('Mew'), option('Blissey'), option('Ditto')], 'coachId': 'bob-id'}])
        self.assertEqual(self.built['skipsRemaining'], {'AAA': 1, 'BBB': 0})

    def test_each_tier_offers_the_number_of_options_the_bot_showed_most_often(self):
        self.assertEqual(self.built['tierRules'], [
            {'tier': 'S', 'slotsPerTeam': 1, 'optionsOffered': 3}, {'tier': 'C', 'slotsPerTeam': 1, 'optionsOffered': 2}])

    def test_a_pick_on_the_wrong_coachs_roster_stops_the_build(self):
        log = draft_log()
        log['rosters'][BOB].append(log['rosters'][ALICE].pop(0))

        with self.assertRaises(ValueError):
            season_draft.build(FakeSeason(log))


class HandRolledOptionTests(unittest.TestCase):
    def replacement(self, replaced, minute, user=ALICE):
        return {'kind': 'manual', 'action': 'reroll-offer', 'userId': user, 'replaced': replaced,
                'replacement': 'Mewtwo', 'teraType': None, 'at': at(minute), 'messageIds': ['manual-1']}

    def test_an_option_rolled_by_hand_takes_the_dead_options_place_in_the_list_it_was_made_for(self):
        log = draft_log()
        log['events'].insert(1, self.replacement('Mew', 1))

        built = season_draft.build(FakeSeason(log))

        self.assertEqual(built['picks'][0]['passed'], [option('Mewtwo'), option('Blissey')])
        self.assertEqual(built['skips'][0]['passed'], [option('Mew'), option('Blissey'), option('Ditto')])

    def test_one_that_matches_no_list_shown_to_that_coach_is_left_out_and_reported(self):
        log = draft_log()
        log['events'].append(self.replacement('Gengar', 10))
        season = FakeSeason(log)

        built = season_draft.build(season)

        self.assertEqual(built['picks'][0]['passed'], [option('Mew'), option('Blissey')])
        self.assertTrue(any('matches no list the bot showed' in detail for detail in season.details()))

    def test_an_option_the_pool_does_not_know_is_left_out_of_the_rejections_and_reported(self):
        log = draft_log()
        log['events'][0]['offered'].append(option('Missingno'))
        season = FakeSeason(log)

        built = season_draft.build(season)

        self.assertEqual(built['picks'][0]['passed'], [option('Mew'), option('Blissey')])
        self.assertTrue(any('"Missingno" is not in the season\'s pool' in detail for detail in season.details()))


if __name__ == '__main__':
    unittest.main()
