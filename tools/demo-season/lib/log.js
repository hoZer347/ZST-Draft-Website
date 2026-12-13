'use strict';

const fs = require('node:fs');
const path = require('node:path');
const util = require('node:util');

const LOG_FOLDER = 'logs';
const LOG_FILE = 'run.log';

// Timestamped lines to stdout and logs/run.log. console.error goes there too, as the detached
// run has no console and DraftBot's deciders report why they died through it.
function createLog(dataRoot) {
  const dir = path.join(dataRoot, LOG_FOLDER);
  fs.mkdirSync(dir, { recursive: true });
  const file = path.join(dir, LOG_FILE);
  return (line) => {
    const text = `${new Date().toISOString()} ${line}`;
    process.stdout.write(`${text}\n`);
    fs.appendFileSync(file, `${text}\n`);
  };
}

function captureConsoleErrors(log) {
  console.error = (...args) => log(util.format(...args));
}

module.exports = { LOG_FILE, LOG_FOLDER, captureConsoleErrors, createLog };
