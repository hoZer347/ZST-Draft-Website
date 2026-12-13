'use strict';

// The demo season's settings: named defaults, overridden by <data root>\demo-season.json
// (written by the host, it also holds the user's identity) and then by env vars for tests.

const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const CONFIG_FILE = 'demo-season.json';
const CPU_FRACTION = 0.8;
const CORES_PER_BATTLE = 2;
const RESERVED_PORTS = Object.freeze([5211, 5212, 5199, 8787, 8791]);
const BOT_DELAY_MIN_ENV = 'DEMO_BOT_DELAY_MIN_SECONDS';
const BOT_DELAY_MAX_ENV = 'DEMO_BOT_DELAY_MAX_SECONDS';

const DEFAULT_PORTS = Object.freeze({ Dotnet: 5230, Showdown: 8830, Client: 8831, Relay: 5231 });
const DEFAULT_MAX_SENDS = 40;

const DEFAULTS = Object.freeze({
  BotDelayMinSeconds: 60,
  BotDelayMaxSeconds: 120,
  CoachCount: 8,
  Weeks: 7,
  PickTimerSeconds: 86400,
  UserRegularWeek: 1,
  BotAttempts: 3,
  ReportWaitSeconds: 45,
  UserRetrySeconds: 30,
  DraftPollSeconds: 2,
  SchedulePollSeconds: 5,
});

function defaultConcurrency(cores) {
  return Math.max(1, Math.floor((cores * CPU_FRACTION) / CORES_PER_BATTLE));
}

function readConfigFile(dataRoot) {
  const file = path.join(dataRoot, CONFIG_FILE);
  return fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8')) : {};
}

function envNumber(env, name) {
  const text = env[name];
  if (text === undefined || text === '') return undefined;
  const value = Number(text);
  if (!Number.isFinite(value) || value < 0) throw new Error(`${name} must be a number of seconds, got ${text}`);
  return value;
}

function loadConfig({ dataRoot, env = process.env, cores = os.availableParallelism() }) {
  const file = readConfigFile(dataRoot);
  const config = {
    ...DEFAULTS,
    Concurrency: defaultConcurrency(cores),
    ...file,
    Ports: { ...DEFAULT_PORTS, ...(file.Ports ?? {}) },
    Discord: { MaxSends: DEFAULT_MAX_SENDS, ...(file.Discord ?? {}) },
    DataRoot: dataRoot,
  };
  config.BotDelayMinSeconds = envNumber(env, BOT_DELAY_MIN_ENV) ?? config.BotDelayMinSeconds;
  config.BotDelayMaxSeconds = envNumber(env, BOT_DELAY_MAX_ENV) ?? config.BotDelayMaxSeconds;
  if (config.BotDelayMinSeconds > config.BotDelayMaxSeconds) {
    throw new Error('BotDelayMinSeconds is above BotDelayMaxSeconds');
  }
  for (const port of Object.values(config.Ports)) {
    if (RESERVED_PORTS.includes(port)) throw new Error(`port ${port} is reserved for the live site`);
  }
  return config;
}

function requireUser(config) {
  const user = config.User;
  if (!user?.DiscordId || !user?.Name) {
    throw new Error(`${path.join(config.DataRoot, CONFIG_FILE)} needs User.DiscordId and User.Name`);
  }
  return user;
}

module.exports = {
  CONFIG_FILE,
  DEFAULTS,
  DEFAULT_MAX_SENDS,
  DEFAULT_PORTS,
  RESERVED_PORTS,
  defaultConcurrency,
  loadConfig,
  requireUser,
};
