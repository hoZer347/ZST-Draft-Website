import datetime
import os
import sqlite3
import unittest

import pastes_match
from support import DataRootCase, quiet

ALPHA = ('Garchomp', 'Rotom-Wash', 'Ferrothorn', 'Landorus-Therian', 'Toxapex', 'Charizard-Mega-X')
BETA = ('Pikachu', 'Snorlax', 'Gengar', 'Blissey', 'Dragonite', 'Gyarados')
ALPHA_SWAP = ALPHA[:5] + ('Heatran',)
START = datetime.datetime(2024, 7, 1, 12, tzinfo=datetime.timezone.utc)
HOME_COACH = '1'
AWAY_COACH = '2'
STRANGER = '3'
SLUG = 'zst-1'


def hours(n):
    return START + datetime.timedelta(hours=n)


def side(coach, mons):
    return {'coachId': coach, 'coach': 'coach' + coach, 'people': {coach}, 'seen': list(mons),
            'fingerprint': pastes_match.fingerprint(mons), 'battleExport': False, 'links': []}


def game(match_id, played, home=ALPHA, away=BETA, week=1):
    return {'slug': SLUG, 'season': 'ZST 1', 'matchId': match_id, 'replayId': None, 'playedAt': played,
            'key': {'season': 'ZST 1', 'week': week, 'playoffRound': None, 'playoffSlot': None,
                    'homeCoachId': HOME_COACH, 'awayCoachId': AWAY_COACH, 'game': 1},
            'sides': {'home': side(HOME_COACH, home), 'away': side(AWAY_COACH, away)}}


def posting(key, author, mons, posted):
    return {'key': key, 'source': 'discord', 'pasteId': key, 'url': 'https://pokepast.es/' + key,
            'authorId': author, 'author': 'user' + author, 'person': author, 'season': SLUG, 'seasonName': 'ZST 1',
            'postedAt': posted.isoformat() if posted else None, 'time': posted, 'label': '', 'title': None,
            'messageUrl': None, 'sets': [{'species': mon} for mon in mons], 'fetched': True,
            'fingerprint': pastes_match.fingerprint(mons), 'games': []}


def run(games, postings, rosters=None):
    return pastes_match.match(games, rosters or {}, postings, [], [])


def links(game_, side_name):
    return [(found['posting']['key'], found['how']) for found in game_['sides'][side_name]['links']]


class AssignTests(DataRootCase):
    def test_each_side_takes_the_nearest_posting_of_its_own_six(self):
        first, second = game(1, hours(0)), game(2, hours(100), week=2)
        early = posting('early', HOME_COACH, ALPHA, hours(0.5))
        late = posting('late', HOME_COACH, ALPHA, hours(100.2))
        other = posting('other', AWAY_COACH, BETA, hours(0.3))
        run([first, second], [early, late, other])
        self.assertEqual(links(first, 'home'), [('early', 'team')])
        self.assertEqual(links(second, 'home'), [('late', 'team')])
        self.assertEqual(links(first, 'away'), [('other', 'team')])

    def test_a_screenshot_with_no_paste_link_is_matched_by_its_team_not_by_a_results_record(self):
        played = dict(game(1, hours(0)), replayId='gen9test-1')
        shot = dict(posting('shot', HOME_COACH, ALPHA, hours(0.5)), pasteId=None, url=None)
        run([played], [shot])
        self.assertEqual(links(played, 'home'), [('shot', 'team')])

    def test_a_form_or_mega_counts_as_the_same_mon(self):
        played = game(1, hours(0))
        run([played], [posting('p', HOME_COACH, ('Garchomp', 'Rotom-Heat', 'Ferrothorn', 'Landorus',
                                                  'Toxapex', 'Charizard'), hours(1))])
        self.assertEqual(links(played, 'home'), [('p', 'team')])

    def test_a_team_posted_by_someone_else_beside_the_game_counts(self):
        played = game(1, hours(0))
        run([played], [posting('helper', STRANGER, ALPHA, hours(2))])
        self.assertEqual(links(played, 'home'), [('helper', 'team')])

    def test_a_team_posted_by_someone_else_far_from_the_game_does_not(self):
        played = game(1, hours(0))
        run([played], [posting('helper', STRANGER, ALPHA, hours(pastes_match.BESIDE_HOURS + 1))])
        self.assertEqual(links(played, 'home'), [])

    def test_a_different_six_never_matches(self):
        played = game(1, hours(0))
        run([played], [posting('swap', HOME_COACH, ALPHA_SWAP, hours(0.1))])
        self.assertEqual(links(played, 'home'), [])

    def test_a_team_used_again_without_a_new_paste_shares_the_old_one(self):
        first, second = game(1, hours(0)), game(2, hours(200), week=2)
        run([first, second], [posting('once', HOME_COACH, ALPHA, hours(0.2))])
        self.assertEqual(links(first, 'home'), [('once', 'team')])
        self.assertEqual(links(second, 'home'), [('once', 'reused')])

    def test_the_same_team_posted_twice_for_one_game_keeps_both(self):
        played = game(1, hours(0))
        first = posting('first', HOME_COACH, ALPHA, hours(0.2))
        again = posting('again', STRANGER, ALPHA, hours(3))
        discarded = run([played], [first, again])
        self.assertEqual(links(played, 'home'), [('first', 'team'), ('again', 'again')])
        self.assertEqual(discarded, {})

    def test_a_game_with_no_replay_takes_the_only_posting_beside_it_that_fits_the_roster(self):
        played = game(1, hours(0), home=(), away=())
        roster = pastes_match.fingerprint(ALPHA + ('Heatran',))
        run([played], [posting('only', HOME_COACH, ALPHA, hours(1))], {(SLUG, HOME_COACH): roster})
        self.assertEqual(links(played, 'home'), [('only', 'time')])

    def test_a_game_with_no_replay_and_two_candidates_takes_neither(self):
        played = game(1, hours(0), home=(), away=())
        roster = pastes_match.fingerprint(ALPHA + ('Heatran',))
        run([played], [posting('a', HOME_COACH, ALPHA, hours(1)), posting('b', HOME_COACH, ALPHA_SWAP, hours(2))],
            {(SLUG, HOME_COACH): roster})
        self.assertEqual(links(played, 'home'), [])
        self.assertEqual(played['sides']['home']['candidates'], 2)


class DiscardTests(DataRootCase):
    def test_a_paste_replaced_soon_after_by_the_one_the_game_used_is_a_mistake(self):
        played = game(1, hours(1))
        wrong = posting('wrong', HOME_COACH, ALPHA_SWAP, hours(0))
        right = posting('right', HOME_COACH, ALPHA, hours(0.5))
        discarded = run([played], [wrong, right])
        self.assertIn('wrong', discarded)
        self.assertNotIn('right', discarded)

    def test_a_paste_with_no_game_and_nothing_near_it_is_kept(self):
        self.assertEqual(run([game(1, hours(0))], [posting('spare', HOME_COACH, ALPHA_SWAP, hours(0))]), {})

    def test_a_paste_short_of_a_team_or_gone_is_a_mistake(self):
        short = posting('short', HOME_COACH, ALPHA[:3], hours(0))
        gone = dict(posting('gone', HOME_COACH, (), hours(5)), fetched=False)
        discarded = run([], [short, gone])
        self.assertEqual(set(discarded), {'short', 'gone'})


class ReportTests(DataRootCase):
    def test_a_side_with_nothing_posted_is_a_gap_with_its_reason(self):
        played = game(1, hours(0))
        near = [posting('near', HOME_COACH, ALPHA_SWAP, hours(30))]
        run([played], near)
        self.assertIn('has heatran for charizard', pastes_match.describe_gap(played, played['sides']['home'], near))
        self.assertEqual(pastes_match.describe_gap(played, played['sides']['away'], near),
                         'nothing posted by this coach this season')


TICKS_PER_SECOND = 10_000_000
EPOCH_TICKS = 621355968000000000


def ticks(moment):
    return EPOCH_TICKS + int(moment.timestamp()) * TICKS_PER_SECOND


def export(mons):
    return '\n\n'.join(mons)


class EndToEndTests(DataRootCase):
    def database(self):
        path = os.path.join(self.root, 'site.db')
        db = sqlite3.connect(path)
        db.executescript('''
            CREATE TABLE Leagues (Id INTEGER, Name TEXT, CreatedAt INTEGER);
            CREATE TABLE Teams (Id INTEGER, LeagueId INTEGER, CoachId TEXT, CoachName TEXT, Name TEXT);
            CREATE TABLE Pokemon (Id INTEGER, Name TEXT);
            CREATE TABLE Picks (TeamId INTEGER, PokemonEntryId INTEGER);
            CREATE TABLE Matches (Id INTEGER, LeagueId INTEGER, Week INTEGER, PlayoffRound INTEGER,
                PlayoffSlot INTEGER, HomeTeamId INTEGER, AwayTeamId INTEGER, ReplayLog TEXT, ReplayHomeSide TEXT,
                ReportedAt INTEGER, HomePlayerId TEXT, AwayPlayerId TEXT, HomeTeamExport TEXT,
                AwayTeamExport TEXT, Result TEXT);
            INSERT INTO Leagues VALUES (1, 'ZST 1', 1);
            INSERT INTO Teams VALUES (10, 1, '1', 'Alice', 'Alpha'), (20, 1, '2', 'Bob', 'Beta');
        ''')
        log = '\n'.join(['|player|p1|Alice|1|', '|player|p2|Bob|2|']
                        + [f'|poke|p1|{mon}, L50|' for mon in ALPHA] + [f'|poke|p2|{mon}, L50|' for mon in BETA]
                        + ['|start', '|win|Alice'])
        db.execute('INSERT INTO Matches VALUES (100, 1, 1, NULL, NULL, 10, 20, ?, ?, ?, NULL, NULL, NULL, NULL, ?)',
                   (log, 'p1', ticks(hours(0)), 'HomeWin'))
        db.commit()
        db.close()
        return path

    def test_the_run_stores_every_kept_paste_with_its_game_and_reports_the_gap(self):
        self.write({'guildId': '20', 'channels': [], 'seasons': [
            {'slug': SLUG, 'name': 'ZST 1', 'postsFrom': '2024-01-01'}]}, 'sources.json')
        self.write({'people': [{'discordId': '1', 'accounts': ['1', '11'], 'seasons': {}},
                               {'discordId': '2', 'accounts': ['2'], 'seasons': {}}]}, 'players.json')
        self.write({'channel': {'id': '5', 'guild_id': '20'}, 'messages': [
            {'id': '50', 'content': 'w1 https://pokepast.es/aa', 'timestamp': hours(0.5).isoformat(),
             'edited_timestamp': None, 'author': {'id': '11', 'username': 'alice2'}},
            {'id': '51', 'content': 'https://pokepast.es/bb', 'timestamp': hours(-48).isoformat(),
             'edited_timestamp': None, 'author': {'id': '2', 'username': 'bob'}}]}, 'discord', 'raw', 'pastes.json')
        self.write({'title': 'A', 'paste': export(ALPHA)}, 'pastes', 'cache', 'aa.json')
        self.write({'title': 'B', 'paste': export(BETA[:5] + ('Heatran',))}, 'pastes', 'cache', 'bb.json')

        with quiet():
            pastes_match.main(self.database())

        stored = self.read('pastes', 'pastes.json')
        by_key = {paste['key']: paste for paste in stored['pastes']}
        self.assertEqual(set(by_key), {'discord:50:0', 'discord:51:0'})
        self.assertEqual(by_key['discord:50:0']['coachId'], '1')
        self.assertEqual(by_key['discord:50:0']['authorId'], '11')
        self.assertEqual(by_key['discord:50:0']['games'], [{
            'season': 'ZST 1', 'week': 1, 'playoffRound': None, 'playoffSlot': None, 'homeCoachId': '1',
            'awayCoachId': '2', 'game': 1, 'side': 'home', 'how': 'team'}])
        self.assertEqual(by_key['discord:51:0']['games'], [])
        with open(os.path.join(self.root, 'pastes', 'report.md'), encoding='utf-8') as f:
            report = f.read()
        self.assertIn('### ZST 1: 1 sides', report)
        self.assertIn('| ZST 1 week 1 | 2024-07-01 | away | Bob |', report)


if __name__ == '__main__':
    unittest.main()
