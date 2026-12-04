"""Indexes every Showdown replay posted in the Discord dumps.

usage: python discord_replays.py

Reads <data root>/discord/raw/*.json and <data root>/replays/cache, and writes
<data root>/discord/replay-posts.json (one entry per replay id) and
<data root>/discord/replay-posts-notes.md (formats, doubts, series candidates, weekly counts).
"""
import collections
import datetime
import functools
import json
import os
import re
import sys

import paths
import sources

REPLAYS_CHANNEL = 'replays'
MESSAGE_URL = 'https://discord.com/channels/{guild}/{channel}/{message}'
TEXT_LIMIT = 400
RAW_LIMIT = 200
CONTEXT_WINDOW = datetime.timedelta(minutes=10)
CONTEXT_NEIGHBOURS = 2
FOLLOW_UP_LOOKBACK = 6
FOLLOW_UP_TEXT_LIMIT = 40
SERIES_GAP = datetime.timedelta(hours=48)
SERIES_MIN = 2
SERIES_MAX = 3
STALE_UPLOAD = datetime.timedelta(days=3)
DOUBTS_FILE = 'replay-posts-doubts.json'
SIDES = ('p1', 'p2')
SELF_WORDS = ('me', 'myself', 'i')
RESULTS_CHANNEL = 'match-results'
NON_DRAFT_FORMATS = ('gen9doublescustomgame', 'gen9draft')

REPLAY_URL = re.compile(
    r'(?:https?://)?(?:replay\.pokemonshowdown\.com/|play\.pokemonshowdown\.com/battle-'
    r'|play\.loomhozer\.ca/battle-|replay\.loomhozer\.ca/)'
    r'((?:smogtours-)?[a-z0-9]+-[0-9]+(?:-[a-z0-9]+pw)?)',
    re.IGNORECASE)
SITE_URL = re.compile(r'https?://zst\.loomhozer\.ca/api/matches/(\d+)/replay', re.IGNORECASE)
ANY_URL = re.compile(r'https?://\S+')
SCORE = re.compile(r'(?<![\w.])(\d{1,2})\s*-\s*(\d{1,2})(?!\w)')
SPOILER = re.compile(r'\|\|(.*?)\|\|', re.DOTALL)
MENTION = re.compile(r'^<@!?(\d+)>$')
ANY_MENTION = re.compile(r'<@[&!]?\d+>')
NOISE = re.compile(r'\b(?:result|for|won|win)\b:?', re.IGNORECASE)
NAME_STRIP = ' \t\n!?,:;'
TABLE_ROW = re.compile(
    r'\[[^\]]*\]\([^)]*\)\s*(?P<left>[^|\n]+?)\s*\|\s*(?:\|\|)?\s*(?P<a>\d+)\s*-\s*(?P<b>\d+)\s*(?:\|\|)?\s*\|'
    r'\s*\[[^\]]*\]\([^)]*\)\s*(?P<right>[^\n]+?)\s*\n\[Replay Link\]\(<?(?P<url>[^)>]+)>?\)')
TABLE_HEADER = re.compile(r'-=+\s*(.*?)\s*=+-')

LABELS = (
    ('week', re.compile(r'\b(?:week|wk)\s*\d+\b|\bw\d{1,2}\b', re.IGNORECASE)),
    ('playoff', re.compile(
        r'\bplayoffs?\b|\bquarter\w*|\bsemi\w*|\bfinals?\b|\bqf\d?\b|\bsf\d?\b|\bbracket\b'
        r'|\bbo\s?[35]\b|\bgame\s*[1-5]\b|\bg[1-5]\b', re.IGNORECASE)),
    ('flag', re.compile(
        r"\bremakes?\b|\bredo\b|\brematch\b|\brunback\b|\bran it back\b|\bre-?played\b|\bforfeit\w*|\bff\b"
        r"|\bdq'?d?\b|doesn'?t count|\bdisregard\b|\bscrim\w*|\btest\b|\bfriendly\b|\bexhibition\b"
        r"|\bwrong link\b", re.IGNORECASE)),
    ('versus', re.compile(r'[\w.]+(?:[ \t][\w.]+)?[ \t]+vs\.?[ \t]+[\w.]+(?:[ \t][\w.]+)?', re.IGNORECASE)),
)
WEEK_LABEL = LABELS[0][1]


class Link:
    def __init__(self, replay_id, live, position, kind):
        self.replay_id = replay_id
        self.live = live
        self.position = position
        self.kind = kind


def parse_time(text):
    return datetime.datetime.fromisoformat(text)


@functools.lru_cache(maxsize=None)
def season_starts():
    """(slug, first day) per season, oldest first."""
    return tuple((season['slug'], sources.day(season['postsFrom'])) for season in sources.seasons())


@functools.lru_cache(maxsize=None)
def site_seasons():
    """The seasons played on the league server, whose games the site recorded itself."""
    return frozenset(season['slug'] for season in sources.seasons() if season.get('recordedBySite'))


def season_of(moment):
    starts = season_starts()
    chosen = starts[0][0]
    for slug, start in starts:
        if moment >= start:
            chosen = slug
    return chosen


def mask_urls(text):
    return ANY_URL.sub(lambda match: ' ' * len(match.group(0)), text)


def strip_urls(text):
    return re.sub(r'\s+', ' ', ANY_URL.sub('', text)).strip()


def link_kind(replay_id, url):
    if 'loomhozer' in url.lower():
        return 'custom-server'
    return 'showdown'


def find_links(message):
    text = message.get('content') or ''
    for embed in message.get('embeds', []):
        text += ' ' + (embed.get('url') or '')
    links = []
    for match in REPLAY_URL.finditer(text):
        replay_id = match.group(1).lower()
        live = 'battle-' in match.group(0).lower()
        links.append(Link(replay_id, live, match.start(), link_kind(replay_id, match.group(0))))
    for match in SITE_URL.finditer(text):
        links.append(Link('site-match-' + match.group(1), False, match.start(), 'site-match'))
    return links


def load_channels():
    channels = {}
    guild = None
    for path in paths.discord_dumps():
        with open(path, encoding='utf-8') as f:
            dump = json.load(f)
        if not isinstance(dump, dict) or 'messages' not in dump:
            continue
        guild = dump['channel']['guild_id']
        messages = sorted(dump['messages'], key=lambda message: int(message['id']))
        channels[dump['channel']['name']] = {'info': dump['channel'], 'messages': messages}
    return channels, guild


def load_members():
    path = os.path.join(paths.discord_dir(), 'raw', 'members.json')
    names = collections.defaultdict(set)
    with open(path, encoding='utf-8') as f:
        for member in json.load(f):
            user = member['user']
            for value in (member.get('nick'), user.get('global_name'), user.get('username')):
                if value:
                    names[value.lower()].add(user['id'])
    return {name: next(iter(ids)) for name, ids in names.items() if len(ids) == 1}


def message_url(channel, message):
    return MESSAGE_URL.format(guild=channel['info']['guild_id'], channel=channel['info']['id'], message=message['id'])


def side_of(part):
    cleaned = NOISE.sub('', part).strip(NAME_STRIP)
    mention = MENTION.match(cleaned)
    if mention:
        return mention.group(1), None
    return None, cleaned or None


def form_of(left_id, left_name, right_id, right_name):
    left = left_id or left_name
    right = right_id or right_name
    if left and right:
        kinds = {'id' if left_id else 'name', 'id' if right_id else 'name'}
        return 'mentions' if kinds == {'id'} else 'names' if kinds == {'name'} else 'mixed'
    if left or right:
        return 'single-name'
    return 'scores-only'


def build_result(message, left_part, right_part, first, second, raw):
    left_id, left_name = side_of(left_part)
    right_id, right_name = side_of(right_part)
    if not (left_id or left_name) and (right_id or right_name):
        left_id, left_name, right_id, right_name = right_id, right_name, None, None
    result = {
        'leftId': left_id, 'leftScore': first, 'rightScore': second, 'rightId': right_id,
        'messageId': message['id'], 'raw': raw[:RAW_LIMIT],
        'form': form_of(left_id, left_name, right_id, right_name)}
    if left_name:
        result['leftName'] = left_name
    if right_name:
        result['rightName'] = right_name
    return result


def resolve_names(result, poster_id, members):
    for side in ('left', 'right'):
        name = result.get(side + 'Name')
        if not name or result[side + 'Id']:
            continue
        if name.lower() in SELF_WORDS:
            result[side + 'Id'] = poster_id
            result[side + 'IdBy'] = 'poster'
        elif name.lower() in members:
            result[side + 'Id'] = members[name.lower()]
            result[side + 'IdBy'] = 'member-name'


def inline_results(message, links):
    content = message.get('content') or ''
    masked = mask_urls(content)
    segments = [(m.start(), m.group(1)) for m in SPOILER.finditer(masked)]
    if not segments:
        segments = [(m.start(), m.group(0)) for m in re.finditer(r'[^\n]+', masked)]
    found = []
    for start, text in segments:
        score = SCORE.search(text)
        if score:
            found.append((start, text, score))
    return found


def nearest_link(links, position):
    before = [link for link in links if link.position <= position]
    if before:
        return before[-1]
    return links[0] if links else None


def table_results(message, members):
    content = message.get('content') or ''
    header = TABLE_HEADER.search(content)
    rows = []
    for match in TABLE_ROW.finditer(content):
        url = REPLAY_URL.search(match.group('url'))
        if not url:
            continue
        result = build_result(
            message, match.group('left'), match.group('right'),
            int(match.group('a')), int(match.group('b')), match.group(0).split('\n')[0])
        result['form'] = 'table'
        resolve_names(result, message['author']['id'], members)
        rows.append((url.group(1).lower(), result))
    return (header.group(1) if header else None), rows


def collect_labels(text, where, message_id):
    cleaned = ANY_MENTION.sub('', mask_urls(text))
    found = []
    for kind, pattern in LABELS:
        for match in pattern.finditer(cleaned):
            found.append({'text': match.group(0).strip(), 'kind': kind, 'where': where, 'messageId': message_id})
    return found


def read_replay(replay_id, index):
    entry = index.get(replay_id)
    if not entry or entry['files'].get('.json') != 'ok':
        return 'missing' if entry else 'not-cached', None
    path = os.path.join(paths.data_root(), 'replays', 'cache', replay_id + '.json')
    with open(path, encoding='utf-8') as f:
        return 'ok', json.load(f)


def analyse_log(replay):
    sizes = {}
    pokes = collections.Counter()
    faints = collections.Counter()
    turns = 0
    winner = None
    tie = False
    forfeit = False
    inactive = False
    for line in replay['log'].split('\n'):
        parts = line.split('|')
        if len(parts) < 3:
            if len(parts) == 2 and parts[1] == 'tie':
                tie = True
            continue
        command = parts[1]
        if command == 'teamsize':
            sizes[parts[2]] = int(parts[3])
        elif command == 'poke':
            pokes[parts[2]] += 1
        elif command == 'faint':
            faints[parts[2][:2]] += 1
        elif command == 'turn':
            turns = int(parts[2])
        elif command == 'win' and winner is None:
            winner = parts[2]
        elif command == 'tie':
            tie = True
        elif command == '-message' and winner is None and not tie:
            forfeit = forfeit or parts[2].endswith(' forfeited.')
            inactive = inactive or 'due to inactivity' in parts[2]
    remaining = {side: max(sizes.get(side, pokes[side]) - faints[side], 0) for side in SIDES}
    return {
        'winner': None if tie else winner, 'tie': tie, 'turns': turns, 'remaining': remaining,
        'forfeit': forfeit, 'inactivity': inactive}


def winner_side(replay, analysis):
    names = replay['players']
    winner = analysis['winner']
    if winner is None:
        return None
    for side, name in zip(SIDES, names):
        if name == winner:
            return side
    return None


def compare_result(result, replay, analysis):
    if not result or not replay:
        return None
    remaining = analysis['remaining']
    scores = (result['leftScore'], result['rightScore'])
    if sorted(scores) != sorted(remaining.values()):
        return False
    side = winner_side(replay, analysis)
    if side is None:
        return True
    other = SIDES[1 - SIDES.index(side)]
    return remaining[side] >= remaining[other]


def discord_by_player(result, replay, analysis):
    if not result['leftId'] or not result['rightId']:
        return None
    if result['leftScore'] == result['rightScore']:
        return None
    side = winner_side(replay, analysis)
    if side is None:
        return None
    other_name = replay['players'][1 - SIDES.index(side)]
    if result['leftScore'] > result['rightScore']:
        winner_id, loser_id = result['leftId'], result['rightId']
    else:
        winner_id, loser_id = result['rightId'], result['leftId']
    return {analysis['winner']: winner_id, other_name: loser_id}


def message_form(channel_name, message, links, inline):
    parts = []
    if all(link.live for link in links):
        parts.append('live link')
    elif not any(link.live for link in links):
        parts.append('saved replay link')
    else:
        parts.append('live and saved links')
    kinds = {link.kind for link in links}
    if kinds != {'showdown'}:
        parts.append('/'.join(sorted(kinds)))
    if len({link.replay_id for link in links}) > 1:
        parts.append('several replays')
    if '<@&' in (message.get('content') or ''):
        parts.append('role ping')
    if inline:
        parts.append('result in same message')
    if any(item['kind'] in ('week', 'playoff') for item in collect_labels(message.get('content') or '', '', '')):
        parts.append('week or game label')
    if message.get('message_reference'):
        parts.append('reply')
    if channel_name != REPLAYS_CHANNEL:
        parts.append('in #' + channel_name)
    return ', '.join(parts)


def to_id(name):
    return re.sub(r'[^a-z0-9]', '', name.lower())


def post_link(post):
    return f"[{post['postedAt'][:10]}]({post['messageUrl']})"


def table(header, rows):
    lines = ['| ' + ' | '.join(header) + ' |', '|' + '---|' * len(header)]
    lines.extend('| ' + ' | '.join(str(cell) for cell in row) + ' |' for row in rows)
    return lines


def player_label(entry):
    names = entry['players']
    mapping = entry.get('discordByPlayer', {})
    return ' vs '.join(names[side] + (f" ({mapping[names[side]]})" if names[side] in mapping else '') for side in SIDES)


def own_labels(entry):
    return list(dict.fromkeys(
        item['text'] for item in entry['contextDetail']
        if item['kind'] in ('week', 'playoff') and item['where'] in ('same', 'reply')))


def find_series(group):
    pairs = collections.defaultdict(list)
    for entry in group:
        if entry['players']:
            key = tuple(sorted(to_id(name) for name in entry['players'].values()))
            pairs[key].append((parse_time(entry['uploadedAt']), entry))
    chains = []
    for items in pairs.values():
        items.sort(key=lambda item: item[0])
        chain = [items[0]]
        for item in items[1:]:
            if item[0] - chain[-1][0] <= SERIES_GAP:
                chain.append(item)
            else:
                chains.append(chain)
                chain = [item]
        chains.append(chain)
    return sorted((chain for chain in chains if len(chain) >= SERIES_MIN), key=lambda chain: chain[0][0])


def write_notes(entries, channels, forms, form_examples, unattached, follow_ups, message_links, index):
    out = ['# Discord replay posts: notes', '',
           'Written by `tools/history/discord_replays.py` next to `replay-posts.json`. Every list below is computed, not curated.', '']
    seasons = sorted({entry['season'] for entry in entries})
    groups = {slug: [entry for entry in entries if entry['season'] == slug] for slug in seasons}

    out += ['## Counts per season', '']
    rows = []
    for slug in seasons:
        group = groups[slug]
        rows.append([
            slug, len(group), sum(1 for e in group if e['download'] == 'ok'), sum(1 for e in group if e['result']),
            sum(1 for e in group if e['resultMatchesReplay'] is True), sum(1 for e in group if e['resultMatchesReplay'] is False),
            sum(1 for e in group if not e['result']), sum(1 for e in group if e['result'] and e['resultMatchesReplay'] is None),
            sum(1 for e in group if e['forfeit']), sum(1 for e in group if e.get('tie'))])
    out += table(['season', 'replays', 'downloaded', 'result line', 'result matches replay', 'contradicts',
                  'no result line', 'result but not checkable', 'forfeit in log', 'tie'], rows)
    on_site = ', '.join(sorted(site_seasons())) or 'no season'
    out += ['', f'Season is by the earliest post (see `seasonBy`). Seasons on the league server ({on_site}) post live links as battle ids '
            'on its own host and later replays as site links (`/api/matches/N/replay`); neither is in the Showdown cache, '
            'so they have `download` = `not-cached` and no player data.', '']

    out += ['## Post formats (messages containing a replay link)', '']
    out += table(['form', 'messages', 'example'], [[key, count, f'[link]({form_examples[key]})'] for key, count in forms.most_common()])
    replay_messages = channels[REPLAYS_CHANNEL]['messages']
    no_link = [m for position, m in enumerate(replay_messages) if not message_links[(REPLAYS_CHANNEL, position)]]
    ping_only = [m for m in no_link if re.fullmatch(r'\s*<@&\d+>\s*', m.get('content') or '')]
    out += ['', f'#replays messages without a link: {len(no_link)} ({len(ping_only)} are only a role ping, '
            f'{follow_ups} are score follow-ups attached to the previous link, the rest is chat).', '']
    result_forms = collections.Counter(
        (e['result']['form'], e['result'].get('attachedBy', 'same message or table')) for e in entries if e['result'])
    out += table(['result form', 'attached by', 'replays'], [[form, by, count] for (form, by), count in result_forms.most_common()])
    out += ['', 'Forms: `mentions` = `<@id> N-M <@id>`; `names` = names on both sides; `single-name` = `||Name N-M||` or `||N-M for Name||`, '
            'read as: the named person won with N Pokemon left (M is the loser); `table` = the #match-results post, `Name | N - M | Name`; '
            '`scores-only` = no name. `leftIdBy`/`rightIdBy` say how a name became a Discord id (`poster` for "me", `member-name` for an exact '
            'unique match against the server member list); other names stay names.', '']

    out += ['## Could not parse or attach', '']
    out.append(f'Score-like text that could not be tied to a replay: {len(unattached)}.')
    out += [f'- {url}: {reason}: `{text!r}`' for url, text, reason in unattached]
    named_only = [m for name, ch in channels.items() for position, m in enumerate(ch['messages'])
                  if not message_links[(name, position)] and re.search(r'pokemonshowdown\.com|loomhozer\.ca', m.get('content') or '')]
    out.append(f'Messages naming a Showdown or custom-server address but no replay id: {len(named_only)}.')
    out += [f"- {m['timestamp'][:10]} `{m['content'][:RAW_LIMIT]!r}`" for m in named_only]
    unmatched_tables = []
    for name, ch in channels.items():
        for position, m in enumerate(ch['messages']):
            links = message_links[(name, position)]
            _, rows = table_results(m, {})
            if rows and len({link.replay_id for link in links}) != len(rows):
                unmatched_tables.append(m)
    out.append(f'#match-results posts where the number of table rows differs from the replay links: {len(unmatched_tables)}.')
    out += ['']

    out += ['## Replays posted more than once, or by unexpected people', '']
    repeated = []
    for entry in entries:
        saved = [p for p in entry['posts'] if not p['live'] and p['channel'] != RESULTS_CHANNEL]
        live = [p for p in entry['posts'] if p['live']]
        if len(saved) > 1 or len(live) > 1:
            repeated.append((entry, len(saved), len(live)))
    out.append(f'Replays with two or more saved-link posts, or two or more live-link posts: {len(repeated)}.')
    for entry, saved, live in repeated:
        out.append(f"- `{entry['id']}` ({entry['season']}): {saved} saved, {live} live: "
                   + ', '.join(f"{post_link(p)} {p['author']}" + ('' if p['channel'] == REPLAYS_CHANNEL else f" #{p['channel']}") for p in entry['posts']))
    elsewhere = [e for e in entries if any(p['channel'] not in (REPLAYS_CHANNEL, RESULTS_CHANNEL) for p in e['posts'])]
    out += ['', f'Replays also (or only) posted outside #replays and #match-results (the staff results post lists replays by design): {len(elsewhere)}.']
    for entry in elsewhere:
        out.append(f"- `{entry['id']}` ({entry['season']}): " + ', '.join(
            f"#{p['channel']} {post_link(p)} {p['author']}" for p in entry['posts'] if p['channel'] not in (REPLAYS_CHANNEL, RESULTS_CHANNEL)))
    outsiders = collections.Counter()
    checked = 0
    for entry in entries:
        known = set(entry.get('discordByPlayer', {}).values())
        if entry['result'] and entry['result']['leftId'] and entry['result']['rightId']:
            known |= {entry['result']['leftId'], entry['result']['rightId']}
        if not known:
            continue
        checked += 1
        for post in entry['posts']:
            if post['channel'] == REPLAYS_CHANNEL and post['authorId'] not in known:
                outsiders[post['author']] += 1
    out += ['', f'Posts in #replays by someone other than the two players, over the {checked} replays whose players are known as Discord ids: '
            + (', '.join(f'{name} {count}' for name, count in outsiders.most_common()) or 'none') + '.',
            '(League staff and spectators often post the saved link for others, so this is a hint, not an error.)', '']
    stale = []
    for entry in entries:
        if entry['uploadedAt']:
            gap = parse_time(entry['posts'][0]['postedAt']) - parse_time(entry['uploadedAt'])
            if gap > STALE_UPLOAD:
                stale.append((entry, gap))
    out.append(f'Replays first posted more than {STALE_UPLOAD.days} days after Showdown saved them (old games reposted): {len(stale)}.')
    out += [f"- `{e['id']}` uploaded {e['uploadedAt'][:10]}, first posted {post_link(e['posts'][0])} by {e['posts'][0]['author']}" for e, _ in stale]
    out += ['']

    out += ['## Result lines that contradict the replay', '']
    for slug in seasons:
        bad = [e for e in groups[slug] if e['resultMatchesReplay'] is False]
        out.append(f'{slug}: {len(bad)}')
        for e in bad:
            r = e['result']
            out.append(f"- `{e['id']}` {post_link(e['posts'][0])}: result `{r['raw']}` ({r['leftScore']}-{r['rightScore']}), replay winner {e['winner']}, "
                       f"remaining {e['remaining']}, forfeit {e['forfeit']}, inactivity {e['inactivity']}, turns {e['turns']}, message {r['messageId']}")
    repeated_results = [e for e in entries if e.get('otherResults')]
    conflicting = [e for e in repeated_results if len({tuple(sorted((r['leftScore'], r['rightScore']))) for r in [e['result']] + e['otherResults']}) > 1]
    out += ['', f'Replays with more than one result line: {len(repeated_results)} ({len(repeated_results) - len(conflicting)} agree on the two scores, {len(conflicting)} disagree). '
            'The first line by message id is `result`, the others are `otherResults`.']
    for e in conflicting:
        out.append(f"- `{e['id']}`: " + ' / '.join(f"{r['leftScore']}-{r['rightScore']} ({r['form']}, {r['messageId']})" for r in [e['result']] + e['otherResults']))
    out += ['']

    out += ['## Replays with no result line', '']
    for slug in seasons:
        missing = [e for e in groups[slug] if not e['result']]
        out.append(f'{slug}: {len(missing)} of {len(groups[slug])}')
        if slug not in site_seasons():
            out.append('  ' + ', '.join(f"`{e['id']}` ({e['posts'][0]['postedAt'][:10]})" for e in missing))
    out += ['', f'({on_site} posts carry no result: the league server records games itself.)', '']

    out += ['## Possible non-league games', '']
    flag_words = re.compile(r'scrim|test|friendly|exhibition|doesn.?t count|disregard|remake|redo|rematch|runback|ran it back|replayed|wrong link|forfeit|dq', re.I)
    doubtful = []
    for e in entries:
        reasons = []
        if e['formatId'] in NON_DRAFT_FORMATS:
            reasons.append('format ' + e['formatId'])
        words = sorted({item['text'].lower() for item in e['contextDetail'] if item['kind'] == 'flag' and flag_words.search(item['text'])})
        if words:
            reasons.append('says ' + ', '.join(words))
        if any(p['channel'] not in (REPLAYS_CHANNEL, RESULTS_CHANNEL) for p in e['posts']):
            reasons.append('posted outside #replays')
        if reasons:
            doubtful.append((e, reasons))
    out.append(f'Replays with a doubt flag: {len(doubtful)}.')
    out += [f"- `{e['id']}` ({e['season']}, {e['posts'][0]['postedAt'][:10]}, {player_label(e) if e['players'] else 'no players'}): {'; '.join(r)} {post_link(e['posts'][0])}" for e, r in doubtful]
    out += ['']

    out += ['## Likely best-of-three series (same two players, 2 to 3 replays, each within 48 hours of the previous upload)', '']
    out.append('Grouped by the two Showdown names in the replay, by upload time. Chains longer than 3 are marked: they are usually repeat matchups or remakes. '
               'Regular-season rematches inside two days would also show up here, so check against the weekly table.')
    for slug in seasons:
        chains = find_series(groups[slug])
        out += ['', f'### {slug}: {len(chains)} chains']
        if slug in site_seasons():
            out.append('No Showdown player data: the season ran on the league server. Posts labelled game 1/2/3 are in the replay entries `context`.')
            continue
        for chain in chains:
            e0 = chain[0][1]
            size = len(chain)
            tag = '' if size <= SERIES_MAX else ' (longer than 3)'
            parts = []
            for moment, e in chain:
                parts.append(f"{moment.strftime('%Y-%m-%d %H:%M')} `{e['id']}` winner {e['winner']} {e['remaining']['p1']}-{e['remaining']['p2']}"
                             + (f" [{', '.join(own_labels(e))}]" if own_labels(e) else ''))
            out.append(f"- {player_label(e0)}{tag}: " + '; '.join(parts))
    out += ['']

    out += ['## Missing downloads', '']
    for e in (e for e in entries if e['download'] == 'missing'):
        out.append(f"### `{e['id']}` ({e['season']})")
        for p in e['posts']:
            out.append(f"- {post_link(p)} #{p['channel']} {p['author']} ({'live' if p['live'] else 'saved'}): `{p['text']!r}`")
        if e['result']:
            out.append(f"- result line: `{e['result']['raw']}`")
        for p in e['posts']:
            messages = channels[p['channel']]['messages']
            position = next(i for i, m in enumerate(messages) if m['id'] == p['messageId'])
            post_time = parse_time(messages[position]['timestamp'])
            for offset in range(-CONTEXT_NEIGHBOURS, CONTEXT_NEIGHBOURS + 1):
                if offset == 0 or not 0 <= position + offset < len(messages):
                    continue
                near = messages[position + offset]
                if abs(parse_time(near['timestamp']) - post_time) <= CONTEXT_WINDOW:
                    out.append(f"- nearby message ({offset:+d}) {near['timestamp'][:16]} {near['author']['username']}: `{near.get('content', '')[:TEXT_LIMIT]!r}`")
        if e['contextDetail']:
            out.append('- context: ' + '; '.join(f"{i['text']} ({i['kind']}, {i['where']})" for i in e['contextDetail']))
    not_cached = [e for e in entries if e['download'] == 'not-cached']
    out += ['', f'Entries with no cache entry at all (custom server or site ids): {len(not_cached)}.', '']

    out += ['## Replays posted per calendar week (weeks start on Monday, by the earliest post)', '']
    for slug in seasons:
        group = groups[slug]
        days = [parse_time(e['posts'][0]['postedAt']).date() for e in group]
        first = min(days) - datetime.timedelta(days=min(days).weekday())
        last = max(days)
        out += ['', f'### {slug}', '']
        rows = []
        cursor = first
        while cursor <= last:
            members_of_week = [e for e, d in zip(group, days) if cursor <= d < cursor + datetime.timedelta(days=7)]
            labels = sorted({i['text'].lower() for e in members_of_week for i in e['contextDetail']
                             if i['kind'] in ('week', 'playoff') and i['where'] in ('same', 'reply')})
            rows.append([cursor.isoformat(), len(members_of_week), sum(1 for e in members_of_week if e['result']), ', '.join(labels)])
            cursor += datetime.timedelta(days=7)
        out += table(['week starting', 'replays', 'with result', 'labels in the posts'], rows)
    out += ['']

    unresolved = collections.Counter()
    for e in entries:
        for r in [e['result']] if e['result'] else []:
            for side in ('left', 'right'):
                if r.get(side + 'Name') and not r[side + 'Id']:
                    unresolved[r[side + 'Name']] += 1
    out += ['## Doubts', '']
    out += [f'- {text}' for text in doubts()]
    out.append('- Names in result lines that stayed names (no Discord id): '
               + ', '.join(f'{name} x{count}' for name, count in unresolved.most_common()) + '.')
    with open(os.path.join(paths.discord_dir(), 'replay-posts-notes.md'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(out) + '\n')


def doubts():
    """The hand-kept caveats about this index, kept beside it."""
    path = os.path.join(paths.discord_dir(), DOUBTS_FILE)
    if not os.path.exists(path):
        return []
    with open(path, encoding='utf-8') as f:
        return json.load(f)


def main():
    sys.stdout.reconfigure(encoding='utf-8')
    channels, guild = load_channels()
    members = load_members()
    with open(os.path.join(paths.data_root(), 'replays', 'cache', '_index.json'), encoding='utf-8') as f:
        index = json.load(f)

    message_links = {}
    posts = collections.defaultdict(list)
    post_refs = collections.defaultdict(list)
    forms = collections.Counter()
    form_examples = {}
    for channel_name, channel in channels.items():
        for position, message in enumerate(channel['messages']):
            links = find_links(message)
            message_links[(channel_name, position)] = links
            if not links:
                continue
            table_header, table_rows = table_results(message, members)
            inline = [] if table_rows else inline_results(message, links)
            key = 'match-results table' if table_rows else message_form(channel_name, message, links, inline)
            forms[key] += 1
            form_examples.setdefault(key, message_url(channel, message))
            seen = set()
            for link in links:
                if link.replay_id in seen:
                    continue
                seen.add(link.replay_id)
                live = all(other.live for other in links if other.replay_id == link.replay_id)
                posts[link.replay_id].append({
                    'channel': channel_name, 'messageId': message['id'],
                    'messageUrl': message_url(channel, message), 'postedAt': message['timestamp'],
                    'authorId': message['author']['id'], 'author': message['author']['username'],
                    'live': live, 'text': (message.get('content') or '')[:TEXT_LIMIT]})
                post_refs[link.replay_id].append((channel_name, position))

    results = collections.defaultdict(list)
    unattached = []
    follow_ups = 0
    for channel_name, channel in channels.items():
        messages = channel['messages']
        for position, message in enumerate(messages):
            links = message_links[(channel_name, position)]
            poster = message['author']['id']
            table_header, table_rows = table_results(message, members)
            if table_rows:
                for replay_id, result in table_rows:
                    results[replay_id].append(result)
                continue
            for start, text, score in inline_results(message, links):
                first, second = int(score.group(1)), int(score.group(2))
                raw = strip_urls(message.get('content') or '')
                result = build_result(message, text[:score.start()], text[score.end():], first, second, raw)
                resolve_names(result, poster, members)
                if links:
                    target = nearest_link(links, start)
                    results[target.replay_id].append(result)
                    continue
                if channel_name != REPLAYS_CHANNEL:
                    continue
                remainder = len(SCORE.sub('', text).replace('|', '').strip())
                if remainder > FOLLOW_UP_TEXT_LIMIT:
                    unattached.append((message_url(channel, message), message['content'][:RAW_LIMIT], 'long text with a score'))
                    continue
                target_id = None
                reply = message.get('referenced_message')
                if reply:
                    reply_links = find_links(reply)
                    if reply_links:
                        target_id = reply_links[-1].replay_id
                if target_id is None:
                    moment = parse_time(message['timestamp'])
                    for back in range(1, FOLLOW_UP_LOOKBACK + 1):
                        if position - back < 0:
                            break
                        earlier = messages[position - back]
                        if moment - parse_time(earlier['timestamp']) > CONTEXT_WINDOW:
                            break
                        earlier_links = message_links[(channel_name, position - back)]
                        if earlier_links:
                            target_id = earlier_links[-1].replay_id
                            break
                if target_id is None:
                    unattached.append((message_url(channel, message), message['content'][:RAW_LIMIT], 'no replay link in the previous messages'))
                    continue
                result['attachedBy'] = 'following-message'
                follow_ups += 1
                results[target_id].append(result)

    entries = []
    for replay_id, replay_posts in posts.items():
        replay_posts.sort(key=lambda post: parse_time(post['postedAt']))
        earliest = replay_posts[0]
        moment = parse_time(earliest['postedAt'])
        entry_results = sorted(results.get(replay_id, []), key=lambda result: int(result['messageId']))
        status, replay = read_replay(replay_id, index)
        link_kinds = {link.kind for ref in post_refs[replay_id] for link in message_links[ref] if link.replay_id == replay_id}
        entry = {
            'id': replay_id, 'idKind': sorted(link_kinds)[0],
            'season': season_of(moment),
            'seasonBy': f"earliest post {earliest['postedAt']} in #{earliest['channel']} (message {earliest['messageId']})",
            'posts': replay_posts,
            'result': entry_results[0] if entry_results else None}
        if len(entry_results) > 1:
            entry['otherResults'] = entry_results[1:]
        details = []
        for channel_name, position in post_refs[replay_id]:
            channel = channels[channel_name]
            messages = channel['messages']
            message = messages[position]
            post_time = parse_time(message['timestamp'])
            table_header, table_rows = table_results(message, members)
            if table_rows:
                details.extend(collect_labels(table_header or '', 'same', message['id']))
                continue
            details.extend(collect_labels(message.get('content') or '', 'same', message['id']))
            reply = message.get('referenced_message')
            if reply:
                details.extend(collect_labels(reply.get('content') or '', 'reply', reply['id']))
            for offset in range(-CONTEXT_NEIGHBOURS, CONTEXT_NEIGHBOURS + 1):
                neighbour_position = position + offset
                if offset == 0 or not 0 <= neighbour_position < len(messages):
                    continue
                neighbour = messages[neighbour_position]
                if abs(parse_time(neighbour['timestamp']) - post_time) > CONTEXT_WINDOW:
                    continue
                other_ids = {link.replay_id for link in message_links[(channel_name, neighbour_position)]}
                if other_ids - {replay_id}:
                    continue
                where = ('before ' if offset < 0 else 'after ') + str(abs(offset))
                details.extend(collect_labels(neighbour.get('content') or '', where, neighbour['id']))
        for result in entry_results:
            if result['messageId'] not in {post['messageId'] for post in replay_posts}:
                follow = next(
                    (message for channel in channels.values() for message in channel['messages']
                     if message['id'] == result['messageId']), None)
                if follow:
                    details.extend(collect_labels(follow.get('content') or '', 'result message', follow['id']))
        unique = []
        seen_details = set()
        for item in details:
            key = (item['text'].lower(), item['where'], item['messageId'])
            if key not in seen_details:
                seen_details.add(key)
                unique.append(item)
        entry['context'] = list(dict.fromkeys(item['text'] for item in unique))
        entry['contextDetail'] = unique
        entry['download'] = status
        entry.update({'players': None, 'winner': None, 'uploadedAt': None, 'format': None, 'formatId': None,
                      'turns': None, 'remaining': None, 'forfeit': None, 'inactivity': None})
        analysis = None
        if replay:
            analysis = analyse_log(replay)
            entry.update({
                'players': {'p1': replay['players'][0], 'p2': replay['players'][1]},
                'winner': analysis['winner'], 'uploadedAt': datetime.datetime.fromtimestamp(
                    replay['uploadtime'], datetime.timezone.utc).isoformat(),
                'format': replay['format'], 'formatId': replay['formatid'], 'turns': analysis['turns'],
                'remaining': analysis['remaining'], 'forfeit': analysis['forfeit'],
                'inactivity': analysis['inactivity']})
            if analysis['tie']:
                entry['tie'] = True
        entry['resultMatchesReplay'] = compare_result(entry['result'], replay, analysis)
        if entry['resultMatchesReplay']:
            mapping = discord_by_player(entry['result'], replay, analysis)
            if mapping:
                entry['discordByPlayer'] = mapping
        entries.append(entry)

    entries.sort(key=lambda entry: parse_time(entry['posts'][0]['postedAt']))
    target = os.path.join(paths.discord_dir(), 'replay-posts.json')
    with open(target, 'w', encoding='utf-8') as f:
        json.dump(entries, f, ensure_ascii=False, indent=1)

    write_notes(entries, channels, forms, form_examples, unattached, follow_ups, message_links, index)
    print('replays', len(entries), 'follow-up results', follow_ups, 'unattached', len(unattached))
    for slug in sorted({entry['season'] for entry in entries}):
        group = [entry for entry in entries if entry['season'] == slug]
        print(slug, len(group), 'result', sum(1 for e in group if e['result']),
              'match', sum(1 for e in group if e['resultMatchesReplay'] is True),
              'contradict', sum(1 for e in group if e['resultMatchesReplay'] is False))


if __name__ == '__main__':
    main()
