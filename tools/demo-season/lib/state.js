'use strict';

// <data root>\state.json: ports, the report secret and where the draft and season got to.

const fs = require('node:fs');
const path = require('node:path');

const STATE_FILE = 'state.json';

function stateFile(dataRoot) {
  return path.join(dataRoot, STATE_FILE);
}

function readState(dataRoot) {
  const file = stateFile(dataRoot);
  return fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8')) : {};
}

function writeState(dataRoot, state) {
  fs.mkdirSync(dataRoot, { recursive: true });
  const file = stateFile(dataRoot);
  const temporary = `${file}.tmp`;
  fs.writeFileSync(temporary, `${JSON.stringify(state, null, 2)}\n`);
  fs.renameSync(temporary, file);
}

function updateState(dataRoot, patch) {
  const state = { ...readState(dataRoot), ...patch };
  writeState(dataRoot, state);
  return state;
}

module.exports = { readState, writeState, updateState, stateFile };
