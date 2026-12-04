import unittest

import discord_drafts
from support import DataRootCase, at

ON_CLOCK, HOLDER, ADMIN = '11', '22', '99'


def option(name, tera=None):
    return {'name': name, 'teraType': tera}


def message(content, message_id='500'):
    return {'id': message_id, 'author': {'id': ADMIN}, 'content': content, 'timestamp': at(5)}


class TextTests(unittest.TestCase):
    def test_an_option_list_gives_each_name_with_its_tera_type(self):
        self.assertEqual(discord_drafts.parse_options('1. Camerupt [rock]\n2 | Dachsbun\nnot an option'),
                         [option('Camerupt', 'Rock'), option('Dachsbun')])

    def test_a_roster_list_gives_each_mon_its_tier(self):
        self.assertEqual(discord_drafts.parse_roster('1. Corviknight - (A Tier)\n2. Shedinja [Ghost] - (C Tier)'), [
            {'name': 'Corviknight', 'teraType': None, 'tier': 'A'},
            {'name': 'Shedinja', 'teraType': 'Ghost', 'tier': 'C'}])

    def test_names_match_through_spacing_a_shortened_middle_and_a_small_typo(self):
        self.assertTrue(discord_drafts.same_name('Tapu Lele', 'tapulele'))
        self.assertTrue(discord_drafts.same_name('Urshifu Strike', 'Urshifu-Rapid-Strike'))
        self.assertTrue(discord_drafts.same_name('Dachsbunn', 'Dachsbun'))
        self.assertFalse(discord_drafts.same_name('Pikachu', 'Raichu'))


class RerollLineTests(unittest.TestCase):
    def lines(self, content):
        return discord_drafts.Draft({'slug': 'test-1'}, [], {}).reroll_lines(content)

    def test_an_arrow_line_is_a_replacement_with_its_tera_type(self):
        self.assertEqual(self.lines('Camerupt -> Dachsbun [Rock]'), [('Camerupt', 'Dachsbun', 'Rock')])
        self.assertEqual(self.lines('**Muk** > Lycanroc-D'), [('Muk', 'Lycanroc-D', None)])

    def test_replace_with_reads_the_same_as_an_arrow(self):
        self.assertEqual(self.lines('replace Wartortle with Regirock (Psychic)'), [('Wartortle', 'Regirock', 'Psychic')])

    def test_chat_with_an_arrow_in_it_is_not_a_replacement(self):
        self.assertEqual(self.lines('that was close -> i thought you had it for a second there'), [])
        self.assertEqual(self.lines('good luck everyone'), [])


class HumanMessageTests(DataRootCase):
    def setUp(self):
        super().setUp()
        discord_drafts.annotations.cache_clear()
        self.addCleanup(discord_drafts.annotations.cache_clear)
        self.draft = discord_drafts.Draft({'slug': 'test-1'}, [], {})
        self.held = {'name': 'Muk', 'teraType': None, 'tier': 'B', 'chain': [], 'event': {}}
        self.draft.effective[HOLDER] = [self.held]

    def open_list(self, *names):
        self.draft.cur = {'userId': ON_CLOCK, 'turn': 5, 'turnAt': at(4), 'turnMessageId': '400', 'done': False,
                          'rolls': [{'tier': 'C', 'messageId': '401', 'offered': [option(name) for name in names]}]}
        self.draft.last_turn[ON_CLOCK] = self.draft.cur

    def actions(self):
        return [(event['action'], event['userId'], event.get('replaced'), event.get('replacement'))
                for event in self.draft.events]

    def test_a_line_naming_a_listed_option_replaces_that_option_for_the_coach_on_the_clock(self):
        self.open_list('Camerupt', 'Dachsbun')

        self.draft.human(message('Camerupt -> Torkoal'), None)

        self.assertEqual(self.actions(), [('reroll-offer', ON_CLOCK, 'Camerupt', 'Torkoal')])
        self.assertEqual(self.draft.cur['replacements'][0]['to'], 'Torkoal')

    def test_a_line_naming_a_rostered_mon_with_no_list_open_swaps_it_on_the_one_roster_that_holds_it(self):
        self.draft.human(message('Muk -> Lycanroc-D'), None)

        self.assertEqual(self.actions(), [('reroll', HOLDER, 'Muk', 'Lycanroc-D')])
        self.assertEqual(self.held['name'], 'Lycanroc-D')

    def test_a_line_beside_option_replacements_is_one_too_even_when_it_names_someones_rostered_mon(self):
        self.open_list('Camerupt', 'Dachsbun')

        self.draft.human(message('Camerupt -> Torkoal\nMuk -> Lycanroc-D'), None)

        self.assertEqual(self.actions(), [('reroll-offer', ON_CLOCK, 'Camerupt', 'Torkoal'),
                                          ('reroll-unresolved', ON_CLOCK, 'Muk', 'Lycanroc-D')])
        self.assertEqual(self.held['name'], 'Muk')
        self.assertEqual([gap['kind'] for gap in self.draft.gaps], ['reroll-option-unknown'])

    def test_a_ping_says_whose_roster_changes(self):
        self.open_list('Camerupt', 'Dachsbun')

        self.draft.human(message(f'<@{HOLDER}> Muk -> Lycanroc-D'), None)

        self.assertEqual(self.actions(), [('reroll', HOLDER, 'Muk', 'Lycanroc-D')])
        self.assertEqual(self.held['name'], 'Lycanroc-D')

    def test_a_mon_on_nobodys_roster_and_in_no_list_is_left_unresolved(self):
        self.draft.human(message('Mew -> Mewtwo'), None)

        self.assertEqual(self.actions(), [('reroll-unresolved', None, 'Mew', 'Mewtwo')])
        self.assertEqual([gap['kind'] for gap in self.draft.gaps], ['reroll-owner-unknown'])

    def test_a_message_explained_by_hand_is_kept_with_its_explanation(self):
        self.write({'manualMessages': {'500': 'the coach skipped by mistake'},
                    'curatedRerolls': {'500': [['Muk', 'Lycanroc-D', None]]},
                    'curatedRerollOwners': {'500': HOLDER}}, 'discord', 'draft-annotations.json')
        discord_drafts.annotations.cache_clear()

        self.draft.human(message('oops, give them the dog'), None)

        self.assertEqual([(event['action'], event['detail']) for event in self.draft.events][0],
                         ('message', 'the coach skipped by mistake'))
        self.assertEqual(self.held['name'], 'Lycanroc-D')


class LocalDataTests(DataRootCase):
    def setUp(self):
        super().setUp()
        discord_drafts.annotations.cache_clear()
        self.addCleanup(discord_drafts.annotations.cache_clear)

    def test_only_seasons_with_a_draft_window_are_drafts(self):
        window = {'bot': discord_drafts.RDB, 'from': '2024-07-01', 'until': '2025-02-14'}
        self.write({'seasons': [{'slug': 'zst-1', 'draft': window}, {'slug': 'zst-4'}]}, 'sources.json')

        self.assertEqual(discord_drafts.draft_seasons(), [dict(window, slug='zst-1')])

    def test_a_window_takes_messages_from_its_first_day_up_to_its_last(self):
        window = {'from': '2024-07-01', 'until': '2024-07-03'}
        days = ['2024-06-30T23:59:59+00:00', '2024-07-01T00:00:00+00:00', '2024-07-02T12:00:00+00:00',
                '2024-07-03T00:00:00+00:00']

        kept = discord_drafts.season_messages([{'timestamp': day} for day in days], window)

        self.assertEqual([m['timestamp'] for m in kept], days[1:3])

    def test_with_no_annotations_file_nothing_is_annotated(self):
        self.assertEqual(discord_drafts.annotations(), {
            'postDraftChanges': {}, 'manualMessages': {}, 'curatedRerolls': {}, 'curatedRerollOwners': {}})


if __name__ == '__main__':
    unittest.main()
