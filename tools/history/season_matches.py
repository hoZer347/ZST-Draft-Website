"""A season's games: each match tied to the replay that decided it, and the replays that did not count."""
import replay_facts
import species
from season_sources import stamp

HOME_WIN = 'HomeWin'
AWAY_WIN = 'AwayWin'
DRAW = 'Draw'
REGULAR_STAGE = 'regular'
PLAYOFF_STAGE = 'playoff'
SHOWDOWN_KIND = 'showdown'
REPLAY_URL = 'https://replay.pokemonshowdown.com/{}'
FIRST_SIDE, SECOND_SIDE = replay_facts.SIDES
WINS_NEEDED = 2
HIDDEN_FORME = '*'
REGULAR = 'Regular season'
PLAYOFFS = 'Playoffs'
PEOPLE = 'People'
SHEET = 'Sheet differences'
UNCOUNTED = 'Replays not counted'
REMAKE_FOLDER = 'remakes'
OTHER_FOLDER = 'other'


def rosters(season, draft, swaps):
    """{team: {base id: mon}} for every mon a team held at any time, which is how the site's scorer sees a team."""
    keys = {team: {} for team in season.teams}
    held = [(pick['team'], pick['pokemon']) for pick in draft['picks']]
    held += [(swap['team'], swap['added']) for swap in swaps]
    for team, name in held:
        for key in species.roster_keys(name, season.sprites[name]):
            other = keys[team].get(key)
            if other is not None and other != name:
                season.gaps.add(REGULAR, f'{team} held both {other} and {name}, which a replay cannot tell apart '
                                         f'(same base species); their stats land on one of them.')
            keys[team][key] = name
    return keys


def post_sources(post):
    return [{'kind': 'discord', 'channel': message['channel'], 'url': message['messageUrl'],
             'postedAt': stamp(message['postedAt']), 'author': message['author']} for message in post['posts']]


class Games:
    def __init__(self, season, team_rosters):
        self.season = season
        self.rosters = team_rosters
        self.used = set()
        self.rows = []
        self.walkovers = []
        self.exhibitions = set()
        sheet_matches = season.sheet['matches']
        self.sheet_ids = {replay_facts.replay_id_of(replay['url'])
                          for match in sheet_matches for replay in match['replays']}
        self.series = season.timeline['playoffs']['series']
        self.playoff_ids = {game['replayId'] for series in self.series for game in series['games']
                            if game.get('replayId')}

    def sides(self, facts):
        return {side: replay_facts.side_team(facts, side, self.rosters)[0] for side in replay_facts.SIDES}

    def player(self, facts, side, team, where):
        name = facts['players'].get(side)
        coach = self.season.coach_of[team]
        person = self.season.showdown.get(species.to_id(name)) if name else None
        if person is None:
            self.season.gaps.add(PEOPLE, f'{where}: the Showdown name "{name}" belongs to no known coach; the game '
                                         f'is credited to {team}\'s coach {self.season.username(coach)}.')
        elif person != coach:
            self.season.gaps.add(PEOPLE, f'{where}: {self.season.username(person)} ("{name}") played for {team}, '
                                         f'{self.season.username(coach)}\'s team; the game is credited to '
                                         f'{self.season.username(person)}.')
        return {'id': person, 'name': name}

    def game(self, home, away, replay_id, where, section):
        """What the replay says about a match between these two teams, or None when it is not their game."""
        facts = replay_facts.load(replay_id)
        if facts is None:
            self.season.gaps.add(section, f'{where}: replay {replay_id} was never saved by Showdown (dead link).')
            return None
        teams = self.sides(facts)
        if {teams[FIRST_SIDE], teams[SECOND_SIDE]} != {home, away}:
            self.season.gaps.add(section, f'{where}: replay {replay_id} maps to {teams[FIRST_SIDE]} v '
                                          f'{teams[SECOND_SIDE]} by roster, not to this match; not used.')
            return None
        home_side = FIRST_SIDE if teams[FIRST_SIDE] == home else SECOND_SIDE
        away_side = SECOND_SIDE if home_side == FIRST_SIDE else FIRST_SIDE
        for side in replay_facts.SIDES:
            for name in facts['brought'][side]:
                if HIDDEN_FORME not in name and species.resolve(self.rosters[teams[side]], name) is None:
                    self.season.gaps.add(section, f'{where}: {teams[side]} brought {name}, which is not on its '
                                                  f'roster; its stats in this game count for no pick.')
        if facts['tie']:
            result = DRAW
        elif facts['winnerSide'] is None:
            self.season.gaps.add(section, f'{where}: replay {replay_id} has no winner; not used.')
            return None
        else:
            result = HOME_WIN if facts['winnerSide'] == home_side else AWAY_WIN
        return {
            'result': result,
            'homeScore': facts['remaining'][home_side], 'awayScore': facts['remaining'][away_side],
            'replayId': replay_id, 'playedAt': stamp(facts['uploadedAt']) if facts['uploadedAt'] else None,
            'homePlayer': self.player(facts, home_side, home, where),
            'awayPlayer': self.player(facts, away_side, away, where),
            'forfeit': facts['forfeit'], 'inactivity': facts['inactivity'], 'turns': facts['turns'],
        }

    def candidates(self, home, away):
        """Replays posted in Discord, linked nowhere on the sheet, whose two sides are these two teams."""
        found = []
        for replay_id, post in sorted(self.season.posts.items()):
            if post.get('idKind') != SHOWDOWN_KIND or replay_id in self.sheet_ids | self.playoff_ids | self.used:
                continue
            facts = replay_facts.load(replay_id)
            if facts is None:
                continue
            teams = self.sides(facts)
            if {teams[FIRST_SIDE], teams[SECOND_SIDE]} == {home, away}:
                found.append(replay_id)
        return found

    def row(self, base, played, sources):
        row = dict(base)
        row.update({
            'result': played['result'], 'homeScore': played['homeScore'], 'awayScore': played['awayScore'],
            'replayId': played['replayId'], 'replayUrl': REPLAY_URL.format(played['replayId']),
            'playedAt': played['playedAt'], 'homePlayer': played['homePlayer'], 'awayPlayer': played['awayPlayer'],
            'forfeit': played['forfeit'], 'inactivity': played['inactivity'], 'turns': played['turns'],
            'sources': sources,
        })
        self.used.add(played['replayId'])
        self.rows.append(row)
        return row

    def unplayed(self, base, result, sources, note):
        row = dict(base)
        row.update({'result': result, 'homeScore': base['sheetScore'][0], 'awayScore': base['sheetScore'][1],
                    'replayId': None, 'replayUrl': None, 'playedAt': None, 'homePlayer': None, 'awayPlayer': None,
                    'forfeit': False, 'inactivity': False, 'turns': None, 'sources': sources, 'note': note})
        self.rows.append(row)

    def regular(self):
        weeks = self.season.sheet['weeks']
        for match in self.season.sheet['matches']:
            if match['stage'] != REGULAR_STAGE:
                continue
            home, away = match['home'], match['away']
            where = f'Week {match["week"]} {home} v {away}'
            base = {'stage': REGULAR_STAGE, 'week': match['week'], 'playoffRound': None, 'playoffSlot': None,
                    'game': None, 'home': home, 'away': away, 'sheetScore': [match['homeScore'], match['awayScore']]}
            assert match['week'] <= weeks
            sources = [match['source']]
            linked = [(replay_facts.replay_id_of(replay['url']), replay['source']) for replay in match['replays']]
            inferred = False
            if not linked:
                found = self.candidates(home, away)
                if len(found) == 1:
                    linked = [(found[0], None)]
                    inferred = True
                elif found:
                    self.season.gaps.add(REGULAR, f'{where}: no replay on the sheet and {len(found)} Discord '
                                                  f'replays between the two teams ({", ".join(found)}); none chosen.')
            played = None
            for replay_id, source in linked:
                played = self.game(home, away, replay_id, where, REGULAR)
                if played is None:
                    continue
                sources = sources + ([source] if source else post_sources(self.season.posts[replay_id]))
                break
            if played is not None:
                self.compare(where, base['sheetScore'], played)
                row = self.row(base, played, sources)
                if inferred:
                    row['note'] = 'replay found in Discord, not linked on the sheet'
                    self.season.gaps.add(REGULAR, f'{where}: the sheet links no replay; {played["replayId"]} from '
                                                  f'Discord is the only replay between the two teams and is used '
                                                  f'(sheet {match["homeScore"]}-{match["awayScore"]}, replay '
                                                  f'{played["homeScore"]}-{played["awayScore"]}).',
                                         sources[-1]['url'])
                continue
            home_score, away_score = base['sheetScore']
            if home_score == away_score:
                self.unplayed(base, None, sources, 'no game: the sheet scores it level and gives both teams a loss')
                self.season.gaps.add(REGULAR, f'{where}: no replay and no game. The sheet scores it '
                                              f'{home_score}-{away_score} and gives both teams a loss (a double '
                                              f'forfeit). The site has no such result, so it is not imported.')
            else:
                result = HOME_WIN if home_score > away_score else AWAY_WIN
                self.unplayed(base, result, sources, 'no replay: result and score from the sheet')
                self.season.gaps.add(REGULAR, f'{where}: no replay found anywhere; the sheet\'s '
                                              f'{home_score}-{away_score} is imported without per-mon stats.')

    def compare(self, where, sheet_score, played):
        home_score, away_score = sheet_score
        sheet_result = HOME_WIN if home_score > away_score else AWAY_WIN if away_score > home_score else DRAW
        if sheet_result != played['result']:
            self.season.gaps.add(SHEET, f'{where}: the sheet says {home_score}-{away_score}, the replay '
                                        f'{played["replayId"]} is a {played["homeScore"]}-{played["awayScore"]} '
                                        f'{"forfeit " if played["forfeit"] else ""}result for the other side. '
                                        f'The replay is imported.')
        elif (home_score, away_score) != (played['homeScore'], played['awayScore']):
            self.season.gaps.add(SHEET, f'{where}: the sheet says {home_score}-{away_score}, the replay ends '
                                        f'{played["homeScore"]}-{played["awayScore"]}. The replay is imported.')

    def playoffs(self):
        data = self.season.timeline['playoffs']
        seeds = {seed['who'].split(' (')[0].lower(): seed for seed in data['seeds']}
        pods = []
        rank = {}
        for seed in data['seeds']:
            if seed.get('pod') not in pods:
                pods.append(seed.get('pod'))
            rank[self.season.team_of[seed['discordId']]] = (seed['seed'], pods.index(seed.get('pod')))

        def team_of(text):
            return self.season.team_of[seeds[text.split(' (')[0].lower()]['discordId']]

        bracket = []
        for series in self.series:
            entry = {'series': series, 'teams': [team_of(series['a']), team_of(series['b'])],
                     'winner': team_of(series['winner']), 'round': series['round']}
            if series['round'] is None:
                self.exhibitions.update(game['replayId'] for game in series['games'] if game.get('replayId'))
                continue
            bracket.append(entry)

        def feeder(entry, team):
            return next((other for other in bracket
                         if other['round'] == entry['round'] - 1 and other['winner'] == team), None)

        def best(entry, team):
            earlier = feeder(entry, team)
            return min(best(earlier, side) for side in earlier['teams']) if earlier else rank[team]

        def place(entry, slot):
            entry['slot'] = slot
            for index, team in enumerate(sorted(entry['teams'], key=lambda side: best(entry, side))):
                earlier = feeder(entry, team)
                if earlier:
                    place(earlier, slot * 2 + index)

        last = max(entry['round'] for entry in bracket)
        finals = [entry for entry in bracket if entry['round'] == last]
        assert len(finals) == 1
        place(finals[0], 0)

        sheet_games = {(frozenset((match['home'], match['away'])), match['round'], match['game']): match
                       for match in self.season.sheet['matches'] if match['stage'] != REGULAR_STAGE}
        weeks = self.season.sheet['weeks']
        for entry in sorted(bracket, key=lambda item: (item['round'], item['slot'])):
            series = entry['series']
            home, away = sorted(entry['teams'], key=lambda team: rank[team])
            label = f'{series["roundName"]} {home} v {away}'
            if not series['games']:
                base = {'stage': PLAYOFF_STAGE, 'week': weeks + entry['round'], 'playoffRound': entry['round'],
                        'playoffSlot': entry['slot'], 'roundName': series['roundName'], 'game': None,
                        'home': home, 'away': away, 'sheetScore': [None, None]}
                self.unplayed(base, HOME_WIN if entry['winner'] == home else AWAY_WIN, [],
                              'forfeit: no game was played')
                self.walkovers.append({'round': entry['round'], 'roundName': series['roundName'],
                                       'slot': entry['slot'], 'home': home, 'away': away, 'winner': entry['winner'],
                                       'notes': series.get('notes') or []})
                self.season.gaps.add(PLAYOFFS, f'{label}: no game was played; {entry["winner"]} advanced and the '
                                               f'series is imported as one forfeit win with no stats. '
                                               + ' '.join(series.get('notes') or []))
                continue
            wins = {home: 0, away: 0}
            for game in sorted(series['games'], key=lambda item: item['game']):
                where = f'{label} game {game["game"]}'
                sheet_game = sheet_games.get((frozenset((home, away)), entry['round'], game['game']))
                sheet_score = None
                if sheet_game:
                    flipped = sheet_game['home'] != home
                    sheet_score = ([sheet_game['awayScore'], sheet_game['homeScore']] if flipped
                                   else [sheet_game['homeScore'], sheet_game['awayScore']])
                base = {'stage': PLAYOFF_STAGE, 'week': weeks + entry['round'], 'playoffRound': entry['round'],
                        'playoffSlot': entry['slot'], 'roundName': series['roundName'], 'game': game['game'],
                        'home': home, 'away': away, 'sheetScore': sheet_score}
                played = self.game(home, away, game['replayId'], where, PLAYOFFS)
                if played is None:
                    continue
                if sheet_score:
                    self.compare(where, sheet_score, played)
                sources = [{'kind': 'discord', 'url': game['source']}]
                if sheet_game:
                    sources = [sheet_game['source']] + [replay['source'] for replay in sheet_game['replays']] + sources
                self.row(base, played, sources)
                winner = home if played['result'] == HOME_WIN else away if played['result'] == AWAY_WIN else None
                if winner:
                    wins[winner] += 1
                if winner != team_of(game['winner']):
                    self.season.gaps.add(PLAYOFFS, f'{where}: Discord names {game["winner"]} the winner, the replay '
                                                   f'says {winner}.')
            decided = next((team for team, count in wins.items() if count >= WINS_NEEDED), None)
            if decided != entry['winner']:
                self.season.gaps.add(PLAYOFFS, f'{label}: the replays give {home} {wins[home]}-{wins[away]} {away}, '
                                               f'but {entry["winner"]} advanced.')
        return {team: seed for team, (seed, _) in rank.items()}

    def extras(self):
        """Every replay tied to the season that decided no match: remakes, exhibitions, scrims and dead links."""
        known = set(self.season.posts) | self.sheet_ids | self.playoff_ids
        found = []
        for replay_id in sorted(known - self.used):
            post = self.season.posts.get(replay_id)
            if post is not None and post.get('idKind') != SHOWDOWN_KIND:
                continue
            sources = post_sources(post) if post else []
            where = sources[0]['url'] if sources else None
            facts = replay_facts.load(replay_id)
            if facts is None:
                found.append({'replayId': replay_id, 'kind': 'dead', 'folder': None, 'teams': None, 'sources': sources})
                self.season.gaps.add(UNCOUNTED, f'{replay_id}: posted as a live battle link and never saved as a '
                                                f'replay, so there is nothing to download.', where)
                continue
            teams = self.sides(facts)
            pair = [teams[FIRST_SIDE], teams[SECOND_SIDE]]
            entry = {'replayId': replay_id, 'teams': pair, 'players': facts['players'],
                     'winner': facts['winner'], 'remaining': facts['remaining'], 'forfeit': facts['forfeit'],
                     'playedAt': stamp(facts['uploadedAt']) if facts['uploadedAt'] else None,
                     'context': (post or {}).get('context') or [], 'sources': sources}
            described = f'{replay_id} ({facts["players"].get(FIRST_SIDE)} v {facts["players"].get(SECOND_SIDE)}, ' \
                        f'{entry["playedAt"]})'
            if replay_id in self.exhibitions:
                entry.update({'kind': 'exhibition', 'folder': OTHER_FOLDER})
                self.season.gaps.add(UNCOUNTED, f'{described}: losers bracket game played for fun; kept, not '
                                                f'imported.', where)
            elif None not in pair and pair[0] != pair[1]:
                entry.update({'kind': 'remake', 'folder': REMAKE_FOLDER})
                self.season.gaps.add(UNCOUNTED, f'{described}: {pair[0]} v {pair[1]}, a second battle between two '
                                                f'league teams that is not the game on record (a remake, a voided '
                                                f'game or a friendly); kept, not imported.', where)
            else:
                entry.update({'kind': 'other', 'folder': OTHER_FOLDER})
                self.season.gaps.add(UNCOUNTED, f'{described}: does not map to two league rosters (a scrim or a '
                                                f'test); kept, not imported.', where)
            found.append(entry)
        return found

    def standings_check(self):
        """Compares the win-loss record the imported games give each team with the sheet's standings."""
        record = {team: [0, 0] for team in self.season.teams}
        for row in self.rows:
            if row['stage'] != REGULAR_STAGE or row['result'] not in (HOME_WIN, AWAY_WIN):
                continue
            winner, loser = (row['home'], row['away']) if row['result'] == HOME_WIN else (row['away'], row['home'])
            record[winner][0] += 1
            record[loser][1] += 1
        for standing in self.season.sheet['standings']:
            wins, losses = record[standing['abbreviation']]
            if (wins, losses) != (standing['wins'], standing['losses']):
                self.season.gaps.add(SHEET, f'{standing["abbreviation"]}: the sheet\'s standings say '
                                            f'{standing["wins"]}-{standing["losses"]}, the imported games give '
                                            f'{wins}-{losses}.')
        return record
