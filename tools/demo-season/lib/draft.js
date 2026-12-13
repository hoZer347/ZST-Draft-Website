'use strict';

// Draft driver: creates the coaches, starts the draft and plays every bot turn through
// DraftDecide.exe, the way DraftBot's League/Bots.js does, but for the site's parallel slots.
// Each bot waits until its turn started plus a random delay; it never acts for the user.

const { botAccounts, trainerOfCoach, userAccount } = require('./coaches');

const TIER_NAMES = ['S', 'A', 'B', 'C'];
const NO_ENTRY = -1;
const STATE_NOT_STARTED = 'NotStarted';
const STATE_RUNNING = 'Running';
const STATE_COMPLETE = 'Complete';
const MS_PER_SECOND = 1000;
const MAX_TURN_FAILURES = 6;
const FAILURE_BACKOFF_MS = 2000;
const LEFT_OUT_TIER = 'Untiered';

// Pure helpers

function pickDelaySeconds(random, minSeconds, maxSeconds) {
  return minSeconds + random() * (maxSeconds - minSeconds);
}

function turnStartMs(slot, timerSeconds, nowMs) {
  return nowMs - (timerSeconds - slot.secondsRemaining) * MS_PER_SECOND;
}

function botSlots(draft, botTeamIds) {
  return (draft.onClock ?? []).filter((slot) => slot.secondsRemaining != null && botTeamIds.has(slot.teamId));
}

// Which bot turns are due now, and how long until the next one is. `delays` remembers the random
// delay of each position so it stays the same across polls.
function planTurns({ draft, botTeamIds, nowMs, delays, random, minSeconds, maxSeconds }) {
  const due = [];
  let waitMs = null;
  for (const slot of botSlots(draft, botTeamIds)) {
    if (!delays.has(slot.position)) delays.set(slot.position, pickDelaySeconds(random, minSeconds, maxSeconds));
    const actAt = turnStartMs(slot, draft.pickTimerSeconds, nowMs) + delays.get(slot.position) * MS_PER_SECOND;
    if (actAt <= nowMs) due.push(slot);
    else waitMs = waitMs === null ? actAt - nowMs : Math.min(waitMs, actAt - nowMs);
  }
  return { due, waitMs };
}

function coachMap(draft) {
  const map = new Map();
  for (const team of draft.order) if (!map.has(team)) map.set(team, map.size);
  for (const team of draft.teams) if (!map.has(team.id)) map.set(team.id, map.size);
  return map;
}

function isMega(mon) {
  return /^m-/i.test(mon.name) || /-mega/i.test(mon.sprite ?? '');
}

function drafterOrder(sitePool, league, species, speciesIndex) {
  const byId = new Map();
  for (const mon of sitePool) {
    const id = species[speciesIndex(mon, species)].Id;
    if (byId.has(id)) throw new Error(`${mon.name} repeats ${id} in the site pool`);
    byId.set(id, mon);
  }
  const order = new Array(league.Entries.length);
  let found = 0;
  league.Entries.forEach((entry, index) => {
    if (entry.Tier < 0) return;
    const mon = byId.get(entry.Id);
    if (mon === undefined) throw new Error(`the site pool does not match what Drafter built: ${entry.Id} is not on the site`);
    order[index] = mon;
    found++;
  });
  if (found !== sitePool.length) {
    throw new Error(`the site pool does not match what Drafter built: the site has ${sitePool.length} mons, Drafter took ${found}`);
  }
  return order;
}

function buildPoolIndex(order, species, speciesIndex) {
  const bySpecies = new Map();
  order.forEach((mon, entry) => bySpecies.set(speciesIndex(mon, species), entry));
  return { species, bySpecies, size: order.length, speciesIndex };
}

function entryOf(index, mon) {
  const found = index.bySpecies.get(index.speciesIndex({ name: mon.name, sprite: mon.sprite, dex: mon.dexNumber }, index.species));
  if (found === undefined) throw new Error(`${mon.name} is not in the Drafter pool`);
  return found;
}

// DraftDecide's view of the draft at a bot's slot. Turn is the slot's position in the snake: with
// two slots running at once the picks do not come in position order, so it is not derived from them.
function buildState(draft, slot, coachOf, index) {
  const coaches = coachOf.size;
  const roster = Array.from({ length: coaches }, () => []);
  const tierFilled = Array.from({ length: coaches }, () => new Array(TIER_NAMES.length).fill(0));
  const owner = new Array(index.size).fill(NO_ENTRY);
  const hasMega = new Array(coaches).fill(false);
  for (const pick of draft.picks) {
    if (pick.wasReroll || pick.replaced) continue;
    const coach = coachOf.get(pick.teamId);
    const entry = entryOf(index, pick);
    roster[coach].push(entry);
    tierFilled[coach][TIER_NAMES.indexOf(pick.slot ?? pick.tier)]++;
    owner[entry] = coach;
    if (isMega(pick)) hasMega[coach] = true;
  }
  const skipsLeft = new Array(coaches).fill(0);
  for (const team of draft.teams) skipsLeft[coachOf.get(team.id)] = team.skipsRemaining;
  return {
    Coaches: coaches,
    Turn: slot.position,
    TurnCount: draft.order.length,
    OnClock: coachOf.get(slot.teamId),
    Order: draft.order.map((team) => coachOf.get(team)),
    Roster: roster,
    TierFilled: tierFilled,
    Owner: owner,
    HasMega: hasMega,
    SkipsLeft: skipsLeft,
  };
}

// Pool entries the nets cannot field, left out of the pool the way DraftBot's own league pool leaves
// them out: a species with no Dex row, or one outside the compiled draft universe.
function unplayableEntries(entries, universe, species, speciesIndex) {
  return entries.filter((entry) => {
    if (!TIER_NAMES.includes(entry.tier)) return false;
    try {
      return !universe.has(species[speciesIndex(entry, species)].Id);
    } catch {
      return true;
    }
  });
}

function tierOrder(chosen, legal) {
  return [chosen, ...legal.map((open, tier) => (open ? tier : NO_ENTRY)).filter((tier) => tier >= 0 && tier !== chosen)];
}

// Driver

function createDraftDriver({
  api,
  config,
  user,
  manifest,
  session,
  speciesIndex,
  species,
  universe,
  sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
  random = Math.random,
  now = Date.now,
  log = () => {},
}) {
  const admin = userAccount(user);
  const bots = botAccounts(manifest, config.CoachCount);
  const accountOfCoach = new Map([[admin.id, admin], ...bots.map((bot) => [bot.id, bot])]);
  const delays = new Map();
  const failures = new Map();
  let stopped = false;
  let draftId = 0;
  let index = null;

  async function ask(message) {
    const reply = await session.Request(message);
    if (reply.type === 'error') throw new Error(`DraftDecide: ${reply.message}`);
    return reply;
  }

  async function leaveOutUnplayable() {
    const entries = await api.call(admin, 'GET', '/api/admin/pokedex');
    const unplayable = unplayableEntries(entries, universe, species, speciesIndex);
    const held = unplayable.filter((entry) => entry.drafted);
    if (held.length > 0) throw new Error(`already drafted but the nets cannot field them: ${held.map((entry) => entry.name).join(', ')}`);
    for (const entry of unplayable) {
      await api.call(admin, 'PUT', `/api/admin/pokedex/${entry.id}`, { tier: LEFT_OUT_TIER });
    }
    if (unplayable.length > 0) log(`left out ${unplayable.length} pool mons the nets cannot field: ${unplayable.map((entry) => entry.name).join(', ')}`);
  }

  async function setup() {
    await api.mint(admin);
    const drafts = await api.call(admin, 'GET', '/api/drafts');
    if (drafts.length === 0) throw new Error('the league has no draft');
    draftId = Math.max(...drafts.map((draft) => draft.id));
    const draft = await api.call(admin, 'GET', `/api/drafts/${draftId}`);
    if (draft.state === STATE_NOT_STARTED) {
      await api.call(admin, 'POST', `/api/admin/drafts/${draftId}/sync-pokedex`);
      await leaveOutUnplayable();
      for (const account of [admin, ...bots]) {
        await api.mint(account);
        await api.call(admin, 'POST', `/api/admin/drafts/${draftId}/participants/${encodeURIComponent(account.id)}`);
      }
      await api.call(admin, 'POST', `/api/admin/drafts/${draftId}/start`, {
        weeks: config.Weeks,
        pickTimerSeconds: config.PickTimerSeconds,
      });
      log(`draft ${draftId} started with ${bots.length} bots and ${user.Name}`);
    } else {
      const known = draft.teams.every((team) => accountOfCoach.has(team.coachId));
      if (!known) throw new Error(`draft ${draftId} has coaches this demo did not create, start from an empty database`);
      for (const bot of bots) await api.mint(bot);
      await leaveOutUnplayable();
      log(`draft ${draftId} is ${draft.state}, resuming`);
    }
    return { draftId, leagueId: draft.leagueId };
  }

  async function loadIndex() {
    const sitePool = await api.call(admin, 'GET', '/api/pool');
    const pool = sitePool.map((mon) => ({
      Id: species[speciesIndex(mon, species)].Id,
      Tier: TIER_NAMES.indexOf(mon.tier),
    }));
    const league = await ask({ Op: 'League', Pool: pool });
    index = buildPoolIndex(drafterOrder(sitePool, league, species, speciesIndex), species, speciesIndex);
  }

  async function openTier(draft, slot, state, coach, net, account) {
    const chosen = (await ask({ Op: 'Tier', State: state, Coach: coach, Net: net })).Tier;
    const legal = (await ask({ Op: 'Legal', State: state, Coach: coach, Net: net })).Tiers;
    const problems = [];
    for (const tier of tierOrder(chosen, legal)) {
      try {
        await api.call(account, 'POST', `/api/drafts/${draftId}/offer`, { teamId: slot.teamId, tier });
        return;
      } catch (error) {
        problems.push(error.message);
      }
    }
    throw new Error(`no tier could be opened: ${problems.join('; ')}`);
  }

  async function takeTurn(draft, slot) {
    const coachOf = coachMap(draft);
    const team = draft.teams.find((row) => row.id === slot.teamId);
    const account = accountOfCoach.get(team.coachId);
    const net = trainerOfCoach(team.coachId);
    const coach = coachOf.get(slot.teamId);
    const state = buildState(draft, slot, coachOf, index);
    let current = slot;
    if (slot.offered.length === 0) {
      await openTier(draft, slot, state, coach, net, account);
      const fresh = await api.call(admin, 'GET', `/api/drafts/${draftId}`);
      current = fresh.onClock.find((row) => row.position === slot.position);
      if (current === undefined || current.offered.length === 0) throw new Error('the opened tier showed no options');
    }
    const options = current.offered.map((mon) => entryOf(index, mon));
    const choice = (await ask({ Op: 'Pick', State: state, Coach: coach, Net: net, Options: options })).Entry;
    if (choice === NO_ENTRY && state.SkipsLeft[coach] > 0) {
      await api.call(account, 'POST', `/api/drafts/${draftId}/skip`, { teamId: slot.teamId });
      return `${account.name} skipped`;
    }
    const entry = choice === NO_ENTRY ? options[0] : choice;
    const mon = current.offered[options.indexOf(entry)];
    await api.call(account, 'POST', `/api/drafts/${draftId}/pick`, { teamId: slot.teamId, pokemonEntryId: mon.pokemonEntryId });
    return `${account.name} took ${mon.name} (${mon.tier})`;
  }

  async function run() {
    const ids = await setup();
    await loadIndex();
    while (!stopped) {
      const draft = await api.call(admin, 'GET', `/api/drafts/${draftId}`);
      if (draft.state === STATE_COMPLETE) return { ...ids, Stopped: false };
      if (draft.state !== STATE_RUNNING) {
        await sleep(config.DraftPollSeconds * MS_PER_SECOND);
        continue;
      }
      const botTeamIds = new Set(draft.teams.filter((team) => trainerOfCoach(team.coachId) !== null).map((team) => team.id));
      const plan = planTurns({
        draft,
        botTeamIds,
        nowMs: now(),
        delays,
        random,
        minSeconds: config.BotDelayMinSeconds,
        maxSeconds: config.BotDelayMaxSeconds,
      });
      if (plan.due.length === 0) {
        await sleep(Math.min(config.DraftPollSeconds * MS_PER_SECOND, plan.waitMs ?? Infinity));
        continue;
      }
      for (const [order, due] of plan.due.entries()) {
        const current = order === 0 ? draft : await api.call(admin, 'GET', `/api/drafts/${draftId}`);
        const slot = current.onClock.find((row) => row.position === due.position && row.secondsRemaining != null);
        if (slot === undefined) continue;
        try {
          log(await takeTurn(current, slot));
          delays.delete(slot.position);
          failures.delete(slot.position);
        } catch (error) {
          const count = (failures.get(slot.position) ?? 0) + 1;
          failures.set(slot.position, count);
          log(`turn ${slot.position} failed (${count}): ${error.message}`);
          if (count >= MAX_TURN_FAILURES) throw error;
          await sleep(FAILURE_BACKOFF_MS);
        }
      }
    }
    return { ...ids, Stopped: true };
  }

  function stop() {
    stopped = true;
  }

  return { run, stop, setup };
}

module.exports = {
  TIER_NAMES,
  buildPoolIndex,
  buildState,
  coachMap,
  createDraftDriver,
  drafterOrder,
  entryOf,
  pickDelaySeconds,
  planTurns,
  tierOrder,
  turnStartMs,
  unplayableEntries,
};
