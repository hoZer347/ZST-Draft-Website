'use strict';

const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const path = require('node:path');
const { test } = require('node:test');

const START_SCRIPT = path.join(__dirname, '..', 'Start.ps1');
const ROOT = 'C:\\Data\\DraftLeague\\demo-season';
const CHANNEL = '200000000000000002';

function runFunction(name, call, env, variables = []) {
  const script = [
    '$ErrorActionPreference = "Stop"',
    'Set-StrictMode -Version Latest',
    '$ast = [System.Management.Automation.Language.Parser]::ParseFile($env:START_SCRIPT, [ref]$null, [ref]$null)',
    `foreach ($variable in @(${variables.map((v) => `'${v}'`).join(', ')})) { $assignment = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq "\`$$variable" }, $false); Invoke-Expression $assignment.Extent.Text }`,
    `$function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq '${name}' }, $true)`,
    'Invoke-Expression $function.Extent.Text',
    call,
  ].join('; ');
  return execFileSync('powershell', ['-NoProfile', '-NonInteractive', '-Command', script], {
    env: { ...process.env, START_SCRIPT, ...env },
    encoding: 'utf8',
  }).trim();
}

function owns(commandLine, root) {
  const call = 'if (Test-OwnedCommandLine $env:COMMAND_LINE $env:ROOT) { "yes" } else { "no" }';
  return runFunction('Test-OwnedCommandLine', call, { COMMAND_LINE: commandLine, ROOT: root }) === 'yes';
}

function pickChannel(config) {
  const call = '$channel = Get-PickChannel ($env:CONFIG | ConvertFrom-Json); if ($null -eq $channel) { "none" } else { $channel }';
  return runFunction('Get-PickChannel', call, { CONFIG: JSON.stringify(config) });
}

function taskPrefix(root) {
  return runFunction('Get-RootTaskPrefix', 'Get-RootTaskPrefix $env:ROOT', { ROOT: root }, ['TaskPrefix', 'RootKeyLength']);
}

test('a process under the data root is owned', () => {
  assert.equal(owns(`"node.exe" ${ROOT}\\site\\battle-server\\scripts\\showdown.js`, ROOT), true);
  assert.equal(owns(`node run.js --data-root ${ROOT}`, ROOT), true);
  assert.equal(owns(`node run.js --data-root "${ROOT}"`, ROOT), true);
});

test('a process under a sibling root that shares the prefix is not owned', () => {
  assert.equal(owns(`node run.js --data-root ${ROOT}-dryrun`, ROOT), false);
  assert.equal(owns(`"node.exe" ${ROOT}-dryrun\\site\\battle-server\\scripts\\showdown.js`, ROOT), false);
});

test('detached tasks of sibling data roots never share a name prefix', () => {
  const ours = taskPrefix(ROOT);
  assert.match(ours, /^DraftLeagueDemoSeason-[0-9a-f]{8}-$/);
  assert.equal(taskPrefix(`${ROOT}\\`), ours);
  assert.equal(taskPrefix(ROOT.toUpperCase()), ours);
  assert.notEqual(taskPrefix(`${ROOT}-dryrun`), ours);
  assert.equal(`${taskPrefix(`${ROOT}-dryrun`)}abcd1234`.startsWith(ours), false);
});

test('the pick channel comes from the Discord block', () => {
  assert.equal(pickChannel({ Discord: { PickChannelId: CHANNEL } }), CHANNEL);
});

test('a config with no pick channel has none instead of failing', () => {
  assert.equal(pickChannel({ Discord: {} }), 'none');
  assert.equal(pickChannel({ User: {} }), 'none');
});
