"""Rebuild each season's draft from the draft bot's messages in #drafting.

Reads <data root>/discord/raw/drafting.json and members.json, writes
<data root>/discord/draft-<slug>.json and prints the verification of every season.
"""
import collections
import datetime
import difflib
import functools
import json
import os
import re
import sys
import unicodedata

import paths
import sources

RAW_FILE = 'drafting.json'
MEMBERS_FILE = 'members.json'

TIER_SLOTS = {'S': 1, 'A': 2, 'B': 3, 'C': 4}
TOTAL_SLOTS = sum(TIER_SLOTS.values())
SKIPS_PER_COACH = 5
SNAKE_PASSES = TOTAL_SLOTS + SKIPS_PER_COACH
TIER_OPTION_COUNTS = {3: 'S', 4: 'A', 5: 'B', 7: 'C'}
TERA_TYPES = (
    'Normal', 'Fire', 'Water', 'Electric', 'Grass', 'Ice', 'Fighting', 'Poison', 'Ground', 'Flying',
    'Psychic', 'Bug', 'Rock', 'Ghost', 'Dragon', 'Dark', 'Steel', 'Fairy', 'Stellar',
)
FUZZY_CUTOFF = 0.88
PING_FOLLOW_SECONDS = 600
SYMBOL_CATEGORIES = ('So', 'Sk')
VARIATION_SELECTORS = ('\ufe0f', '\u200d')

RDB = 'Random Draft Bot'
JALAPINEBOT = 'Jalapinebot'

ANNOTATIONS_FILE = 'draft-annotations.json'


def draft_seasons():
    """Every season with a draft window, as {slug, bot, from, until}."""
    return [dict(season['draft'], slug=season['slug']) for season in sources.seasons() if season.get('draft')]


@functools.lru_cache(maxsize=None)
def annotations():
    """The hand-kept reading aids for the draft channel, kept beside the dumps: a season's changes after
    its draft, what a human message meant, and option replacements too oddly worded to parse."""
    path = os.path.join(paths.discord_dir(), ANNOTATIONS_FILE)
    kept = {}
    if os.path.exists(path):
        with open(path, encoding='utf-8') as f:
            kept = json.load(f)
    return {
        'postDraftChanges': kept.get('postDraftChanges', {}),
        'manualMessages': kept.get('manualMessages', {}),
        'curatedRerolls': {message: [tuple(line) for line in lines]
                           for message, lines in kept.get('curatedRerolls', {}).items()},
        'curatedRerollOwners': kept.get('curatedRerollOwners', {}),
    }

MENTION = re.compile(r'<@!?(\d+)>')
PING_ONLY = re.compile(r'^(\s*<@!?\d+>\s*)+$')
REROLL_SPLIT = re.compile(r'\s*-?>\s*')
REROLL_LINE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9'.:% -]*?\s*-?>\s*[A-Za-z0-9][A-Za-z0-9'.:% \[\]()-]*$")
MAX_NAME_WORDS = 3
REPLACE_WITH = re.compile(r'^replace (.+?) with (.+)$', re.I)
OVER = re.compile(r'^(\S+(?: \S+)? \[[A-Za-z]+\]) over (.+)$', re.I)
ALSO = re.compile(r'^also\s+', re.I)
REROLL_TERA = re.compile(r'^(.*?)\s*[\[(]?(' + '|'.join(TERA_TYPES) + r')[\])]?\s*$', re.I)
LIST_ITEM = re.compile(r'^\d+\. (.+?) - \((\w) Tier\)$')
OPTION_ITEM = re.compile(r'^\d+\s*[.|]\s*(.+)$')
NAME_TERA = re.compile(r'^(.*?) \[([^\]]+)\]$')
B3_ITEM = re.compile(r'^([SABC]) \| (.+)$')


def key(name):
    return re.sub(r'[^a-z0-9]', '', name.lower())


def clean_markup(text):
    kept = [c for c in text if unicodedata.category(c) not in SYMBOL_CATEGORIES and c not in VARIATION_SELECTORS]
    return re.sub(r'[~*_`]+', '', ''.join(kept)).strip()


def same_name(wanted, actual):
    left, right = key(wanted), key(actual)
    if left == right:
        return True
    words = [key(w) for w in re.split(r'[\s-]+', wanted.strip()) if key(w)]
    if len(words) > 1 and right.startswith(words[0]) and right.endswith(words[-1]):
        return True
    return difflib.SequenceMatcher(None, left, right).ratio() >= FUZZY_CUTOFF


def split_tera(text):
    found = NAME_TERA.match(text.strip())
    if found:
        return found.group(1).strip(), found.group(2).strip().title()
    return text.strip(), None


def parse_options(block):
    options = []
    for line in block.strip().split('\n'):
        found = OPTION_ITEM.match(line.strip())
        if found:
            name, tera = split_tera(found.group(1))
            options.append({'name': name, 'teraType': tera})
    return options


def parse_roster(block):
    entries = []
    for line in block.strip().split('\n'):
        line = line.strip()
        found = LIST_ITEM.match(line)
        if found:
            name, tera = split_tera(found.group(1))
            entries.append({'name': name, 'teraType': tera, 'tier': found.group(2)})
            continue
        found = B3_ITEM.match(line)
        if found:
            name, tera = split_tera(found.group(2))
            entries.append({'name': name, 'teraType': tera, 'tier': found.group(1)})
    return entries


def roster_signature(entries):
    return sorted((key(e['name']), (e['teraType'] or '').lower(), e['tier']) for e in entries)


def mentions_in(text):
    return MENTION.findall(text)


def load_raw():
    base = os.path.join(paths.discord_dir(), 'raw')
    with open(os.path.join(base, RAW_FILE), encoding='utf-8') as handle:
        messages = json.load(handle)['messages']
    with open(os.path.join(base, MEMBERS_FILE), encoding='utf-8') as handle:
        members = json.load(handle)
    return messages, members


def season_messages(messages, season):
    return [m for m in messages if season['from'] <= m['timestamp'][:10] < season['until']]


class Draft:
    def __init__(self, season, messages, people):
        self.season = season
        self.people = people
        self.events = []
        self.after = []
        self.gaps = []
        self.attempts = []
        self.participants = []
        self.order = []
        self.started_at = None
        self.first_turn_at = None
        self.ended_at = None
        self.closed_at = None
        self.turn_number = 0
        self.cur = None
        self.last_turn = {}
        self.removed = {}
        self.turn_of_pick = {}
        self.picks_since_list = collections.defaultdict(list)
        self.bot_state = collections.defaultdict(list)
        self.effective = collections.defaultdict(list)
        self.bot_last_list = {}
        self.picks_by_user = collections.Counter()
        self.passes_by_user = collections.Counter()
        self.completed_skips = collections.Counter()
        self.bot_shapes = collections.Counter()
        self.unparsed = []
        self.pending_start = None
        self.last_confirm = None
        self.skip_notes = []
        self.state_checks = 0
        self.state_mismatches = []
        self.username_ids = {}

    def gap(self, kind, detail, message_ids):
        self.gaps.append({'kind': kind, 'detail': detail, 'messageIds': list(message_ids)})

    def stamp(self, message):
        return message['timestamp']

    def check_state(self, user, roster, message, label):
        self.state_checks += 1
        expected = roster_signature(self.bot_state[user])
        actual = roster_signature(roster)
        self.bot_last_list[user] = roster
        self.picks_since_list[user] = []
        if expected != actual:
            self.state_mismatches.append((user, label, message['id']))
            self.gap(
                'bot-state-diverged',
                f'{label}: the bot lists {len(roster)} mons for {user} but the reconstruction holds {len(self.bot_state[user])}',
                [message['id']],
            )
            self.bot_state[user] = [dict(e) for e in roster]

    def open_turn(self, message, user, **extra):
        self.close_turn(message, 'a new turn started with no pick or skip')
        self.cur = {
            'userId': user,
            'turnAt': self.stamp(message),
            'turnMessageId': message['id'],
            'rolls': [],
            'done': False,
        }
        self.cur.update(extra)
        self.last_turn[user] = self.cur

    def close_turn(self, message, reason):
        cur = self.cur
        if cur is None or cur['done'] or cur.get('explained'):
            self.cur = None
            return
        if cur['rolls']:
            last = cur['rolls'][-1]
            self.events.append({
                'kind': 'void',
                'turn': cur['turn'],
                'userId': cur['userId'],
                'tier': last['tier'],
                'offered': last['offered'],
                'detail': reason,
                'at': self.stamp(message),
                'messageIds': [cur['turnMessageId']] + [r['messageId'] for r in cur['rolls']],
            })
            self.gap('void-turn', f'turn {cur["turn"]} of {cur["userId"]} showed a list and ended without a pick or skip: {reason}', [m for m in [cur['turnMessageId']] + [r['messageId'] for r in cur['rolls']]])
        self.cur = None

    def add_effective(self, user, entry):
        self.effective[user].append(entry)

    def record_pick(self, message, user, name, tera, tier, kind, offered, message_ids, extra=None, turn=None):
        cur = turn or (self.cur if self.cur is not None and self.cur['userId'] == user else None)
        event = {
            'kind': kind,
            'number': None,
            'turn': cur['turn'] if cur else None,
            'round': None,
            'userId': user,
            'tier': tier,
            'pokemon': name,
            'teraType': tera,
            'offered': offered,
            'offeredAt': cur['rolls'][-1]['at'] if cur and cur['rolls'] else None,
            'pickedAt': self.stamp(message),
            'turnStartedAt': cur['turnAt'] if cur else None,
            'messageIds': message_ids,
        }
        if extra:
            event.update(extra)
        self.events.append(event)
        self.add_effective(user, {'name': name, 'teraType': tera, 'tier': tier, 'event': event, 'chain': []})
        if not (extra and extra.get('manual')):
            self.bot_state[user].append({'name': name, 'teraType': tera, 'tier': tier})
            self.picks_since_list[user].append({'name': name, 'teraType': tera, 'tier': tier})
        self.removed.pop(user, None)
        if cur is not None:
            cur['done'] = True
            cur['event'] = event
            self.turn_of_pick[id(event)] = cur
        return event

    def finalise_numbers(self):
        rounds = collections.Counter()
        number = 0
        for event in self.events:
            if event['kind'] in ('pick', 'auto'):
                number += 1
                rounds[event['userId']] += 1
                event['number'] = number
                event['round'] = rounds[event['userId']]
        self.picks_by_user = rounds

    def record_pass(self, message, user, skips_left):
        cur = self.cur if self.cur is not None and self.cur['userId'] == user else None
        self.passes_by_user[user] += 1
        expected = SKIPS_PER_COACH - self.passes_by_user[user]
        if skips_left != expected:
            self.skip_notes.append((user, skips_left, expected, message['id']))
        last = cur['rolls'][-1] if cur and cur['rolls'] else None
        event = {
            'kind': 'pass',
            'turn': cur['turn'] if cur else None,
            'userId': user,
            'tier': last['tier'] if last else None,
            'offered': last['offered'] if last else [],
            'offeredAt': last['at'] if last else None,
            'at': self.stamp(message),
            'turnStartedAt': cur['turnAt'] if cur else None,
            'skipsLeft': skips_left,
            'messageIds': ([cur['turnMessageId']] + [r['messageId'] for r in cur['rolls']] if cur else []) + [message['id']],
        }
        if last is None:
            self.gap('skip-without-list', f'{user} skipped with no list shown', [message['id']])
        self.events.append(event)
        if cur is not None:
            cur['done'] = True
            cur['event'] = event

    def manual_event(self, message, action, user, detail, **extra):
        event = {
            'kind': 'manual',
            'action': action,
            'userId': user,
            'detail': detail,
            'at': self.stamp(message),
            'messageIds': [message['id']],
        }
        event.update(extra)
        self.events.append(event)
        return event

    def find_entry(self, user, name):
        wanted = key(name)
        pool = self.effective[user]
        exact = [e for e in pool if key(e['name']) == wanted]
        if len(exact) == 1:
            return exact[0], False
        if len(exact) > 1:
            tera = split_tera(name)[1]
            narrowed = [e for e in exact if tera and (e['teraType'] or '').lower() == tera.lower()]
            return (narrowed[0] if narrowed else exact[0]), False
        names = {key(e['name']): e for e in pool}
        words = [key(w) for w in re.split(r'[\s-]+', name.strip()) if key(w)]
        if len(words) > 1:
            prefixed = [e for k, e in names.items() if k.startswith(words[0]) and k.endswith(words[-1])]
            if len(prefixed) == 1:
                return prefixed[0], True
        close = difflib.get_close_matches(wanted, list(names), n=1, cutoff=FUZZY_CUTOFF)
        if close:
            return names[close[0]], True
        return None, False

    def swap_effective(self, user, entry, name, tera, message, how):
        record = {
            'from': entry['name'],
            'fromTeraType': entry['teraType'],
            'to': name,
            'teraType': tera,
            'by': how,
            'at': self.stamp(message),
            'messageId': message['id'],
        }
        entry['chain'].append(record)
        entry['event'].setdefault('replacements', []).append(record)
        entry['name'] = name
        entry['teraType'] = tera
        return record

    def handle_reroll(self, message, user, source, line_name_from, name_to, tera, lines_text):
        entry, fuzzy = self.find_entry(user, line_name_from)
        if entry is None:
            self.gap('reroll-unresolved', f'{source}: "{line_name_from}" is not on the roster of {user}', [message['id']])
            self.manual_event(message, 'reroll-unresolved', user, lines_text, text=message['content'], authorId=message['author']['id'], replaced=line_name_from, replacement=name_to, teraType=tera)
            return
        record = self.swap_effective(user, entry, name_to, tera, message, 'message')
        if fuzzy:
            self.gap('reroll-fuzzy-name', f'"{line_name_from}" was read as {record["from"]} for {user}', [message['id']])
        self.manual_event(
            message, 'reroll', user, f'{record["from"]} replaced by {name_to}',
            replaced=record['from'], replacement=name_to, teraType=tera, tier=entry['tier'],
            text=message['content'], authorId=message['author']['id'], fuzzyName=fuzzy,
        )

    def reroll_lines(self, content):
        results = []
        for raw in content.splitlines():
            line = clean_markup(MENTION.sub('', raw))
            line = re.sub(r'^(Rerolled|REPLACEMENT ROLLS:)\s*', '', line, flags=re.I)
            line = ALSO.sub('', line)
            prose = REPLACE_WITH.match(line)
            if prose:
                line = prose.group(1) + ' -> ' + prose.group(2)
            prose = OVER.match(line)
            if prose:
                line = prose.group(2) + ' -> ' + prose.group(1)
            if not REROLL_LINE.match(line):
                continue
            parts = REROLL_SPLIT.split(line, maxsplit=1)
            left, left_tera = split_tera(parts[0])
            right = parts[1].strip()
            if len(left.split()) > MAX_NAME_WORDS or len(right.split()) > MAX_NAME_WORDS + 1:
                continue
            tera = None
            found = REROLL_TERA.match(right)
            if found and found.group(1):
                right = found.group(1).strip()
                tera = found.group(2).title()
            else:
                right, tera = split_tera(right)
            right = right.strip(' []()')
            if left and right:
                results.append((left, right, tera))
        return results

    def offered_holder(self, name):
        cur = self.cur
        if cur is None or cur['done']:
            return None
        for roll in cur['rolls']:
            if any(same_name(name, o['name']) for o in roll['offered']):
                return cur['userId']
        return None

    def offer_replace(self, message, user, left, right, tera):
        turn = self.last_turn.get(user)
        if turn is None:
            return False
        hits = [o['name'] for roll in turn['rolls'] for o in roll['offered'] if same_name(left, o['name'])]
        if not hits:
            return False
        event = turn.get('event')
        if event is not None and event['kind'] != 'pass' and any(key(event['pokemon']) == key(h) for h in hits):
            return False
        record = {
            'from': hits[-1],
            'to': right,
            'teraType': tera,
            'by': 'message',
            'at': self.stamp(message),
            'messageId': message['id'],
        }
        turn.setdefault('replacements', []).append(record)
        if event is not None:
            event['offeredReplacements'] = turn['replacements']
        self.manual_event(
            message, 'reroll-offer', user, f'{hits[-1]} in the list shown to the coach replaced by {right}',
            replaced=hits[-1], replacement=right, teraType=tera, text=message['content'], authorId=message['author']['id'],
            turnEnded=event is not None,
        )
        return True

    def human(self, message, following_ping):
        author = message['author']
        content = message['content']
        notes = annotations()
        if message['id'] in notes['manualMessages']:
            self.manual_event(message, 'message', None, notes['manualMessages'][message['id']], text=content, authorId=author['id'])
        rerolls = notes['curatedRerolls'].get(message['id']) or self.reroll_lines(content)
        if not rerolls:
            return
        pinged = mentions_in(content)
        owner = pinged[0] if pinged else following_ping
        list_owner = next((holder for holder in (self.offered_holder(left) for left, _, _ in rerolls) if holder), None)
        for left, right, tera in rerolls:
            user = owner
            source = 'ping in the message' if pinged else ('ping in the next message' if following_ping else 'roster match')
            if message['id'] in notes['curatedRerollOwners']:
                user, source = notes['curatedRerollOwners'][message['id']], 'curated'
            if user is None:
                user = self.offered_holder(left)
                source = 'list shown on the open turn'
            if user is None and list_owner is not None:
                # The message's other lines replace options in the open list, so this line does too:
                # the admin misnamed the option, and nobody's roster changes.
                self.gap('reroll-option-unknown', f'"{left} -> {right}" sits with replacements for the list shown to {list_owner}, which has no {left}', [message['id']])
                self.manual_event(message, 'reroll-unresolved', list_owner, content, text=content, authorId=author['id'], replaced=left, replacement=right, teraType=tera)
                continue
            if user is None:
                holders = [u for u in self.effective if self.find_entry(u, left)[0] is not None and not self.find_entry(u, left)[1]]
                if len(holders) == 1:
                    user = holders[0]
                else:
                    self.gap('reroll-owner-unknown', f'"{left} -> {right}" has no ping and {len(holders)} rosters hold {left}', [message['id']])
                    self.manual_event(message, 'reroll-unresolved', None, content, text=content, authorId=author['id'], replaced=left, replacement=right, teraType=tera)
                    continue
            if self.offer_replace(message, user, left, right, tera):
                continue
            self.handle_reroll(message, user, source, left, right, tera, content)


def first_embed_ids(message):
    if not message['embeds']:
        return []
    return mentions_in(message['embeds'][0].get('description') or '')


class RandomDraftBotDraft(Draft):
    TURN = re.compile(r"^<@(\d+)>, it's your turn to draft! Choose a tier to draft:\nYour available options: `([^`]*)`\n\n\*\*Your Current Draft:\*\*\n```(.*)```$", re.S)
    LIST = re.compile(r'^<@(\d+)>, heres a list of ([SABC]) Tier pokemons:\n```(.*)```$', re.S)
    CHOSEN = re.compile(r"^<@(\d+)>, you've chosen \*\*(.+?)\*\*! Your current draft:\n```(.*)```$", re.S)
    SKIP = re.compile(r"^<@(\d+)>, you've skipped your turn! Skips left: (\d+)$")
    DONE = re.compile(r"^<@(\d+)>, your turn has been skipped as you've completed your drafting process!$")
    ADD = re.compile(r"^Successfully added pokemon \*\*(.+?)\*\* to <@(\d+)>'s draft!!\n\nTheir current draft: ```(.*)```$", re.S)
    REMOVE = re.compile(r"^Successfully removeed pokemon \*\*(.+?)\*\* from <@(\d+)>'s draft!!\n\nTheir current draft: ```(.*)```$", re.S)
    FORCE_SKIP = re.compile(r"^Successfully skipped <@(\d+)>'s turn!!$")
    SET_TURN = re.compile(r'^Successfully changed the turn to \*\*(\d+)\*\*!$')
    INVALID = re.compile(r'^\*\*(.+?)\*\* is not a valid pokemon!!$')
    ALERT = re.compile(r'^\*\*\[ALERT\]\*\*\n>>> <@(\d+)>, has (\d+) hours left to vote!$')
    AUTO = re.compile(r"^\*\*AUTO-DRAFT\*\* - <@(\d+)>'s draft has been automatically chosen at random! The pokemon chosen is \*\*(.+?)\*\* `\(([SABC]) Tier\)`! Their current draft:\n```(.*)```$", re.S)
    START = 'Please list every user who will be participating in this draft'
    CONFIRM = 'Please confirm the following list of users:'
    FAILED = 'User did not confirm list of members! Drafting Failed.'
    ORDER = 'Here is the random drafting order:'
    RECOVERED = 'Successfully recovered the draft!'

    def bot_message(self, message):
        content = message['content']
        if content == self.START:
            self.bot_shapes['start prompt'] += 1
            self.pending_start = message
            return
        if content == self.CONFIRM:
            self.bot_shapes['confirm list'] += 1
            self.last_confirm = {'ids': first_embed_ids(message), 'messageId': message['id'], 'at': self.stamp(message)}
            return
        if content == self.FAILED:
            self.bot_shapes['start failed'] += 1
            self.attempts.append({
                'startedAt': self.stamp(self.pending_start) if self.pending_start else None,
                'result': 'failed',
                'listed': self.last_confirm['ids'] if self.last_confirm else [],
                'messageIds': [m for m in [self.pending_start['id'] if self.pending_start else None, self.last_confirm['messageId'] if self.last_confirm else None, message['id']] if m],
            })
            return
        if content == self.ORDER:
            self.bot_shapes['drafting order'] += 1
            self.participants = self.last_confirm['ids']
            self.order = first_embed_ids(message)
            self.started_at = self.stamp(self.pending_start)
            self.first_turn_at = self.stamp(message)
            self.attempts.append({
                'startedAt': self.started_at,
                'result': 'started',
                'listed': self.participants,
                'messageIds': [self.pending_start['id'], self.last_confirm['messageId'], message['id']],
            })
            return
        if content == self.RECOVERED:
            self.bot_shapes['recovered'] += 1
            if self.cur is not None:
                self.cur['explained'] = True
                self.cur['recovered'] = True
            self.manual_event(message, 'recover', None, 'the bot restored its saved draft state')
            return
        handlers = [
            (self.TURN, 'turn prompt', self.on_turn),
            (self.LIST, 'tier list', self.on_list),
            (self.CHOSEN, 'chosen', self.on_chosen),
            (self.SKIP, 'skip', self.on_skip),
            (self.DONE, 'turn skipped, draft complete', self.on_done),
            (self.ADD, 'admin add', self.on_add),
            (self.REMOVE, 'admin remove', self.on_remove),
            (self.FORCE_SKIP, 'admin skip turn', self.on_force_skip),
            (self.SET_TURN, 'admin set turn', self.on_set_turn),
            (self.INVALID, 'invalid pokemon', self.on_invalid),
            (self.ALERT, 'timer alert', self.on_alert),
            (self.AUTO, 'auto draft', self.on_auto),
        ]
        for pattern, label, handler in handlers:
            found = pattern.match(content)
            if found:
                self.bot_shapes[label] += 1
                handler(message, found)
                return
        self.bot_shapes['UNPARSED'] += 1
        self.unparsed.append(message['id'])

    def on_turn(self, message, found):
        user = found.group(1)
        roster = parse_roster(found.group(3))
        previous = self.cur
        reissued = previous is not None and not previous['done'] and previous.get('recovered') and previous['userId'] == user
        if reissued:
            self.cur = None
            turn = previous['turn']
        else:
            self.turn_number += 1
            turn = self.turn_number
        self.check_state(user, roster, message, 'turn prompt')
        self.open_turn(message, user, turn=turn, available=[o.strip() for o in found.group(2).split(',')])
        if reissued:
            self.cur['rolls'] = previous['rolls']
            self.cur['earlierTurnMessageId'] = previous['turnMessageId']

    def ensure_turn(self, message, user):
        if self.cur is None or self.cur['userId'] != user or self.cur['done']:
            self.gap('out-of-turn', f'{user} acted with no open turn of theirs', [message['id']])
            self.open_turn(message, user, turn=None, available=None)

    def on_list(self, message, found):
        user = found.group(1)
        self.ensure_turn(message, user)
        self.cur['rolls'].append({
            'tier': found.group(2),
            'offered': parse_options(found.group(3)),
            'at': self.stamp(message),
            'messageId': message['id'],
        })

    def pick_ids(self, user):
        cur = self.cur
        ids = []
        if cur.get('earlierTurnMessageId'):
            ids.append(cur['earlierTurnMessageId'])
        ids.append(cur['turnMessageId'])
        ids.extend(r['messageId'] for r in cur['rolls'])
        return ids

    def on_chosen(self, message, found):
        user = found.group(1)
        name, tera = split_tera(found.group(2))
        roster = parse_roster(found.group(3))
        self.ensure_turn(message, user)
        listed = [e for e in roster if key(e['name']) == key(name)]
        tier = listed[-1]['tier'] if listed else None
        if not listed:
            self.events.append({
                'kind': 'void',
                'turn': self.cur['turn'],
                'userId': user,
                'tier': None,
                'offered': [],
                'detail': f'the bot reported a pick of "{name}", which is not a pokemon and is not in its roster listing',
                'at': self.stamp(message),
                'messageIds': self.pick_ids(user) + [message['id']],
            })
            self.gap('void-pick', f'{user} "chose" {name}; the bot recorded no pokemon', [message['id']])
            self.cur['done'] = True
            self.check_state(user, roster, message, 'void chosen message')
            return
        rolls = self.cur['rolls']
        holding = [r for r in rolls if any(key(o['name']) == key(name) for o in r['offered'])]
        shown = holding[-1] if holding else (rolls[-1] if rolls else None)
        if shown is None:
            self.gap('pick-without-list', f'{user} chose {name} with no list shown', [message['id']])
        elif holding == [] :
            self.gap('pick-not-offered', f'{user} chose {name}, which is not in the list shown', [message['id']])
        if shown is not None and tier is not None and shown['tier'] != tier:
            self.gap('tier-mismatch', f'{name} was offered as {shown["tier"]} tier and listed as {tier} tier', [message['id']])
        extra = {}
        if len(rolls) > 1:
            extra['rolls'] = [{'tier': r['tier'], 'offered': r['offered'], 'at': r['at'], 'messageId': r['messageId']} for r in rolls]
        replacements = self.cur.get('replacements', [])
        if replacements:
            extra['offeredReplacements'] = replacements
        self.record_pick(
            message, user, name, tera, tier or (shown['tier'] if shown else None), 'pick',
            shown['offered'] if shown else [], self.pick_ids(user) + [message['id']], extra,
        )
        for record in replacements:
            if key(record['from']) == key(name):
                self.swap_effective(
                    user, self.effective[user][-1], record['to'], record['teraType'],
                    {'timestamp': record['at'], 'id': record['messageId']}, 'offer replacement',
                )
        self.check_state(user, roster, message, 'chosen message')

    def on_skip(self, message, found):
        user = found.group(1)
        self.ensure_turn(message, user)
        self.record_pass(message, user, int(found.group(2)))

    def on_done(self, message, found):
        user = found.group(1)
        self.turn_number += 1
        if self.ended_at is None or self.stamp(message) <= self.ended_at:
            self.completed_skips[user] += 1

    def current_for(self, message, user):
        return self.cur is not None and self.cur['userId'] == user and not self.cur['done']

    def new_entries(self, roster, user):
        before = collections.Counter(roster_signature(self.bot_state[user]))
        fresh = []
        for entry in roster:
            signature = (key(entry['name']), (entry['teraType'] or '').lower(), entry['tier'])
            if before[signature] > 0:
                before[signature] -= 1
            else:
                fresh.append(entry)
        return fresh

    def tera_hint(self, user, name):
        for event in reversed(self.events):
            if event.get('userId') == user and event['kind'] == 'manual' and event['action'] == 'reroll-offer' and key(event['replacement']) == key(name) and event['teraType']:
                return event['teraType'], event['messageIds'][0]
        return None, None

    def on_add(self, message, found):
        user = found.group(2)
        roster = parse_roster(found.group(3))
        fresh = self.new_entries(roster, user)
        wanted = [e for e in fresh if key(e['name']) == key(split_tera(found.group(1))[0])]
        entry = (wanted or fresh or [None])[0]
        if entry is None:
            self.gap('admin-add-unseen', f'admin add of {found.group(1)} for {user} is not in the bot list', [message['id']])
            return
        tera, hint_id = (entry['teraType'], None)
        if tera is None:
            tera, hint_id = self.tera_hint(user, entry['name'])
        pending = self.removed.get(user)
        self.bot_state[user].append(dict(entry))
        self.check_state(user, roster, message, 'admin add')
        if self.current_for(message, user):
            self.cur['explained'] = True
        if pending is not None and pending['tier'] == entry['tier']:
            self.removed.pop(user)
            target = pending['entry']
            target['event'].pop('removedBy', None)
            if tera is None and key(target['name']) == key(entry['name']):
                tera = target['teraType']
            if key(target['name']) == key(entry['name']):
                detail = f'{entry["name"]} put back on the roster by an admin command after its removal'
            else:
                self.swap_effective(user, target, entry['name'], tera, message, 'admin remove and add')
                detail = f'{entry["name"]} added by an admin command in place of the removed {pending["name"]}'
            self.effective[user].append(target)
            self.manual_event(message, 'add', user, detail, pokemon=entry['name'], teraType=tera, tier=entry['tier'], commandText=found.group(1), replacesPick=True)
            return
        present, fuzzy = self.find_entry(user, entry['name'])
        if present is not None and not fuzzy:
            self.manual_event(
                message, 'add', user, f'{entry["name"]} added by an admin command, already on the roster through a reroll message',
                pokemon=entry['name'], teraType=present['teraType'], tier=entry['tier'], commandText=found.group(1), mirrorsReroll=True,
            )
            return
        turn = self.last_turn.get(user)
        passed = turn is not None and turn.get('event') is not None and turn['event']['kind'] == 'pass'
        if turn is not None and turn.get('event') is not None and not passed:
            turn = None
        shown = None
        if turn is not None:
            holding = [r for r in turn['rolls'] if any(key(o['name']) == key(entry['name']) for o in r['offered'])]
            shown = holding[-1] if holding else None
        ids = []
        if turn is not None:
            ids = [turn['turnMessageId']] + [r['messageId'] for r in turn['rolls']]
        extra = {
            'manual': True,
            'detail': 'added to the roster by an admin command, not through the coach\'s own choice message',
            'commandText': found.group(1),
        }
        if hint_id:
            extra['teraTypeFrom'] = hint_id
        if shown is None:
            extra['offeredNote'] = 'the list this pick came from was not shown in the channel'
        if passed:
            extra['afterPass'] = turn['event']['messageIds'][-1]
        event = self.record_pick(
            message, user, entry['name'], tera, entry['tier'], 'pick',
            shown['offered'] if shown else [], ids + [message['id']], extra, turn=None if passed else turn,
        )
        if passed:
            event['turn'] = turn['turn']
            event['turnStartedAt'] = turn['turnAt']
            event['offeredAt'] = shown['at'] if shown else None

    def on_remove(self, message, found):
        user = found.group(2)
        roster = parse_roster(found.group(3))
        name, tera = split_tera(found.group(1))
        held = [e for e in self.bot_state[user] if key(e['name']) == key(name)]
        if tera:
            narrowed = [e for e in held if (e['teraType'] or '').lower() == tera.lower()]
            held = narrowed or held
        if not held:
            self.gap('admin-remove-unseen', f'admin removal of {found.group(1)} from {user} is not in the reconstructed roster', [message['id']])
            self.bot_state[user] = [dict(e) for e in roster]
            self.manual_event(message, 'remove', user, f'{found.group(1)} removed by an admin command, never confirmed to the coach by the bot', pokemon=name, commandText=found.group(1))
            return
        gone = held[0]
        self.bot_state[user].remove(gone)
        self.check_state(user, roster, message, 'admin remove')
        event = self.manual_event(
            message, 'remove', user, f'{gone["name"]} removed from the roster by an admin command',
            pokemon=gone['name'], teraType=gone['teraType'], tier=gone['tier'], commandText=found.group(1),
        )
        mirrored = next((
            e for e in self.effective[user]
            if e['chain'] and key(e['chain'][-1]['from']) == key(gone['name'])
            and 'mirroredBy' not in e['chain'][-1] and e['chain'][-1]['by'] in ('message', 'offer replacement')
        ), None)
        if mirrored is not None:
            mirrored['chain'][-1]['mirroredBy'] = message['id']
            event['detail'] += ' (mirrors a reroll message)'
            return
        entry, fuzzy = self.find_entry(user, gone['name'])
        if entry is None or fuzzy:
            event['detail'] += ' (already replaced through a reroll message)'
            return
        self.effective[user].remove(entry)
        origin = entry['event']
        if origin['kind'] == 'pick' and origin.get('manual') and not entry['chain']:
            origin.update({'kind': 'manual', 'action': 'add', 'detail': 'added by an admin command and removed again'})
            for field in ('number', 'round'):
                origin.pop(field, None)
            origin['revokedBy'] = message['id']
            origin['at'] = origin['pickedAt']
            turn = self.turn_of_pick.get(id(origin))
            if turn is not None:
                turn['done'] = False
                turn.pop('event', None)
            return
        origin['removedBy'] = message['id']
        self.removed[user] = {'entry': entry, 'tier': entry['tier'], 'name': entry['name']}

    def on_force_skip(self, message, found):
        user = found.group(1)
        if self.cur is not None:
            self.cur['explained'] = True
            if self.cur['userId'] == user:
                self.cur['done'] = True
        self.manual_event(message, 'skip-turn', user, 'an admin command ended the turn without using a skip')

    def on_set_turn(self, message, found):
        if self.cur is not None:
            self.cur['explained'] = True
        self.manual_event(message, 'set-turn', None, f'an admin command moved the bot to turn position {found.group(1)}', position=int(found.group(1)))

    def on_invalid(self, message, found):
        self.manual_event(message, 'invalid-pokemon', None, f'the bot rejected {found.group(1)} as not a valid pokemon', commandText=found.group(1))

    def on_alert(self, message, found):
        self.manual_event(message, 'timer-alert', found.group(1), f'{found.group(2)} hours left on the turn')

    def on_auto(self, message, found):
        user = found.group(1)
        name, tera = split_tera(found.group(2))
        roster = parse_roster(found.group(4))
        tier = found.group(3)
        had_turn = self.current_for(message, user)
        ids = self.pick_ids(user) + [message['id']] if had_turn else [message['id']]
        if not had_turn:
            self.gap('auto-without-turn', f'auto draft for {user} with no open turn', [message['id']])
        self.record_pick(message, user, name, tera, tier, 'auto', [], ids, {'detail': 'the bot drafted at random after the 24 hour timer ran out', 'at': self.stamp(message)})
        self.check_state(user, roster, message, 'auto draft')


class JalapinebotDraft(Draft):
    INIT = re.compile(r'^Draft initialized!')
    ORDER = re.compile(r'^\*\*Draft Order:\*\*\n')
    TURN = re.compile(
        r'^\*\*Turn (\d+)\*\*\n \*\*(\d+)\*\* \| <@(\d+)>, It\'s your turn! Choose a tier to roll\n'
        r'```Remaining Picks:\nS Tier \| (\d+)\nA Tier \| (\d+)\nB Tier \| (\d+)\nC Tier \| (\d+)\nSkips  \| (\d+)```\n'
        r'```Current Draft:\n(.*)```$', re.S)
    ROLLS = re.compile(r'^<@(\d+)>, Here are your rolls\.\nPick carefully! All drafts are final\n```(.*)```$', re.S)
    SELECT = re.compile(r'^<@(\d+)>, You have selected \*\*(.+?)\*\*$')
    SKIP = re.compile(r'^<@(\d+)>, You have skipped your turn\. Skips remaining: \*\*(\d+)\*\*$')
    DONE = re.compile(r'^\*\*Turn (\d+)\*\* \| \*\*(.+?)\*\* has completed their draft\. Skipping their turn$')
    END = re.compile(r"^<@&\d+> \*\*Everyone's draft has been completed\*\*$")

    def __init__(self, season, messages, people):
        super().__init__(season, messages, people)
        self.remaining_notes = []
        self.positions = {}
        self.draft_completed_at = None

    def bot_message(self, message):
        content = message['content']
        handlers = [
            (self.INIT, 'draft initialized', self.on_init),
            (self.ORDER, 'draft order', self.on_order),
            (self.TURN, 'turn prompt', self.on_turn),
            (self.ROLLS, 'rolls', self.on_rolls),
            (self.SELECT, 'selected', self.on_select),
            (self.SKIP, 'skip', self.on_skip),
            (self.DONE, 'turn skipped, draft complete', self.on_done),
            (self.END, 'draft completed', self.on_end),
        ]
        for pattern, label, handler in handlers:
            found = pattern.match(content)
            if found:
                self.bot_shapes[label] += 1
                handler(message, found)
                return
        self.bot_shapes['UNPARSED'] += 1
        self.unparsed.append(message['id'])

    def on_init(self, message, found):
        self.started_at = self.stamp(message)
        self.pending_start = message

    def on_order(self, message, found):
        self.order = mentions_in(message['content'])
        self.participants = list(self.order)
        self.first_turn_at = self.stamp(message)
        for position, user in enumerate(self.order, start=1):
            self.positions[position] = user
        self.attempts.append({
            'startedAt': self.started_at,
            'result': 'started',
            'listed': self.participants,
            'messageIds': [self.pending_start['id'], message['id']],
        })

    def on_turn(self, message, found):
        number, position, user = int(found.group(1)), int(found.group(2)), found.group(3)
        remaining = {'S': int(found.group(4)), 'A': int(found.group(5)), 'B': int(found.group(6)), 'C': int(found.group(7))}
        skips = int(found.group(8))
        roster = parse_roster(found.group(9))
        self.turn_number = number
        if self.positions.get(position) != user:
            self.gap('position-mismatch', f'turn {number} names position {position} for {user}, the order lists {self.positions.get(position)}', [message['id']])
        self.check_state(user, roster, message, 'turn prompt')
        held = collections.Counter(e['tier'] for e in roster)
        for tier, count in remaining.items():
            if count != TIER_SLOTS[tier] - held[tier]:
                self.remaining_notes.append((user, tier, count, TIER_SLOTS[tier] - held[tier], message['id']))
        if skips != SKIPS_PER_COACH - self.passes_by_user[user]:
            self.skip_notes.append((user, skips, SKIPS_PER_COACH - self.passes_by_user[user], message['id']))
        self.open_turn(message, user, turn=number, position=position, remaining=remaining, skips=skips)

    def ensure_turn(self, message, user):
        if self.cur is None or self.cur['userId'] != user or self.cur['done']:
            self.gap('out-of-turn', f'{user} acted with no open turn of theirs', [message['id']])
            self.open_turn(message, user, turn=None, position=None)

    def on_rolls(self, message, found):
        user = found.group(1)
        self.ensure_turn(message, user)
        offered = parse_options(found.group(2))
        tier = TIER_OPTION_COUNTS.get(len(offered))
        if tier is None:
            self.gap('unknown-tier', f'{len(offered)} options shown to {user}', [message['id']])
        self.cur['rolls'].append({'tier': tier, 'offered': offered, 'at': self.stamp(message), 'messageId': message['id']})

    def roll_ids(self):
        return [self.cur['turnMessageId']] + [r['messageId'] for r in self.cur['rolls']]

    def on_select(self, message, found):
        user = found.group(1)
        name, tera = split_tera(found.group(2))
        self.ensure_turn(message, user)
        rolls = self.cur['rolls']
        holding = [r for r in rolls if any(key(o['name']) == key(name) for o in r['offered'])]
        shown = holding[-1] if holding else (rolls[-1] if rolls else None)
        if shown is None or not holding:
            self.gap('pick-not-offered', f'{user} selected {name}, which is not in the rolls shown', [message['id']])
        if shown is not None and tera is None and any(o['teraType'] for o in shown['offered']):
            self.gap('tera-missing', f'{name} was selected without its Tera type', [message['id']])
        extra = {}
        if len(rolls) > 1:
            extra['rolls'] = [{'tier': r['tier'], 'offered': r['offered'], 'at': r['at'], 'messageId': r['messageId']} for r in rolls]
        self.record_pick(
            message, user, name, tera, shown['tier'] if shown else None, 'pick',
            shown['offered'] if shown else [], self.roll_ids() + [message['id']], extra,
        )

    def on_skip(self, message, found):
        user = found.group(1)
        self.ensure_turn(message, user)
        self.record_pass(message, user, int(found.group(2)))

    def on_done(self, message, found):
        self.turn_number = int(found.group(1))
        user = self.username_ids.get(found.group(2).lower())
        self.completed_skips[user or found.group(2)] += 1

    def on_end(self, message, found):
        self.draft_completed_at = self.stamp(message)


RandomDraftBotDraft.PICK_PATTERNS = (RandomDraftBotDraft.CHOSEN, RandomDraftBotDraft.AUTO)
JalapinebotDraft.PICK_PATTERNS = (JalapinebotDraft.SELECT,)
DRAFT_CLASSES = {RDB: RandomDraftBotDraft, JALAPINEBOT: JalapinebotDraft}
DRAFT_END_COMMANDS = ('/draftend', '\\/draftend')


def parse_time(text):
    return datetime.datetime.fromisoformat(text)


def build_people(messages, members):
    people = {}
    for member in members:
        user = member['user']
        people[user['id']] = {
            'username': user['username'],
            'globalName': user.get('global_name'),
            'nick': member.get('nick'),
            'member': True,
        }
    for message in messages:
        seen = [message['author']] + message.get('mentions', [])
        for user in seen:
            if user['id'] not in people:
                people[user['id']] = {
                    'username': user['username'],
                    'globalName': user.get('global_name'),
                    'nick': None,
                    'member': False,
                }
    return people


def following_ping(messages, index):
    message = messages[index]
    for later in messages[index + 1:index + 4]:
        if later['author']['id'] != message['author']['id']:
            continue
        gap = (parse_time(later['timestamp']) - parse_time(message['timestamp'])).total_seconds()
        if PING_ONLY.match(later['content']) and gap <= PING_FOLLOW_SECONDS:
            return mentions_in(later['content'])[0]
    return None


def preceding_ping(messages, index):
    message = messages[index]
    for earlier in reversed(messages[max(0, index - 3):index]):
        if earlier['author']['id'] != message['author']['id']:
            continue
        gap = (parse_time(message['timestamp']) - parse_time(earlier['timestamp'])).total_seconds()
        pinged = mentions_in(earlier['content'])
        if pinged and gap <= PING_FOLLOW_SECONDS:
            return pinged[0]
    return None


def after_entry(message, in_events):
    return {
        'at': message['timestamp'],
        'authorId': message['author']['id'],
        'author': message['author']['username'],
        'text': message['content'],
        'messageId': message['id'],
        'inEvents': in_events,
    }


def run_season(season, all_messages, people):
    messages = season_messages(all_messages, season)
    draft = DRAFT_CLASSES[season['bot']](season, messages, people)
    for username, info in people.items():
        for name in (info['username'], info['globalName'], info['nick']):
            if name:
                draft.username_ids.setdefault(name.lower(), username)
    picks = [
        m for m in messages
        if m['author'].get('bot') and any(p.match(m['content']) for p in draft.PICK_PATTERNS)
    ]
    draft.ended_at = picks[-1]['timestamp']
    draft.closed_at = draft.ended_at
    for message in messages:
        if not message['author'].get('bot') and message['content'].strip() in DRAFT_END_COMMANDS:
            draft.closed_at = max(draft.closed_at, message['timestamp'])
    for index, message in enumerate(messages):
        if message['author'].get('bot'):
            if message['author']['username'] == season['bot']:
                draft.bot_message(message)
            continue
        stamp = message['timestamp']
        started = draft.started_at is not None and stamp >= draft.started_at
        if started and stamp <= draft.closed_at:
            before = len(draft.events)
            draft.human(message, following_ping(messages, index) or preceding_ping(messages, index))
            if stamp > draft.ended_at and message['content'].strip():
                draft.after.append(after_entry(message, len(draft.events) > before))
        elif stamp > draft.closed_at and message['content'].strip():
            draft.after.append(after_entry(message, False))
    draft.close_turn(messages[-1], 'the log ends')
    draft.finalise_numbers()
    return draft


def final_rosters(draft):
    rosters = {}
    for user in draft.participants:
        entries = []
        for entry in draft.effective[user]:
            event = entry['event']
            entries.append({
                'pokemon': entry['name'],
                'tier': entry['tier'],
                'teraType': entry['teraType'],
                'pickNumber': event.get('number'),
                'origin': event['kind'] if event['kind'] != 'manual' else 'admin-' + event['action'],
                'replacements': entry['chain'],
            })
        rosters[user] = entries
    return rosters


def write_draft(draft, rosters):
    document = {
        'slug': draft.season['slug'],
        'bot': draft.season['bot'],
        'startedAt': draft.started_at,
        'endedAt': draft.ended_at,
        'participants': draft.participants,
        'order': draft.order,
        'events': draft.events,
        'after': draft.after,
        'gaps': draft.gaps,
        'firstTurnAt': draft.first_turn_at,
        'closedAt': draft.closed_at,
        'slotRules': TIER_SLOTS,
        'skipsPerCoach': SKIPS_PER_COACH,
        'startAttempts': draft.attempts,
        'rosters': rosters,
        'completedTurnsSkipped': dict(draft.completed_skips),
        'picksByUser': dict(draft.picks_by_user),
        'passesByUser': dict(draft.passes_by_user),
        'botShapes': dict(draft.bot_shapes),
        'unparsedMessageIds': draft.unparsed,
        'postDraftChanges': annotations()['postDraftChanges'].get(draft.season['slug'], []),
        'people': {u: draft.people[u]
                   for u in sorted(set(draft.participants) | {e['userId'] for e in draft.events if e.get('userId')})},
    }
    target = os.path.join(paths.discord_dir(), 'draft-' + draft.season['slug'] + '.json')
    with open(target, 'w', encoding='utf-8') as handle:
        json.dump(document, handle, ensure_ascii=False, indent=2)
        handle.write('\n')
    return target


def label(draft, user):
    info = draft.people.get(user)
    return f'{info["username"]} ({user})' if info else str(user)


def signature_diff(left, right):
    a, b = collections.Counter(roster_signature(left)), collections.Counter(roster_signature(right))
    return list((a - b).elements()), list((b - a).elements())


def snake_deviations(draft):
    snake = []
    for index in range(SNAKE_PASSES):
        snake.extend(draft.order if index % 2 == 0 else draft.order[::-1])
    filled = collections.Counter()
    position = 0
    deviations = []
    turns = 0
    for event in draft.events:
        if event['kind'] not in ('pick', 'pass', 'auto'):
            continue
        counts = event['kind'] != 'pass' and not event.get('removedBy')
        if event.get('turn') is None or event.get('afterPass'):
            if counts:
                filled[event['userId']] += 1
            continue
        turns += 1
        while filled[snake[position]] >= TOTAL_SLOTS and position < len(snake) - 1:
            position += 1
        if snake[position] != event['userId']:
            deviations.append((event['turn'], snake[position], event['userId']))
            while snake[position] != event['userId']:
                position += 1
        position += 1
        if counts:
            filled[event['userId']] += 1
    return turns, deviations


def verify(draft, rosters):
    problems = 0
    print(f'== {draft.season["slug"]} ({draft.season["bot"]}) ==')
    print(f'started {draft.started_at}, first turn {draft.first_turn_at}, last pick {draft.ended_at}, closed {draft.closed_at}')
    print(f'participants {len(draft.participants)}, order {len(draft.order)}, start attempts {[a["result"] for a in draft.attempts]}')
    kinds = collections.Counter(e['kind'] for e in draft.events)
    print('events', dict(kinds), 'manual actions', dict(collections.Counter(e['action'] for e in draft.events if e['kind'] == 'manual')))
    print('bot shapes', dict(draft.bot_shapes))
    if draft.unparsed:
        problems += len(draft.unparsed)
        print('UNPARSED', draft.unparsed)
    print('state checks', draft.state_checks, 'mismatches', len(draft.state_mismatches))
    print('gaps by kind', dict(collections.Counter(g['kind'] for g in draft.gaps)))
    wanted = collections.Counter(TIER_SLOTS)
    for user in draft.participants:
        entries = rosters[user]
        tiers = collections.Counter(e['tier'] for e in entries)
        ok = tiers == collections.Counter(TIER_SLOTS) and all(tiers[t] == TIER_SLOTS[t] for t in TIER_SLOTS)
        tera_missing = [e['pokemon'] for e in entries if e['tier'] == 'C' and not e['teraType']]
        c_total = sum(1 for e in entries if e['tier'] == 'C')
        bot_extra, mine_extra = signature_diff(draft.bot_last_list.get(user, []) + draft.picks_since_list[user], [{'name': e['name'], 'teraType': e['teraType'], 'tier': e['tier']} for e in draft.effective[user]])
        print(f'{label(draft, user)}: roster {"ok" if ok else "BAD " + str(dict(tiers))}, picks {draft.picks_by_user[user]}, passes {draft.passes_by_user[user]}, '
              f'C tera {c_total - len(tera_missing)}/{c_total}, completed-turn skips {draft.completed_skips[user]}, '
              f'bot list vs roster: {"same" if not bot_extra and not mine_extra else "bot-only " + str(bot_extra) + " roster-only " + str(mine_extra)}')
        problems += 0 if ok else 1
        if tera_missing:
            print('   C without Tera:', tera_missing)
    seen = collections.defaultdict(list)
    for user in draft.participants:
        for entry in rosters[user]:
            seen[key(entry['pokemon'])].append(user)
    duplicates = {k: v for k, v in seen.items() if len(v) > 1}
    print('pokemon on more than one roster:', duplicates or 'none')
    problems += len(duplicates)
    turns, deviations = snake_deviations(draft)
    print(f'snake order: {turns} turns checked, {len(deviations)} deviations {[(t, label(draft, a), label(draft, b)) for t, a, b in deviations]}')
    print('skip counters: every skip message matched five minus skips used' if not draft.skip_notes else 'skip counters disagree:')
    if draft.skip_notes:
        print('skip counter disagreements', [(label(draft, u), got, exp) for u, got, exp, _ in draft.skip_notes])
    if hasattr(draft, 'remaining_notes'):
        print('remaining-picks counters agree with the rosters' if not draft.remaining_notes else f'remaining-picks disagreements {draft.remaining_notes}')
    return problems


def main():
    sys.stdout.reconfigure(encoding='utf-8')
    messages, members = load_raw()
    people = build_people(messages, members)
    total = 0
    for season in draft_seasons():
        draft = run_season(season, messages, people)
        rosters = final_rosters(draft)
        print('wrote', write_draft(draft, rosters))
        total += verify(draft, rosters)
    print('problems', total)


if __name__ == '__main__':
    main()
