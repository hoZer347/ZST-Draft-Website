'use strict';

// Showdown bots for the demo season. They extend the snapshot's DraftBot Bot and Decider (never
// edited) so that one connection can play several games: the team to use is chosen per opponent,
// and the formats are per challenge. Each coach's bot pilots with that trainer's own battler net.

const fs = require('node:fs');

const { SnapshotLayout } = require('./paths');

const BATTLE_ROOM = /^battle-/;
const PLAYER_LINE = /^\|player\|p[12]\|([^|]*)\|/;
const CHALLENGE_LINE = /^\/challenge ([^\s|]+)/;
const CHALLENGE_ENDED = '/challenge';
const POPUP_LINE = '|popup|';
const RANK_PREFIX = /^[^A-Za-z0-9]+/;
const POLL_MS = 3000;
const GAP_MS = 2000;
const NEVER_MS = 2147483647;

function createWeightedDecider({ Decider, ServeSession }, { exe, dexPath, weights, onFatal }) {
  class WeightedDecider extends Decider {
    constructor() {
      super({ Exit: onFatal, League: '' });
    }

    async Start() {
      await this.Spawn();
    }

    async Spawn() {
      this.m_session = new ServeSession({ Exe: exe, ExeArgs: [], DexPath: dexPath, WeightsPath: weights });
      const reply = await this.m_session.Request({ cmd: 'ping' });
      if (typeof reply?.type !== 'string') throw new Error('decide host gave no usable reply');
    }
  }
  return new WeightedDecider();
}

function createDemoBotClass({ Bot, ToId }) {
  return class DemoBot extends Bot {
    constructor(options) {
      super(options);
      this.m_name = options.Name;
      this.m_selfId = ToId(options.Name);
      this.m_accepted = options.Accepted;
      this.m_expected = new Map();
      this.m_players = new Map();
      this.m_endedRooms = new Set();
      this.m_claimed = new Set();
      this.m_target = null;
      this.m_chain = Promise.resolve();
      this.m_log = options.Log ?? (() => {});
    }

    expect(challenger, team) {
      this.m_expected.set(ToId(challenger), team);
    }

    forget(challenger) {
      this.m_expected.delete(ToId(challenger));
    }

    OnMessage(room, lines) {
      if (BATTLE_ROOM.test(room) && !this.m_games.has(room)) this.notePlayers(room, lines);
      super.OnMessage(room, lines);
    }

    notePlayers(room, lines) {
      for (const line of lines) {
        const found = PLAYER_LINE.exec(line);
        if (found === null || found[1] === '') continue;
        if (!this.m_players.has(room)) this.m_players.set(room, new Set());
        this.m_players.get(room).add(ToId(found[1]));
      }
    }

    OnLobbyLine(line) {
      const parts = line.split('|');
      if (parts[1] === 'pm') {
        this.onChallengeMessage(parts[2], parts.slice(4).join('|'));
        return;
      }
      if (line.startsWith(POPUP_LINE)) this.m_log(`${this.m_name} popup: ${line.slice(POPUP_LINE.length)}`);
      super.OnLobbyLine(line);
    }

    onChallengeMessage(sender, text) {
      const senderId = ToId(sender);
      if (text === CHALLENGE_ENDED) {
        if (senderId === this.m_selfId || senderId === this.m_target) this.Notify('gone');
        return;
      }
      const found = CHALLENGE_LINE.exec(text);
      if (found === null || senderId === this.m_selfId) return;
      const name = sender.replace(RANK_PREFIX, '');
      const team = this.m_expected.get(senderId);
      if (team === undefined || !this.m_accepted.includes(found[1])) {
        this.m_client.Send(`|/reject ${name}`);
        this.m_log(`${this.m_name} rejected ${name} (${found[1]})`);
        return;
      }
      this.m_client.Send(`|/utm ${team}`);
      this.m_client.Send(`|/accept ${name}`);
      this.m_log(`${this.m_name} accepted ${name}`);
    }

    OnEnd(game) {
      this.m_endedRooms.add(game.Room);
      super.OnEnd(game);
    }

    // Challenges `target` and resolves with the room of the battle once it has ended, or null if no
    // battle started (declined, cancelled, or still unstarted after `startTimeoutMs`).
    challenge(target, format, team, startTimeoutMs = Infinity) {
      const run = this.m_chain.then(() => this.challengeNow(target, format, team, startTimeoutMs));
      this.m_chain = run.catch(() => {});
      return run;
    }

    async challengeNow(target, format, team, startTimeoutMs) {
      await this.WaitOnline(target);
      this.m_target = ToId(target);
      this.m_client.Send(`|/utm ${team}`);
      this.m_client.Send(`|/challenge ${target}, ${format}`);
      this.m_log(`${this.m_name} challenged ${target}`);
      const room = await this.holdChallenge(target, startTimeoutMs);
      this.m_target = null;
      if (room === null) return null;
      while (!this.m_endedRooms.has(room)) await this.WaitFor(['end'], NEVER_MS);
      return room;
    }

    roomWith(id) {
      for (const [room, players] of this.m_players) {
        if (players.has(id) && !this.m_claimed.has(room) && !this.m_endedRooms.has(room)) {
          this.m_claimed.add(room);
          return room;
        }
      }
      return null;
    }

    async holdChallenge(target, startTimeoutMs) {
      const id = ToId(target);
      const deadline = Date.now() + startTimeoutMs;
      for (;;) {
        const started = this.roomWith(id);
        if (started !== null) return started;
        if (Date.now() > deadline) {
          this.m_client.Send(`|/cancelchallenge ${target}`);
          return null;
        }
        let kind = await this.WaitFor(['start', 'gone'], POLL_MS);
        if (kind === 'timeout') {
          this.m_details.delete(id);
          this.m_client.Send(`|/cmd userdetails ${target}`);
          kind = await this.WaitFor(['details', 'start', 'gone'], POLL_MS);
          if (kind === 'details' && this.m_details.get(id) === false) {
            this.m_client.Send(`|/cancelchallenge ${target}`);
            return null;
          }
        }
        if (kind === 'gone') {
          await this.WaitFor(['start'], GAP_MS);
          return this.roomWith(id);
        }
      }
    }
  };
}

// Connects one DemoBot per Showdown name, each with a decider on its own trainer's battler net.
function createBotFactory({ draftbot, snapshotDir, dex, showdownUrl, accepted, log, onFatal }) {
  const paths = SnapshotLayout(snapshotDir);
  const DemoBot = createDemoBotClass(draftbot);
  const bots = new Map();
  let closing = false;

  async function connect(name, trainer) {
    const decider = createWeightedDecider(draftbot, {
      exe: paths.DecideExe,
      dexPath: paths.Dex,
      weights: paths.BattlerFull(trainer),
      onFatal: (code) => onFatal(new Error(`the decide host for ${name} failed (${code})`)),
    });
    if (!fs.existsSync(paths.BattlerFull(trainer))) throw new Error(`${paths.BattlerFull(trainer)} is missing`);
    await decider.Start();
    const bot = new DemoBot({
      Name: name,
      Url: showdownUrl,
      Dex: dex,
      Decider: decider,
      Accepted: accepted,
      Timer: false,
      Challenge: null,
      Log: log,
      OnClose: () => {
        if (!closing) onFatal(new Error(`${name} lost its Showdown connection`));
      },
    });
    await bot.Connect();
    return { bot, decider };
  }

  function get(name, trainer) {
    const id = draftbot.ToId(name);
    if (!bots.has(id)) bots.set(id, connect(name, trainer));
    return bots.get(id).then((entry) => entry.bot);
  }

  async function closeAll() {
    closing = true;
    for (const settled of await Promise.allSettled(bots.values())) {
      if (settled.status !== 'fulfilled') continue;
      settled.value.bot.Close();
      settled.value.decider.Close();
    }
  }

  return { get, closeAll };
}

module.exports = { createBotFactory, createDemoBotClass, createWeightedDecider };
