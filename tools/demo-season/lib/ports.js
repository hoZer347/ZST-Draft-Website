'use strict';

// Free-port choice for the demo stack, persisted in state.json so a restart reuses it.

const crypto = require('node:crypto');
const net = require('node:net');

const { RESERVED_PORTS } = require('./config');
const { readState, updateState } = require('./state');

const BIND_ADDRESSES = ['127.0.0.1', '0.0.0.0'];
const MAX_PORT = 65535;
const SECRET_BYTES = 24;
const ROLES = ['Dotnet', 'Showdown', 'Client', 'Relay'];

function canBind(port, address) {
  return new Promise((resolve) => {
    const server = net.createServer();
    server.once('error', () => resolve(false));
    server.listen({ port, host: address, exclusive: true }, () => server.close(() => resolve(true)));
  });
}

async function isFree(port) {
  for (const address of BIND_ADDRESSES) {
    if (!(await canBind(port, address))) return false;
  }
  return true;
}

// Walks up from each role's default, skipping reserved ports, ports already taken for another role
// and anything in use. `ours` are ports our own running stack holds, which count as free.
async function pickPorts({ defaults, persisted = null, ours = [], reserved = RESERVED_PORTS, free = isFree }) {
  const chosen = {};
  const taken = new Set(reserved);
  const usable = async (port) => port <= MAX_PORT && !taken.has(port) && (ours.includes(port) || (await free(port)));
  for (const role of ROLES) {
    const kept = persisted?.[role];
    if (kept !== undefined && (await usable(kept))) {
      chosen[role] = kept;
    } else {
      let port = defaults[role];
      while (!(await usable(port))) {
        port += 1;
        if (port > MAX_PORT) throw new Error(`no free port found for ${role}`);
      }
      chosen[role] = port;
    }
    taken.add(chosen[role]);
  }
  return chosen;
}

async function choosePorts({ dataRoot, defaults, ours = [], free = isFree }) {
  const state = readState(dataRoot);
  const ports = await pickPorts({ defaults, persisted: state.Ports, ours, free });
  const reportSecret = state.ReportSecret ?? crypto.randomBytes(SECRET_BYTES).toString('hex');
  updateState(dataRoot, { Ports: ports, ReportSecret: reportSecret });
  return { Ports: ports, ReportSecret: reportSecret };
}

module.exports = { choosePorts, pickPorts, isFree };
