"""What one cached replay says: who played, what each side brought, who won and with how many left."""
import datetime
import json
import os

import paths
import species

SIDES = ('p1', 'p2')
SIDE_LENGTH = 2
FORFEIT_MARKER = ' forfeited.'
INACTIVITY_MARKER = ' lost due to inactivity.'


def cache_path(replay_id, extension='.json'):
    return os.path.join(paths.data_root(), 'replays', 'cache', replay_id + extension)


def replay_id_of(url):
    return url.rstrip('/').rsplit('/', 1)[1].split('?')[0].lower()


def load(replay_id):
    """The facts of a cached replay, or None when it was never downloaded."""
    path = cache_path(replay_id)
    if not os.path.exists(path):
        return None
    with open(path, encoding='utf-8') as f:
        raw = json.load(f)
    facts = parse_log(raw.get('log') or '')
    facts['id'] = replay_id
    facts['format'] = raw.get('formatid') or raw.get('format')
    uploaded = raw.get('uploadtime')
    facts['uploadedAt'] = (
        datetime.datetime.fromtimestamp(uploaded, datetime.timezone.utc).isoformat().replace('+00:00', 'Z')
        if uploaded else None)
    return facts


def parse_log(log):
    players = {}
    brought = {side: [] for side in SIDES}
    sizes = {}
    faints = {side: 0 for side in SIDES}
    winner = None
    tie = False
    forfeit = False
    inactivity = False
    turns = 0
    for line in log.split('\n'):
        if not line.startswith('|'):
            continue
        parts = line.rstrip('\r').split('|')
        kind = parts[1] if len(parts) > 1 else ''
        if kind == 'player' and len(parts) > 3 and parts[3]:
            players[parts[2]] = parts[3]
        elif kind == 'teamsize' and len(parts) > 3:
            sizes[parts[2]] = int(parts[3])
        elif kind in ('poke', 'switch', 'drag', 'replace') and len(parts) > 3:
            side = parts[2][:SIDE_LENGTH]
            name = parts[3].split(',')[0].strip()
            if side in brought and name and name not in brought[side]:
                brought[side].append(name)
        elif kind == 'faint' and len(parts) > 2:
            side = parts[2][:SIDE_LENGTH]
            if side in faints:
                faints[side] += 1
        elif kind == 'turn' and len(parts) > 2:
            turns = int(parts[2])
        elif kind == 'win' and len(parts) > 2:
            winner = parts[2].strip()
        elif kind == 'tie':
            tie = True
        elif kind == '-message' and len(parts) > 2:
            forfeit = forfeit or parts[2].endswith(FORFEIT_MARKER)
            inactivity = inactivity or parts[2].endswith(INACTIVITY_MARKER)
    for side in SIDES:
        sizes.setdefault(side, len(brought[side]))
    winner_side = next((side for side, name in players.items() if winner and name.lower() == winner.lower()), None)
    return {
        'players': players,
        'brought': brought,
        'sizes': sizes,
        'remaining': {side: max(0, sizes[side] - faints[side]) for side in SIDES},
        'winner': winner,
        'winnerSide': winner_side,
        'tie': tie,
        'forfeit': forfeit,
        'inactivity': inactivity,
        'turns': turns,
    }


def owner_counts(names, rosters):
    """How many of a side's mons each team drafted. rosters maps team key to {base id: mon}."""
    counts = {}
    for name in names:
        for team, roster in rosters.items():
            if species.resolve(roster, name) is not None:
                counts[team] = counts.get(team, 0) + 1
    return counts


def side_team(facts, side, rosters):
    """The team that drafted a strict majority of a side's mons, as the site's scorer requires, else None."""
    counts = owner_counts(facts['brought'][side], rosters)
    if not counts:
        return None, counts
    team, owned = max(counts.items(), key=lambda item: item[1])
    size = facts['sizes'][side]
    return (team if size > 0 and owned * 2 > size else None), counts
