import os
import unittest

import pastes
from support import DataRootCase

GARCHOMP = """Chompy (Garchomp) (F) @ Choice Scarf
Ability: Rough Skin
Level: 50
Tera Type: Ground
EVs: 4 HP / 252 Atk / 252 Spe
Jolly Nature
IVs: 0 SpA
- Earthquake
- Outrage"""
SEASONS = [{'slug': 'zst-1', 'postsFrom': '2024-01-01'}, {'slug': 'zst-2', 'postsFrom': '2025-01-01'}]
CHANNEL = {'id': '10', 'guild_id': '20'}


def message(message_id, content, author='1', name='coach', timestamp='2025-02-01T10:00:00+00:00'):
    return {'id': message_id, 'content': content, 'timestamp': timestamp, 'edited_timestamp': None,
            'author': {'id': author, 'username': name}}


class ParseTests(unittest.TestCase):
    def test_a_set_reads_every_field(self):
        entry = pastes.parse_set(GARCHOMP)
        self.assertEqual(entry['species'], 'Garchomp')
        self.assertEqual(entry['nickname'], 'Chompy')
        self.assertEqual(entry['gender'], 'F')
        self.assertEqual(entry['item'], 'Choice Scarf')
        self.assertEqual(entry['ability'], 'Rough Skin')
        self.assertEqual(entry['level'], 50)
        self.assertEqual(entry['teraType'], 'Ground')
        self.assertEqual(entry['evs'], '4 HP / 252 Atk / 252 Spe')
        self.assertEqual(entry['ivs'], '0 SpA')
        self.assertEqual(entry['nature'], 'Jolly')
        self.assertEqual(entry['moves'], ['Earthquake', 'Outrage'])

    def test_a_nickname_with_brackets_of_its_own_keeps_the_last_brackets_as_the_species(self):
        entry = pastes.parse_set('Craig (IT) (Landorus-Therian) (M) @ Leftovers')
        self.assertEqual(entry['species'], 'Landorus-Therian')
        self.assertEqual(entry['nickname'], 'Craig (IT)')
        self.assertEqual(entry['gender'], 'M')

    def test_a_bare_species_with_a_gender_is_not_a_nickname(self):
        entry = pastes.parse_set('Ogerpon-Wellspring (F) @ Wellspring Mask')
        self.assertEqual(entry['species'], 'Ogerpon-Wellspring')
        self.assertIsNone(entry['nickname'])

    def test_a_block_that_is_not_a_set_is_skipped(self):
        sets = pastes.parse('Team notes go here: @@@\n\n' + GARCHOMP + '\r\n\r\nPikachu\n- Thunderbolt')
        self.assertEqual([entry['species'] for entry in sets], ['Garchomp', 'Pikachu'])

    def test_the_export_is_the_sets_again_one_block_each(self):
        self.assertEqual(pastes.export_of(pastes.parse(GARCHOMP + '\n\n\nPikachu')), GARCHOMP + '\n\nPikachu')


class PostingTests(DataRootCase):
    def test_each_link_in_a_message_is_its_own_posting_in_the_season_it_was_posted(self):
        dump = {'channel': CHANNEL, 'messages': [
            message('5', 'week 2 https://pokepast.es/ab12 and <https://pokepast.es/CD34>'),
            message('6', 'just chat'),
            message('7', 'https://pokepast.es/ab12', timestamp='2024-06-01T00:00:00+00:00')]}
        postings = list(pastes.channel_postings(dump, SEASONS))
        self.assertEqual([p['key'] for p in postings], ['discord:5:0', 'discord:5:1', 'discord:7:0'])
        self.assertEqual([p['pasteId'] for p in postings], ['ab12', 'cd34', 'ab12'])
        self.assertEqual([p['season'] for p in postings], ['zst-2', 'zst-2', 'zst-1'])
        self.assertEqual(postings[0]['label'], 'week 2 and')
        self.assertEqual(postings[0]['linksInMessage'], 2)
        self.assertEqual(postings[0]['messageUrl'], 'https://discord.com/channels/20/10/5')

    def test_a_results_row_pairs_each_team_paste_with_the_replay(self):
        content = ('[ALPHA](<https://pokepast.es/aa11>) Alice | 2 - 0 | [BETA](https://pokepast.es/bb22) Bob\n'
                   '[Replay Link](<https://replay.pokemonshowdown.com/gen9ou-123456>)')
        rows = list(pastes.result_rows({'channel': CHANNEL, 'messages': [message('9', content)]}, SEASONS))
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]['replayId'], 'gen9ou-123456')
        self.assertEqual(rows[0]['sides'], [{'team': 'ALPHA', 'pasteId': 'aa11'}, {'team': 'BETA', 'pasteId': 'bb22'}])

    def test_a_posting_gets_its_paste_or_is_marked_unfetched(self):
        self.write({'title': 'Mine', 'paste': GARCHOMP}, 'pastes', 'cache', 'ab12.json')
        found = pastes.attach_paste({'pasteId': 'ab12'})
        gone = pastes.attach_paste({'pasteId': 'ffff'})
        self.assertEqual((found['title'], len(found['sets']), found['fetched']), ('Mine', 1, True))
        self.assertEqual((gone['sets'], gone['fetched']), ([], False))

    def test_a_transcribed_screenshot_is_a_posting_of_its_own_and_an_untranscribed_one_is_not(self):
        os.makedirs(os.path.join(self.root, 'pastes', 'screenshots'))
        with open(os.path.join(self.root, 'pastes', 'screenshots', '8.txt'), 'w', encoding='utf-8') as f:
            f.write(GARCHOMP)
        shot = dict(message('8', 'my team'), attachments=[{'filename': 'image.png'}])
        meme = dict(message('9', ''), attachments=[{'filename': 'image.png'}])
        postings = list(pastes.screenshot_postings({'channel': CHANNEL, 'messages': [shot, meme]}, SEASONS))
        self.assertEqual([p['key'] for p in postings], ['discord:8:screenshot'])
        posting = pastes.attach_paste(postings[0])
        self.assertEqual((posting['pasteId'], posting['url'], posting['label']), (None, None, 'my team'))
        self.assertEqual(posting['messageUrl'], 'https://discord.com/channels/20/10/8')
        self.assertEqual(([s['species'] for s in posting['sets']], posting['fetched']), (['Garchomp'], True))


if __name__ == '__main__':
    unittest.main()
