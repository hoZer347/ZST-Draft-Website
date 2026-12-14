'use strict';

const assert = require('node:assert/strict');
const { test } = require('node:test');

const { createRelay, decide } = require('../lib/relay');

const USER = '100000000000000001';
const OTHER = '100000000000000002';
const PICKS = '200000000000000001';
const MATCHES = '200000000000000002';
const REAL_LEAGUE = '300000000000000001';
const DM_CHANNEL = '400000000000000001';
const DMS_CLOSED = 50007;
const TEST_GUILD = '500000000000000001';
const LIVE_GUILD = '500000000000000002';
const GENERAL = '600000000000000001';
const MESSAGE = '700000000000000001';

function rules(overrides = {}) {
  return { UserId: USER, Channels: new Set([PICKS, MATCHES]), MaxSends: 3, Sent: 0, ...overrides };
}

test('posts to the test server channels are forwarded', () => {
  assert.equal(decide({ Method: 'POST', Path: `channels/${PICKS}/messages`, Body: {} }, rules()).Action, 'forward');
  assert.equal(decide({ Method: 'POST', Path: `channels/${MATCHES}/messages`, Body: {} }, rules()).Action, 'forward');
});

test('a post to any other channel is refused as closed DMs', () => {
  const decision = decide({ Method: 'POST', Path: `channels/${REAL_LEAGUE}/messages`, Body: {} }, rules());
  assert.equal(decision.Action, 'refuse');
  assert.equal(decision.Body.code, DMS_CLOSED);
});

test('only the user can be DMed', () => {
  assert.equal(decide({ Method: 'POST', Path: 'users/@me/channels', Body: { recipient_id: USER } }, rules()).Opens, USER);
  const bot = decide({ Method: 'POST', Path: 'users/@me/channels', Body: { recipient_id: 'demo-net-3' } }, rules());
  assert.equal(bot.Action, 'refuse');
  assert.equal(bot.Body.code, DMS_CLOSED);
  assert.equal(decide({ Method: 'POST', Path: 'users/@me/channels', Body: { recipient_id: OTHER } }, rules()).Action, 'refuse');
});

test('lookups other than the user are not found and nothing else passes', () => {
  assert.equal(decide({ Method: 'GET', Path: `users/${USER}`, Body: null }, rules()).Action, 'forward');
  assert.equal(decide({ Method: 'GET', Path: `users/${OTHER}`, Body: null }, rules()).Status, 404);
  assert.equal(decide({ Method: 'GET', Path: `guilds/1/members/${USER}`, Body: null }, rules()).Action, 'refuse');
  assert.equal(decide({ Method: 'DELETE', Path: `channels/${PICKS}/messages/1`, Body: null }, rules()).Action, 'refuse');
  assert.equal(decide({ Method: 'POST', Path: `guilds/1/channels`, Body: {} }, rules()).Action, 'refuse');
});

test('the send cap refuses posts once reached', () => {
  const decision = decide({ Method: 'POST', Path: `channels/${PICKS}/messages`, Body: {} }, rules({ Sent: 3 }));
  assert.equal(decision.Action, 'refuse');
  assert.match(decision.Reason, /cap/);
});

function guildRules(overrides = {}) {
  return rules({ GuildId: TEST_GUILD, GuildChannels: new Set([GENERAL]), ...overrides });
}

test('only the test guild can be read', () => {
  for (const path of [`guilds/${TEST_GUILD}`, `guilds/${TEST_GUILD}/channels`, `guilds/${TEST_GUILD}/threads/active`]) {
    assert.equal(decide({ Method: 'GET', Path: path, Body: null }, guildRules()).Action, 'forward');
  }
  for (const path of [`guilds/${LIVE_GUILD}`, `guilds/${LIVE_GUILD}/channels`, `guilds/${LIVE_GUILD}/threads/active`]) {
    assert.equal(decide({ Method: 'GET', Path: path, Body: null }, guildRules()).Action, 'refuse');
  }
  assert.equal(decide({ Method: 'GET', Path: `guilds/${TEST_GUILD}`, Body: null }, rules()).Action, 'refuse');
});

test('the bot may ask who it is only when a test guild is set', () => {
  assert.equal(decide({ Method: 'GET', Path: 'users/@me', Body: null }, guildRules()).Action, 'forward');
  assert.equal(decide({ Method: 'GET', Path: 'users/@me', Body: null }, rules()).Action, 'refuse');
});

test('deletes and listings pass only in channels the test guild listing named', () => {
  const allowed = [
    { Method: 'GET', Path: `channels/${GENERAL}/messages` },
    { Method: 'GET', Path: `channels/${GENERAL}/threads/archived/public` },
    { Method: 'POST', Path: `channels/${GENERAL}/messages/bulk-delete` },
    { Method: 'DELETE', Path: `channels/${GENERAL}/messages/${MESSAGE}` },
  ];
  for (const request of allowed) {
    assert.equal(decide({ ...request, Body: null }, guildRules()).Action, 'forward', request.Path);
    const elsewhere = { ...request, Path: request.Path.replace(GENERAL, REAL_LEAGUE) };
    assert.equal(decide({ ...elsewhere, Body: null }, guildRules()).Action, 'refuse', elsewhere.Path);
    assert.equal(decide({ ...request, Body: null }, guildRules({ GuildId: null })).Action, 'refuse', request.Path);
  }
});

test('the clear never counts against the send cap and the cap never stops it', () => {
  const capped = guildRules({ Sent: 3 });
  const bulk = decide({ Method: 'POST', Path: `channels/${GENERAL}/messages/bulk-delete`, Body: {} }, capped);
  assert.equal(bulk.Action, 'forward');
  assert.equal(bulk.Counts, false);
  assert.equal(decide({ Method: 'POST', Path: `channels/${PICKS}/messages`, Body: {} }, rules()).Counts, true);
});

test('a guild listing unlocks only the channels it says belong to the test guild', async () => {
  const listing = [
    { id: GENERAL, guild_id: TEST_GUILD },
    { id: REAL_LEAGUE, guild_id: LIVE_GUILD },
    { id: MATCHES },
  ];
  const fetchFn = async (url) => {
    const body = url.endsWith('/channels') ? listing : {};
    return new Response(JSON.stringify(body), {
      status: 200,
      headers: { 'content-type': 'application/json', 'x-ratelimit-remaining': '0', 'x-ratelimit-reset-after': '1.5' },
    });
  };
  const relay = createRelay({ userId: USER, channels: [], guildId: TEST_GUILD, maxSends: 1, fetchFn });
  const port = await freePort();
  await relay.listen(port);
  const base = `http://127.0.0.1:${port}/api/v10/`;
  try {
    assert.equal((await fetch(`${base}channels/${GENERAL}/messages/${MESSAGE}`, { method: 'DELETE' })).status, 403);
    const listed = await fetch(`${base}guilds/${TEST_GUILD}/channels`);
    assert.equal(listed.headers.get('x-ratelimit-remaining'), '0');
    assert.equal(listed.headers.get('x-ratelimit-reset-after'), '1.5');
    assert.deepEqual([...relay.rules.GuildChannels], [GENERAL]);
    assert.equal((await fetch(`${base}channels/${GENERAL}/messages/${MESSAGE}`, { method: 'DELETE' })).status, 200);
    assert.equal((await fetch(`${base}channels/${REAL_LEAGUE}/messages/${MESSAGE}`, { method: 'DELETE' })).status, 403);
    assert.equal(relay.rules.Sent, 0);
  } finally {
    await relay.close();
  }
});

function fakeDiscord() {
  const calls = [];
  const fetchFn = async (url, init) => {
    calls.push({ url, init });
    const body = url.endsWith('users/@me/channels') ? { id: DM_CHANNEL } : { id: '1' };
    return new Response(JSON.stringify(body), { status: 200, headers: { 'content-type': 'application/json' } });
  };
  return { calls, fetchFn };
}

test('a forwarded DM opens its channel for the message that follows, and refusals never reach Discord', async () => {
  const discord = fakeDiscord();
  const relay = createRelay({ userId: USER, channels: [PICKS], maxSends: 3, fetchFn: discord.fetchFn });
  const port = await freePort();
  await relay.listen(port);
  const base = `http://127.0.0.1:${port}/api/v10/`;
  const post = (path, body) => fetch(base + path, {
    method: 'POST',
    headers: { Authorization: 'Bot token', 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
  try {
    const refused = await post('users/@me/channels', { recipient_id: OTHER });
    assert.equal(refused.status, 403);
    assert.equal((await refused.json()).code, DMS_CLOSED);
    assert.equal(discord.calls.length, 0);

    assert.equal((await post(`channels/${DM_CHANNEL}/messages`, { content: 'x' })).status, 403);
    assert.equal((await post('users/@me/channels', { recipient_id: USER })).status, 200);
    assert.equal((await post(`channels/${DM_CHANNEL}/messages`, { content: 'x' })).status, 200);

    assert.equal(discord.calls.length, 2);
    assert.equal(discord.calls[1].url, `https://discord.com/api/v10/channels/${DM_CHANNEL}/messages`);
    assert.equal(discord.calls[1].init.headers.Authorization, 'Bot token');
    assert.equal(relay.rules.Sent, 2);
  } finally {
    await relay.close();
  }
});

function freePort() {
  const net = require('node:net');
  return new Promise((resolve) => {
    const server = net.createServer();
    server.listen(0, '127.0.0.1', () => {
      const { port } = server.address();
      server.close(() => resolve(port));
    });
  });
}
