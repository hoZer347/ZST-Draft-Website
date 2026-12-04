import datetime
import os
import unittest

import discord_replays
from support import DataRootCase

UTC = datetime.timezone.utc
SHOWDOWN = 'https://replay.pokemonshowdown.com/gen9natdex6v6doublesdraft-2166817974'
LIVE = 'https://play.pokemonshowdown.com/battle-gen9natdex6v6doublesdraft-2166817975'
POSTER = '7'


def message(content, embeds=()):
    return {'id': '900', 'author': {'id': POSTER}, 'content': content, 'embeds': list(embeds)}


class SeasonTests(DataRootCase):
    def setUp(self):
        super().setUp()
        self.write({'seasons': [{'slug': 'old', 'postsFrom': '2024-01-01'},
                                {'slug': 'new', 'postsFrom': '2025-01-01', 'recordedBySite': True}]}, 'sources.json')
        for cached in (discord_replays.season_starts, discord_replays.site_seasons):
            cached.cache_clear()
            self.addCleanup(cached.cache_clear)

    def test_a_post_belongs_to_the_last_season_it_reaches(self):
        self.assertEqual(discord_replays.season_of(datetime.datetime(2024, 6, 1, tzinfo=UTC)), 'old')
        self.assertEqual(discord_replays.season_of(datetime.datetime(2025, 1, 1, tzinfo=UTC)), 'new')

    def test_a_post_before_every_season_belongs_to_the_first(self):
        self.assertEqual(discord_replays.season_of(datetime.datetime(2023, 6, 1, tzinfo=UTC)), 'old')

    def test_the_seasons_the_site_recorded_itself_are_marked_in_the_sources(self):
        self.assertEqual(discord_replays.site_seasons(), frozenset({'new'}))


class LinkTests(unittest.TestCase):
    def links(self, content, embeds=()):
        return [(link.replay_id, link.live, link.kind) for link in discord_replays.find_links(message(content, embeds))]

    def test_a_replay_and_a_live_battle_link_are_both_found(self):
        self.assertEqual(self.links(f'gg {SHOWDOWN} and {LIVE}'), [
            ('gen9natdex6v6doublesdraft-2166817974', False, 'showdown'),
            ('gen9natdex6v6doublesdraft-2166817975', True, 'showdown')])

    def test_a_link_in_an_embed_counts(self):
        self.assertEqual(self.links('', [{'url': SHOWDOWN}]), [('gen9natdex6v6doublesdraft-2166817974', False, 'showdown')])

    def test_the_league_servers_battles_and_site_replays_are_told_apart_from_showdowns(self):
        self.assertEqual(self.links('https://play.loomhozer.ca/battle-gen9championsnatdexzstseason4-12'),
                         [('gen9championsnatdexzstseason4-12', True, 'custom-server')])
        self.assertEqual(self.links('https://zst.loomhozer.ca/api/matches/42/replay'),
                         [('site-match-42', False, 'site-match')])

    def test_chat_without_a_link_has_none(self):
        self.assertEqual(self.links('good game, 4-0'), [])


class ResultTests(unittest.TestCase):
    def test_two_mentions_make_a_result_between_two_accounts(self):
        result = discord_replays.build_result(message(''), 'Result: <@111>', '<@222>', 4, 0, 'raw text')

        self.assertEqual((result['leftId'], result['leftScore'], result['rightScore'], result['rightId'], result['form']),
                         ('111', 4, 0, '222', 'mentions'))

    def test_a_single_name_is_kept_as_the_named_side(self):
        left = discord_replays.build_result(message(''), 'Cam', '', 2, 0, 'raw')
        right = discord_replays.build_result(message(''), '', 'for Sparky', 5, 0, 'raw')

        self.assertEqual((left['form'], left['leftName']), ('single-name', 'Cam'))
        self.assertEqual((right['form'], right['leftName'], right['rightId']), ('single-name', 'Sparky', None))

    def test_no_name_at_all_is_scores_only(self):
        self.assertEqual(discord_replays.build_result(message(''), '', '', 3, 1, 'raw')['form'], 'scores-only')

    def test_me_is_the_poster_and_a_member_name_is_that_member(self):
        result = discord_replays.build_result(message(''), 'me', 'Bob', 3, 1, 'raw')

        discord_replays.resolve_names(result, POSTER, {'bob': '8'})

        self.assertEqual((result['leftId'], result['leftIdBy']), (POSTER, 'poster'))
        self.assertEqual((result['rightId'], result['rightIdBy']), ('8', 'member-name'))

    def test_a_score_is_read_from_inside_a_spoiler_not_from_the_link(self):
        found = discord_replays.inline_results(message(f'{SHOWDOWN} ||<@111> 4-0 <@222>||'), [])

        self.assertEqual([(text, score.group(1), score.group(2)) for _, text, score in found],
                         [('<@111> 4-0 <@222>', '4', '0')])

    def test_without_a_spoiler_each_line_is_looked_at(self):
        found = discord_replays.inline_results(message('Week 2\n3-1 gg'), [])

        self.assertEqual([text for _, text, _ in found], ['3-1 gg'])


class DumpTests(DataRootCase):
    def test_channels_are_read_from_the_dump_files_oldest_message_first_past_the_attachments_folder(self):
        self.write({'channel': {'guild_id': 'g', 'id': 'c', 'name': 'replays'}, 'messages': [{'id': '20'}, {'id': '3'}]},
                   'discord', 'raw', 'replays.json')
        self.write([], 'discord', 'raw', 'members.json')
        os.makedirs(os.path.join(self.root, 'discord', 'raw', 'attachments'))

        channels, guild = discord_replays.load_channels()

        self.assertEqual(guild, 'g')
        self.assertEqual([m['id'] for m in channels['replays']['messages']], ['3', '20'])
        self.assertEqual(list(channels), ['replays'])

    def test_a_name_two_members_share_names_nobody(self):
        self.write([{'user': {'id': '1', 'username': 'alice', 'global_name': 'Al'}, 'nick': 'Ally'},
                    {'user': {'id': '2', 'username': 'bob', 'global_name': 'Al'}}], 'discord', 'raw', 'members.json')

        self.assertEqual(discord_replays.load_members(), {'ally': '1', 'alice': '1', 'bob': '2'})


if __name__ == '__main__':
    unittest.main()
