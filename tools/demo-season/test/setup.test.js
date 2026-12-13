'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');

const { botAccounts, trainerOfCoach, userAccount } = require('../lib/coaches');
const { DEFAULTS, RESERVED_PORTS, defaultConcurrency, loadConfig, requireUser } = require('../lib/config');
const { pickPorts } = require('../lib/ports');

const DEFAULT_PORTS = { Dotnet: 5230, Showdown: 8830, Client: 8831, Relay: 5231 };
const LIVE_PORT = 5211;

function tempRoot(config) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-season-test-'));
  if (config) fs.writeFileSync(path.join(root, 'demo-season.json'), JSON.stringify(config));
  return root;
}

test('concurrency stays at about 80% of the cores, two per battle, at least one', () => {
  assert.equal(defaultConcurrency(16), 6);
  assert.equal(defaultConcurrency(8), 3);
  assert.equal(defaultConcurrency(1), 1);
});

test('bot delays default to 60 to 120 seconds and the file then env override them', () => {
  assert.equal(DEFAULTS.BotDelayMinSeconds, 60);
  assert.equal(DEFAULTS.BotDelayMaxSeconds, 120);
  const root = tempRoot({ BotDelayMinSeconds: 5, BotDelayMaxSeconds: 10 });
  assert.equal(loadConfig({ dataRoot: root, env: {}, cores: 16 }).BotDelayMaxSeconds, 10);
  const fromEnv = loadConfig({ dataRoot: root, env: { DEMO_BOT_DELAY_MIN_SECONDS: '1', DEMO_BOT_DELAY_MAX_SECONDS: '2' }, cores: 16 });
  assert.equal(fromEnv.BotDelayMinSeconds, 1);
  assert.equal(fromEnv.BotDelayMaxSeconds, 2);
  assert.throws(() => loadConfig({ dataRoot: root, env: { DEMO_BOT_DELAY_MIN_SECONDS: '30' }, cores: 16 }), /above/);
});

test('a live port in the config is refused', () => {
  const root = tempRoot({ Ports: { Dotnet: LIVE_PORT } });
  assert.throws(() => loadConfig({ dataRoot: root, env: {}, cores: 16 }), /reserved/);
});

test('the user identity and Discord ids come from the data root, not the repo', () => {
  const root = tempRoot({ User: { DiscordId: '1', Name: 'Coach' }, Discord: { PickChannelId: '2' } });
  const config = loadConfig({ dataRoot: root, env: {}, cores: 16 });
  assert.equal(requireUser(config).Name, 'Coach');
  assert.equal(config.Discord.PickChannelId, '2');
  assert.equal(config.Discord.MaxSends, 40);
  assert.throws(() => requireUser(loadConfig({ dataRoot: tempRoot(), env: {}, cores: 16 })), /User.DiscordId/);
});

test('ports skip the live ones, ones in use and ones another role took', async () => {
  const busy = new Set([5230, 8830]);
  const ports = await pickPorts({
    defaults: { ...DEFAULT_PORTS, Relay: 5230 },
    free: async (port) => !busy.has(port),
  });
  assert.equal(ports.Dotnet, 5231);
  assert.equal(ports.Showdown, 8831);
  assert.equal(ports.Client, 8832);
  assert.equal(ports.Relay, 5232);
  for (const port of Object.values(ports)) assert.ok(!RESERVED_PORTS.includes(port));
});

test('a persisted port our own stack holds is kept', async () => {
  const persisted = { Dotnet: 5240, Showdown: 8840, Client: 8841, Relay: 5241 };
  const ports = await pickPorts({ defaults: DEFAULT_PORTS, persisted, ours: Object.values(persisted), free: async () => false });
  assert.deepEqual(ports, persisted);
});

test('a reserved default walks past the live site', async () => {
  const ports = await pickPorts({ defaults: { ...DEFAULT_PORTS, Dotnet: LIVE_PORT }, free: async () => true });
  assert.equal(ports.Dotnet, LIVE_PORT + 2);
});

test('seven bots from the snapshot plus the user as admin', () => {
  const bots = botAccounts({ Bots: [9, 4, 7, 1, 3, 2, 8, 5] }, 8);
  assert.deepEqual(bots.map((b) => b.trainer), [9, 4, 7, 1, 3, 2, 8]);
  assert.equal(trainerOfCoach(bots[0].id), 9);
  assert.equal(trainerOfCoach('209262115196895232'), null);
  assert.throws(() => botAccounts({ Bots: [1, 2] }, 8), /7 needed/);
  const user = userAccount({ DiscordId: '1', Name: 'Coach' });
  assert.equal(user.admin, true);
  assert.equal(user.trainer, null);
});
