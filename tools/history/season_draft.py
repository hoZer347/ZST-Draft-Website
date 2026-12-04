"""The draft as the site stores it, rebuilt from the Discord draft bot's log."""
import collections

import species
from season_sources import stamp, when

PICK_KINDS = ('pick', 'auto')
AUTO_KIND = 'auto'
PASS_KIND = 'pass'
MANUAL_KIND = 'manual'
REROLL_OFFER = 'reroll-offer'
SECTION = 'Draft'
CHANNEL = 'drafting'


def snake(order, rounds):
    slots = []
    for index in range(rounds):
        slots.extend(order if index % 2 == 0 else reversed(order))
    return slots


def link(season, event):
    """The Discord message an event came from, for the gap report."""
    ids = event.get('messageIds') or []
    return season.message_url(CHANNEL, ids[-1]) if ids else None


def offers(season, events):
    """{event position: options shown}, with every hand-rolled replacement put into the list it was made in.

    The bot sometimes listed a mon that was already drafted; an admin then posted a replacement
    option by hand. The bot never learned of these, so its lists still hold the dead option."""
    shown = {index: [dict(option) for option in event.get('offered') or []]
             for index, event in enumerate(events) if event['kind'] in PICK_KINDS + (PASS_KIND,)}
    replacements = [event for event in events
                    if event['kind'] == MANUAL_KIND and event.get('action') == REROLL_OFFER]
    for replacement in sorted(replacements, key=lambda event: when(event['at'])):
        dead = species.to_id(replacement['replaced'])
        open_lists = [index for index, options in shown.items()
                      if events[index]['userId'] == replacement['userId']
                      and events[index].get('offeredAt')
                      and when(events[index]['offeredAt']) <= when(replacement['at'])
                      and any(species.to_id(option['name']) == dead for option in options)]
        if not open_lists:
            season.gaps.add(SECTION, f'A hand-rolled option ({replacement["replacement"]} over '
                                     f'{replacement["replaced"]}) matches no list the bot showed; left out.',
                            link(season, replacement))
            continue
        latest = max(open_lists, key=lambda index: when(events[index]['offeredAt']))
        shown[latest] = [{'name': replacement['replacement'], 'teraType': replacement.get('teraType')}
                         if species.to_id(option['name']) == dead else option
                         for option in shown[latest]]
    return shown


def passed(season, options, taken, event):
    """The options shown and not taken, under their pool names."""
    names = []
    for option in options:
        name = season.resolve(option['name'])
        if name is None:
            season.gaps.add(SECTION, f'Option "{option["name"]}" is not in the season\'s pool; left out of the '
                                     f'rejected options.', link(season, event))
        elif name not in taken:
            names.append({'name': name, 'teraType': option.get('teraType') if season.tera_allowed(name) else None})
    return names


def tier_rules(log):
    """Each tier's roster slots, and how many options the bot showed for it (the count it showed most often)."""
    sizes = {tier: collections.Counter() for tier in log['slotRules']}
    for event in log['events']:
        if event['kind'] in PICK_KINDS + (PASS_KIND,) and event.get('tier') in sizes and event.get('offered'):
            sizes[event['tier']][len(event['offered'])] += 1
    return [{'tier': tier, 'slotsPerTeam': slots, 'optionsOffered': sizes[tier].most_common(1)[0][0]}
            for tier, slots in log['slotRules'].items()]


def build(season):
    log = season.draft
    events = log['events']
    shown = offers(season, events)
    order = [season.team_of[user] for user in log['order']]
    slots = snake(order, sum(log['slotRules'].values()) + log['skipsPerCoach'])

    by_number = {event['number']: (index, event) for index, event in enumerate(events) if event['kind'] in PICK_KINDS}
    final = sorted(((entry['pickNumber'], user, entry) for user, roster in log['rosters'].items() for entry in roster),
                   key=lambda item: item[0])
    kept = {number for number, _, _ in final}
    for number, (_, event) in sorted(by_number.items()):
        if number not in kept:
            season.gaps.add(SECTION, f'The bot\'s pick {number} ({event["pokemon"]}, '
                                     f'{season.username(event["userId"])}) was removed by an admin and is not a pick.',
                            link(season, event))

    picks = []
    picked_at = []
    for number, (bot_number, user, entry) in enumerate(final, start=1):
        index, event = by_number[bot_number]
        if event['userId'] != user:
            raise ValueError(f'pick {bot_number} belongs to {event["userId"]} in the log but sits on {user}\'s roster')
        mon = season.resolve(entry['pokemon'])
        if mon is None:
            raise ValueError(f'drafted mon "{entry["pokemon"]}" is not in the {season.slug} pool')
        first_choice = season.resolve(event['pokemon'])
        if first_choice != mon:
            how = entry['replacements'][-1]['by'] if entry['replacements'] else 'unknown'
            season.gaps.add(SECTION, f'Pick {number} (pick {bot_number} in the bot\'s count): the bot recorded '
                                     f'{event["pokemon"]}, the roster holds {entry["pokemon"]} ({how}); '
                                     f'{entry["pokemon"]} is imported.', link(season, event))
        tera = entry['teraType']
        if tera and not season.tera_allowed(mon):
            season.gaps.add(SECTION, f'Pick {number}: the bot gave {mon} the Tera type {tera}; megas and Shedinja '
                                     f'cannot Terastallise (the sheet lists none), so none is imported.',
                            link(season, event))
            tera = None
        picked_at.append(when(event['pickedAt']))
        picks.append({
            'number': number, 'team': season.team_of[user], 'pokemon': mon, 'tier': entry['tier'],
            'teraType': tera, 'madeAt': stamp(event['pickedAt']), 'auto': event['kind'] == AUTO_KIND,
            'passed': passed(season, shown[index], {mon, first_choice}, event),
            'botNumber': bot_number, 'coachId': season.people[user]['discordId'],
        })

    skips = []
    used = {}
    for index, event in enumerate(events):
        if event['kind'] != PASS_KIND:
            continue
        team = season.team_of[event['userId']]
        used[team] = used.get(team, 0) + 1
        skips.append({
            'team': team,
            'afterPick': sum(1 for moment in picked_at if moment <= when(event['at'])),
            'madeAt': stamp(event['at']), 'auto': False,
            'passed': passed(season, shown[index], set(), event),
            'coachId': season.people[event['userId']]['discordId'],
        })
    remaining = {team: log['skipsPerCoach'] - used.get(team, 0) for team in order}
    return {'slots': slots, 'picks': picks, 'skips': skips, 'skipsRemaining': remaining,
            'startedAt': stamp(log['startedAt']), 'tierRules': tier_rules(log)}
