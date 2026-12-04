import sys
import unittest
from unittest import mock

import players
from support import DataRootCase, log_of, quiet

REPLAY_SITE = 'https://replay.pokemonshowdown.com/'
OLD_ACCOUNT, NEW_ACCOUNT, BOB = '100', '200', '2'
ALPHA = ['Alakazam', 'Arcanine', 'Abra', 'Aipom', 'Absol', 'Aggron']
BETA = ['Bulbasaur', 'Blastoise', 'Beedrill', 'Butterfree', 'Bellsprout', 'Blissey']
GAMMA = ['Charmander', 'Caterpie', 'Clefairy', 'Cubone', 'Chansey', 'Cloyster']
DELTA = ['Diglett', 'Doduo', 'Dewgong', 'Drowzee', 'Ditto', 'Dratini']
LINK = {'from': OLD_ACCOUNT, 'to': NEW_ACCOUNT, 'why': 'lost the account', 'sources': ['https://discord.test/1']}


class PlayersTests(DataRootCase):
    def setUp(self):
        super().setUp()
        self.posts = []
        self.write([{'user': {'id': NEW_ACCOUNT, 'username': 'newalice', 'global_name': 'Alice'}},
                    {'user': {'id': BOB, 'username': 'bob', 'global_name': None}}], 'discord', 'raw', 'members.json')
        self.season('s-1', ('AAA', 'Old Alice', OLD_ACCOUNT, 'oldalice', ALPHA), ('BBB', 'Bob', BOB, 'bob', BETA),
                    ['gen9test-1'])
        self.season('s-2', ('CCC', 'New Alice', NEW_ACCOUNT, 'newalice', GAMMA), ('DDD', 'Bob', BOB, 'bob', DELTA), [])
        self.replay('gen9test-1', log_of(('Alice Showdown', ALPHA), ('Bobby', BETA), winner='Bobby'))
        self.posted('gen9test-2', 's-2', log_of(('Bobby', DELTA), ('Alice Showdown', GAMMA), winner='Bobby'))

    def season(self, slug, first, second, sheet_replays):
        teams = [first, second]
        self.write({
            'pool': [{'name': mon, 'spriteId': mon.lower()} for _, _, _, _, mons in teams for mon in mons],
            'teams': [{'trainer': trainer, 'abbreviation': key, 'team': f'Team {key}'} for key, trainer, _, _, _ in teams],
            'rosters': [{'trainer': trainer, 'pokemon': [{'name': mon} for mon in mons]}
                        for _, trainer, _, _, mons in teams],
            'matches': [{'replays': [{'url': REPLAY_SITE + replay_id} for replay_id in sheet_replays]}],
        }, 'seasons', slug, 'sheet.json')
        self.write({
            'rosters': {account: [{'pokemon': mon} for mon in mons] for _, _, account, _, mons in teams},
            'people': {account: {'username': username, 'globalName': None} for _, _, account, username, _ in teams},
        }, 'discord', f'draft-{slug}.json')

    def posted(self, replay_id, slug, log):
        self.replay(replay_id, log)
        self.posts.append({'id': replay_id, 'season': slug, 'idKind': 'showdown'})

    def registry(self, *slugs, links=(LINK,)):
        self.write(self.posts, 'discord', 'replay-posts.json')
        self.write(list(links), 'accounts.json')
        with mock.patch.object(sys, 'argv', ['players.py', *slugs]), quiet():
            players.main()
        return self.read('players.json')

    def test_a_coach_is_the_account_whose_drafted_roster_is_the_sheet_teams(self):
        registry = self.registry('s-2')

        seasons = {person['discordId']: person['seasons'] for person in registry['people']}
        self.assertEqual(seasons[NEW_ACCOUNT]['s-2']['team'], 'CCC')
        self.assertEqual(seasons[BOB]['s-2'],
                         {'team': 'DDD', 'trainer': 'Bob', 'teamName': 'Team DDD', 'by': 'draft-roster', 'rosterOverlap': 6})

    def test_an_account_someone_left_and_the_one_they_use_now_are_one_person(self):
        registry = self.registry('s-1', 's-2')

        self.assertEqual(sorted(person['discordId'] for person in registry['people']), [BOB, NEW_ACCOUNT])
        alice = next(person for person in registry['people'] if person['discordId'] == NEW_ACCOUNT)
        self.assertEqual((alice['username'], alice['member']), ('newalice', True))
        self.assertEqual(alice['accounts'], [NEW_ACCOUNT, OLD_ACCOUNT])
        self.assertEqual(alice['formerAccounts'], [{
            'discordId': OLD_ACCOUNT, 'username': 'oldalice', 'why': LINK['why'], 'sources': LINK['sources']}])
        self.assertEqual({slug: info['team'] for slug, info in alice['seasons'].items()}, {'s-1': 'AAA', 's-2': 'CCC'})
        self.assertEqual(alice['showdownNames'], {'Alice Showdown': {'games': 2, 'seasons': ['s-1', 's-2']}})
        self.assertEqual(registry['showdown'], {'aliceshowdown': NEW_ACCOUNT, 'bobby': BOB})
        self.assertEqual(registry['review'], [])

    def test_without_the_link_the_two_accounts_stay_two_people(self):
        registry = self.registry('s-1', 's-2', links=())

        self.assertEqual(sorted(person['discordId'] for person in registry['people']), [OLD_ACCOUNT, BOB, NEW_ACCOUNT])
        self.assertTrue(any(item['kind'] == 'showdown-name-shared' and item['name'] == 'aliceshowdown'
                            for item in registry['review']))

    def test_a_name_belongs_to_whoever_played_most_under_it_and_a_game_on_anothers_roster_is_listed(self):
        self.posted('gen9test-3', 's-2', log_of(('Bobby', GAMMA), ('Zed', DELTA), winner='Zed'))

        registry = self.registry('s-1', 's-2')

        self.assertEqual(registry['showdown']['bobby'], BOB)
        self.assertEqual([item for item in registry['review'] if item['kind'] == 'played-on-another-roster'], [{
            'kind': 'played-on-another-roster', 'season': 's-2', 'replay': 'gen9test-3',
            'showdownName': 'Bobby', 'player': BOB, 'rosterOf': NEW_ACCOUNT}])

    def test_a_team_nobody_drafted_is_listed_as_a_coach_without_an_account(self):
        draft = self.read('discord', 'draft-s-2.json')
        del draft['rosters'][BOB]
        self.write(draft, 'discord', 'draft-s-2.json')

        registry = self.registry('s-2')

        self.assertIn({'season': 's-2', 'kind': 'coach-without-account', 'team': 'DDD', 'trainer': 'Bob'},
                      registry['review'])

    def test_with_no_season_named_it_covers_every_season(self):
        registry = self.registry()

        alice = next(person for person in registry['people'] if person['discordId'] == NEW_ACCOUNT)
        self.assertEqual(sorted(alice['seasons']), ['s-1', 's-2'])


if __name__ == '__main__':
    unittest.main()
