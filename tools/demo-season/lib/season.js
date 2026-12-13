'use strict';

// Season driver: every Pending match that is not reserved for the user is a real Showdown battle on
// the demo Showdown. Rounds run in order, at most Concurrency battles at once. The user's match in
// UserRegularWeek and first playoff series are reserved: the opponent bot challenges the user, game after
// game, until the site records the match. Everything is derived from the schedule, so a restart
// resumes where the site is.

const { botAccount, trainerOfCoach } = require('./coaches');

const PENDING = 'Pending';
const PLAYOFF_BASE = 1000;
const MS_PER_SECOND = 1000;
const SHOWDOWN_NAME_MAX = 18;
const NET_SUFFIX = ' Net';
const HOLD_SECONDS = 120;
const CLEAN_POLLS_TO_FINISH = 2;

// Pure helpers

function isPlayoff(match) {
  return match.playoffRound != null && match.playoffRound > 0;
}

function roundKey(match) {
  return isPlayoff(match) ? PLAYOFF_BASE + match.playoffRound : match.week;
}

function groupRounds(matches) {
  const rounds = new Map();
  for (const match of matches) {
    const key = roundKey(match);
    if (!rounds.has(key)) rounds.set(key, []);
    rounds.get(key).push(match);
  }
  return [...rounds.entries()].sort((a, b) => a[0] - b[0]).map(([key, group]) => ({ key, matches: group }));
}

function involves(match, teamId) {
  return match.homeTeamId === teamId || match.awayTeamId === teamId;
}

// The user's regular match in `userRegularWeek` and every game of their first playoff series.
function reservedMatchIds(matches, userTeamId, userRegularWeek) {
  const own = matches.filter((match) => involves(match, userTeamId));
  const reserved = new Set(own.filter((match) => !isPlayoff(match) && match.week === userRegularWeek).map((match) => match.id));
  const playoffs = own.filter(isPlayoff);
  if (playoffs.length > 0) {
    const first = Math.min(...playoffs.map((match) => match.playoffRound));
    for (const match of playoffs) if (match.playoffRound === first) reserved.add(match.id);
  }
  return reserved;
}

function opponentOf(match, teamId) {
  return match.homeTeamId === teamId ? match.awayTeamId : match.homeTeamId;
}

// Who challenges whom. The user's team is played by the net (Sim format); the bot the user is
// waiting to play is always the one challenged in its other matches, as a Showdown name may only
// have one challenge out at a time.
function assignSides(match, { userTeamId, heldTeamIds }) {
  if (involves(match, userTeamId)) {
    return { Challenger: userTeamId, Target: opponentOf(match, userTeamId), Net: true };
  }
  const held = [match.homeTeamId, match.awayTeamId].find((id) => heldTeamIds.has(id));
  if (held !== undefined) return { Challenger: opponentOf(match, held), Target: held, Net: false };
  return { Challenger: match.homeTeamId, Target: match.awayTeamId, Net: false };
}

function netName(userName) {
  return `${userName.slice(0, SHOWDOWN_NAME_MAX - NET_SUFFIX.length)}${NET_SUFFIX}`;
}

// The earliest round that still has a Pending match that is not reserved, with those matches.
function nextRound(matches, reserved) {
  for (const round of groupRounds(matches)) {
    const open = round.matches.filter((match) => match.result === PENDING && !reserved.has(match.id));
    if (open.length > 0) return { key: round.key, matches: open };
  }
  return null;
}

function isFinished(matches) {
  return matches.length > 0 && matches.some(isPlayoff) && matches.every((match) => match.result !== PENDING);
}

// Driver

function createSeasonDriver({
  api,
  admin,
  config,
  user,
  manifest,
  builder,
  bots,
  toId,
  formats,
  pack,
  leagueId,
  sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
  log = () => {},
}) {
  const rosters = new Map();
  const running = new Set();
  const failures = [];
  let stopped = false;
  let active = 0;
  const waiting = [];

  async function slot() {
    if (active >= config.Concurrency) await new Promise((resolve) => waiting.push(resolve));
    active++;
    return () => {
      active--;
      waiting.shift()?.();
    };
  }

  async function schedule() {
    return api.call(admin, 'GET', `/api/leagues/${leagueId}/schedule`);
  }

  async function rosterOf(showdownName) {
    const id = toId(showdownName);
    if (!rosters.has(id)) {
      const reply = await api.getPublic(`/api/showdown/roster/${encodeURIComponent(id)}`);
      if (!reply.found) throw new Error(`the site has no roster for ${showdownName}`);
      rosters.set(id, reply.mons);
    }
    return rosters.get(id);
  }

  function describe(sched, teamId) {
    const team = sched.teams.find((row) => row.id === teamId);
    const trainer = trainerOfCoach(team.coachId);
    return trainer === null
      ? { TeamId: teamId, Human: true, Name: user.Name, Trainer: manifest.Best }
      : { TeamId: teamId, Human: false, Name: botAccount(trainer).name, Trainer: trainer };
  }

  async function teamFor(side, foe, seed) {
    const text = await builder.BuildTeam({
      Trainer: side.Trainer,
      Roster: await rosterOf(side.Name),
      Foe: await rosterOf(foe.Name),
      Seed: seed,
    });
    return pack(text);
  }

  async function settled(id) {
    const deadline = Date.now() + config.ReportWaitSeconds * MS_PER_SECOND;
    for (;;) {
      const sched = await schedule();
      if (sched.matches.find((match) => match.id === id)?.result !== PENDING) return true;
      if (Date.now() > deadline) return false;
      await sleep(config.SchedulePollSeconds * MS_PER_SECOND);
    }
  }

  async function playBotMatch(sched, match, heldTeamIds) {
    const sides = assignSides(match, { userTeamId: sched.myTeamId, heldTeamIds });
    const challenger = describe(sched, sides.Challenger);
    const target = describe(sched, sides.Target);
    const challengerName = sides.Net ? netName(user.Name) : challenger.Name;
    const format = sides.Net ? formats.Sim : formats.League;
    const challengerBot = await bots.get(challengerName, challenger.Trainer);
    const targetBot = await bots.get(target.Name, target.Trainer);
    for (let attempt = 1; attempt <= config.BotAttempts; attempt++) {
      const release = await slot();
      try {
        const challengerTeam = await teamFor(challenger, target, match.id);
        const targetTeam = await teamFor(target, challenger, match.id);
        targetBot.expect(challengerName, targetTeam);
        log(`match ${match.id} (${challengerName} v ${target.Name}) attempt ${attempt}`);
        await challengerBot.challenge(target.Name, format, challengerTeam);
      } finally {
        targetBot.forget(challengerName);
        release();
      }
      if (await settled(match.id)) return;
      log(`match ${match.id} did not record, retrying`);
    }
    throw new Error(`match ${match.id} did not record after ${config.BotAttempts} attempts`);
  }

  async function holdUserMatch(sched, match) {
    const opponent = describe(sched, opponentOf(match, sched.myTeamId));
    const bot = await bots.get(opponent.Name, opponent.Trainer);
    const me = describe(sched, sched.myTeamId);
    log(`match ${match.id} is yours: ${opponent.Name} will challenge ${user.Name}`);
    while (!stopped) {
      const team = await teamFor(opponent, me, match.id);
      const room = await bot.challenge(user.Name, formats.League, team, HOLD_SECONDS * MS_PER_SECOND);
      if (room !== null && (await settled(match.id))) return;
      if (room === null) await sleep(config.UserRetrySeconds * MS_PER_SECOND);
      const fresh = (await schedule()).matches.find((row) => row.id === match.id);
      if (fresh.result !== PENDING) return;
    }
  }

  function track(key, work) {
    running.add(key);
    work.catch((error) => failures.push(error)).finally(() => running.delete(key));
  }

  async function run() {
    let clean = 0;
    while (!stopped) {
      if (failures.length > 0) throw failures[0];
      const sched = await schedule();
      const reserved = reservedMatchIds(sched.matches, sched.myTeamId, config.UserRegularWeek);
      const pendingReserved = sched.matches.filter((match) => reserved.has(match.id) && match.result === PENDING);
      const heldTeamIds = new Set(pendingReserved.map((match) => opponentOf(match, sched.myTeamId)));
      for (const match of pendingReserved) {
        if (!running.has(match.id)) track(match.id, holdUserMatch(sched, match));
      }
      const round = nextRound(sched.matches, reserved);
      if (round !== null) {
        for (const match of round.matches) {
          if (!running.has(match.id)) track(match.id, playBotMatch(sched, match, heldTeamIds));
        }
      }
      clean = isFinished(sched.matches) ? clean + 1 : 0;
      if (clean >= CLEAN_POLLS_TO_FINISH) return { Stopped: false };
      await sleep(config.SchedulePollSeconds * MS_PER_SECOND);
    }
    return { Stopped: true };
  }

  function stop() {
    stopped = true;
  }

  return { run, stop };
}

module.exports = {
  PLAYOFF_BASE,
  assignSides,
  createSeasonDriver,
  groupRounds,
  isFinished,
  netName,
  nextRound,
  opponentOf,
  reservedMatchIds,
  roundKey,
};
