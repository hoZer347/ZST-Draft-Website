import datetime
import os
import unittest

import paths
import season_sources
import sources
from support import DataRootCase

UTC = datetime.timezone.utc


class PathsTests(DataRootCase):
    def test_the_data_root_follows_the_environment_variable(self):
        self.assertEqual(paths.data_root(), self.root)
        self.assertEqual(paths.season_dir('zst-1'), os.path.join(self.root, 'seasons', 'zst-1'))

    def test_only_dump_files_are_dumps_not_the_attachments_folder_beside_them(self):
        replays = self.write({'messages': []}, 'discord', 'raw', 'replays.json')
        members = self.write([], 'discord', 'raw', 'members.json')
        os.makedirs(os.path.join(self.root, 'discord', 'raw', 'attachments'))
        with open(os.path.join(self.root, 'discord', 'raw', 'attachments', 'bracket.png'), 'wb') as f:
            f.write(b'png')
        with open(os.path.join(self.root, 'discord', 'raw', 'notes.txt'), 'w', encoding='utf-8') as f:
            f.write('not a dump')

        self.assertEqual(paths.discord_dumps(), [members, replays])


class SourcesTests(DataRootCase):
    def test_seasons_come_from_the_file_in_the_data_root_in_its_order(self):
        self.write({'guildId': '1', 'channels': ['replays'], 'seasons': [
            {'slug': 'zst-1', 'postsFrom': '2024-01-01'}, {'slug': 'zst-2', 'postsFrom': '2025-01-01'}]}, 'sources.json')

        self.assertEqual([season['slug'] for season in sources.seasons()], ['zst-1', 'zst-2'])
        self.assertEqual(sources.read()['guildId'], '1')

    def test_a_day_is_midnight_utc(self):
        self.assertEqual(sources.day('2024-07-01'), datetime.datetime(2024, 7, 1, tzinfo=UTC))


class SeasonSourcesTests(DataRootCase):
    def test_season_folders_with_a_sheet_extract_are_listed_oldest_first_by_number(self):
        for slug in ('zst-10', 'zst-2'):
            self.write({}, 'seasons', slug, 'sheet.json')
        os.makedirs(os.path.join(self.root, 'seasons', 'zst-3'))

        self.assertEqual(season_sources.season_slugs(), ['zst-2', 'zst-10'])

    def test_a_time_without_a_zone_is_utc_and_one_with_a_zone_is_converted(self):
        self.assertEqual(season_sources.when('2024-07-07T00:13:44'),
                         datetime.datetime(2024, 7, 7, 0, 13, 44, tzinfo=UTC))
        self.assertEqual(season_sources.stamp('2024-07-07T02:13:44.500000+02:00'), '2024-07-07T00:13:44Z')

    def test_a_mega_and_its_base_get_their_own_sprites_back_where_the_sheet_swapped_them(self):
        sheet = {'pool': [
            {'name': 'M-Ampharos', 'spriteId': 'ampharos'},
            {'name': 'Ampharos', 'spriteId': 'ampharos-mega'},
            {'name': 'M-Banette', 'spriteId': 'banette-mega'},
            {'name': 'Banette', 'spriteId': 'banette'},
        ]}

        pool, repaired = season_sources.repaired_pool(sheet)

        self.assertEqual({entry['name']: entry['spriteId'] for entry in pool}, {
            'M-Ampharos': 'ampharos-mega', 'Ampharos': 'ampharos', 'M-Banette': 'banette-mega', 'Banette': 'banette'})
        self.assertEqual(repaired, ['M-Ampharos'])
        self.assertEqual(sheet['pool'][0]['spriteId'], 'ampharos')

    def test_one_mon_keeps_one_name_across_seasons_the_newest_seasons(self):
        self.write({'pool': [{'name': 'Oricorio-Baile', 'spriteId': 'oricorio'}, {'name': 'Mew', 'spriteId': 'mew'}]},
                   'seasons', 'zst-1', 'sheet.json')
        self.write({'pool': [{'name': 'Oricorio', 'spriteId': 'oricorio'}]}, 'seasons', 'zst-2', 'sheet.json')

        self.assertEqual(season_sources.names_by_sprite(), {'oricorio': 'Oricorio', 'mew': 'Mew'})


if __name__ == '__main__':
    unittest.main()
