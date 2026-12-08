'use strict';

const { spawn } = require('node:child_process');

function stubLeague(routes) {
  const script = `
    const routes = JSON.parse(process.env.ROUTES);
    const server = require('http').createServer((req, res) => {
      const body = routes[req.url.split('?')[0]];
      if (body === undefined) { res.writeHead(404).end(); return; }
      res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify(body));
    });
    server.listen(0, '127.0.0.1', () => process.stdout.write(String(server.address().port) + '\\n'));`;
  const child = spawn(process.execPath, ['-e', script], { env: Object.assign({}, process.env, { ROUTES: JSON.stringify(routes) }) });
  return new Promise((resolve, reject) => {
    child.stdout.once('data', (d) => resolve({ port: Number(String(d).trim()), stop: () => child.kill() }));
    child.once('error', reject);
  });
}

function withEnv(vars, run) {
  const saved = {};
  for (const k of Object.keys(vars)) { saved[k] = process.env[k]; process.env[k] = vars[k]; }
  try { return run(); }
  finally { for (const k of Object.keys(vars)) { if (saved[k] === undefined) delete process.env[k]; else process.env[k] = saved[k]; } }
}

module.exports = { stubLeague, withEnv };
