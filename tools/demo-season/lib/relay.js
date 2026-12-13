'use strict';

// Loopback stand-in for Discord's API, so the demo site can only ever reach the test server and the
// demo user. The demo .NET is pointed at it with Discord__ApiBase; it forwards the few calls the
// rules allow (with the incoming Authorization header only) and refuses everything else.
//
// Run directly it reads the data root's demo-season.json and state.json: node lib/relay.js

const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');

const { DEFAULT_MAX_SENDS, RESERVED_PORTS, loadConfig, requireUser } = require('./config');
const { readState } = require('./state');

const LOOPBACK = '127.0.0.1';
const UPSTREAM = 'https://discord.com/api/v10/';
const API_PREFIX = '/api/v10/';
const LOG_FOLDER = 'logs';
const LOG_FILE = 'relay.log';
const USER_AGENT = 'DiscordBot (demo-season-relay, 1.0)';
const DM_OPEN_PATH = 'users/@me/channels';
const CHANNEL_MESSAGES = /^channels\/(\d+)\/messages$/;
const USER_LOOKUP = /^users\/(\d+)$/;
const DMS_CLOSED = { code: 50007, message: 'Cannot send messages to this user' };
const NOT_FOUND = { code: 10013, message: 'Unknown User' };
const STATUS_FORBIDDEN = 403;
const STATUS_NOT_FOUND = 404;
const STATUS_BAD_REQUEST = 400;
const STATUS_BAD_GATEWAY = 502;
const FORWARD = 'forward';
const REFUSE = 'refuse';

function refuse(Status, Body, Reason) {
  return { Action: REFUSE, Status, Body, Reason };
}

function forward(Reason, Opens = null) {
  return { Action: FORWARD, Reason, Opens };
}

// request: { Method, Path (after /api/v10/), Body (parsed JSON or null) }
// rules: { UserId, Channels: Set of channel ids, MaxSends, Sent: number of POSTs forwarded so far }
function decide(request, rules) {
  const method = request.Method.toUpperCase();
  const target = request.Path;
  if (method === 'GET') {
    const lookup = USER_LOOKUP.exec(target);
    return lookup !== null && lookup[1] === rules.UserId
      ? forward('user lookup')
      : refuse(STATUS_NOT_FOUND, NOT_FOUND, 'lookup refused');
  }
  if (method !== 'POST') return refuse(STATUS_FORBIDDEN, DMS_CLOSED, `${method} refused`);
  const message = CHANNEL_MESSAGES.exec(target);
  const opensDm = target === DM_OPEN_PATH;
  if (message === null && !opensDm) return refuse(STATUS_FORBIDDEN, DMS_CLOSED, 'endpoint refused');
  if (rules.Sent >= rules.MaxSends) return refuse(STATUS_FORBIDDEN, DMS_CLOSED, `send cap ${rules.MaxSends} reached`);
  if (opensDm) {
    return String(request.Body?.recipient_id) === rules.UserId
      ? forward('dm open', rules.UserId)
      : refuse(STATUS_FORBIDDEN, DMS_CLOSED, 'dm to another user refused');
  }
  return rules.Channels.has(message[1])
    ? forward('channel message')
    : refuse(STATUS_FORBIDDEN, DMS_CLOSED, `channel ${message[1]} is not allowed`);
}

function createRelay({ userId, channels, maxSends = DEFAULT_MAX_SENDS, fetchFn = fetch, log = () => {} }) {
  const rules = { UserId: String(userId), Channels: new Set(channels.filter(Boolean).map(String)), MaxSends: maxSends, Sent: 0 };

  async function readBody(request) {
    const chunks = [];
    for await (const chunk of request) chunks.push(chunk);
    return Buffer.concat(chunks);
  }

  function reply(response, status, body) {
    response.writeHead(status, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify(body));
  }

  async function handle(request, response) {
    const url = new URL(request.url, `http://${LOOPBACK}`);
    if (!url.pathname.startsWith(API_PREFIX)) return reply(response, STATUS_NOT_FOUND, NOT_FOUND);
    const raw = await readBody(request);
    let body = null;
    try {
      body = raw.length === 0 ? null : JSON.parse(raw.toString('utf8'));
    } catch {
      return reply(response, STATUS_BAD_REQUEST, { code: 50109, message: 'Invalid JSON' });
    }
    const target = url.pathname.slice(API_PREFIX.length);
    const decision = decide({ Method: request.method, Path: target, Body: body }, rules);
    if (decision.Action === REFUSE) {
      log(`REFUSE ${request.method} ${target}: ${decision.Reason}`);
      return reply(response, decision.Status, decision.Body);
    }
    const isPost = request.method.toUpperCase() === 'POST';
    if (isPost) rules.Sent += 1;
    const headers = { 'User-Agent': USER_AGENT };
    if (request.headers.authorization) headers.Authorization = request.headers.authorization;
    if (isPost) headers['Content-Type'] = 'application/json';
    const upstream = await fetchFn(`${UPSTREAM}${target}${url.search}`, {
      method: request.method,
      headers,
      body: isPost ? raw : undefined,
    });
    const text = await upstream.text();
    log(`FORWARD ${request.method} ${target} (${decision.Reason}) -> ${upstream.status}, ${rules.Sent}/${rules.MaxSends} sends`);
    if (decision.Opens !== null && upstream.ok) {
      try {
        const channelId = JSON.parse(text).id;
        if (channelId) rules.Channels.add(String(channelId));
      } catch {
        log('the DM channel reply was not JSON, so it stays blocked');
      }
    }
    const retryAfter = upstream.headers.get('retry-after');
    response.writeHead(upstream.status, {
      'Content-Type': upstream.headers.get('content-type') ?? 'application/json',
      ...(retryAfter ? { 'Retry-After': retryAfter } : {}),
    });
    response.end(text);
  }

  const server = http.createServer((request, response) => {
    handle(request, response).catch((error) => {
      log(`ERROR ${request.method} ${request.url}: ${error.message}`);
      if (!response.headersSent) reply(response, STATUS_BAD_GATEWAY, { message: 'relay failure' });
    });
  });

  return {
    rules,
    listen: (port) => new Promise((resolve, reject) => {
      server.once('error', reject);
      server.listen(port, LOOPBACK, resolve);
    }),
    close: () => new Promise((resolve) => server.close(resolve)),
  };
}

async function main() {
  const { DataRoot } = require('./paths');
  const dataRoot = DataRoot();
  const config = loadConfig({ dataRoot });
  const user = requireUser(config);
  const port = readState(dataRoot).Ports?.Relay;
  if (!port || RESERVED_PORTS.includes(port)) throw new Error('state.json has no usable relay port, run run.js --prepare first');
  const discord = config.Discord;
  const logDir = path.join(dataRoot, LOG_FOLDER);
  fs.mkdirSync(logDir, { recursive: true });
  const logFile = path.join(logDir, LOG_FILE);
  const relay = createRelay({
    userId: user.DiscordId,
    channels: [discord.PickChannelId, discord.MatchChannelId],
    maxSends: discord.MaxSends,
    log: (line) => fs.appendFileSync(logFile, `${new Date().toISOString()} ${line}\n`),
  });
  await relay.listen(port);
  fs.appendFileSync(logFile, `${new Date().toISOString()} relay listening on ${LOOPBACK}:${port}\n`);
}

if (require.main === module) {
  main().catch((error) => {
    process.stderr.write(`${error.message}\n`);
    process.exit(1);
  });
}

module.exports = { createRelay, decide };
