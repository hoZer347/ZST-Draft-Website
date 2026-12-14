'use strict';

const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { test } = require('node:test');

const START_SCRIPT = path.join(__dirname, '..', 'Start.ps1');
const ROOT = 'C:\\Data\\DraftLeague\\demo-season';
const CHANNEL = '200000000000000002';
const GUILD = '500000000000000001';
const GUILD_NAME = 'Draft League Test';
const REFRESH_FUNCTIONS = ['Copy-Tree', 'Update-BattleServer'];
const REFRESH_VARIABLES = ['CpuFraction', 'RobocopyFailure', 'KeptBattleServerPaths', 'KeptBattleServerFiles'];
const KEPT = {
  'node_modules/ws/index.js': 'installed',
  'client/play.pokemonshowdown.com/js/oldclient/storage.js': 'patched client',
  'logs/battle.log': 'log',
  '.report-secret': 'secret',
  'data/tiers.json': '{"live":true}',
  'data/bans.json': '{"live":true}',
};

function runFunction(name, call, env, variables = []) {
  return runFunctions([name], call, env, variables);
}

function runFunctions(names, call, env, variables = []) {
  const script = [
    '$ErrorActionPreference = "Stop"',
    'Set-StrictMode -Version Latest',
    '$ast = [System.Management.Automation.Language.Parser]::ParseFile($env:START_SCRIPT, [ref]$null, [ref]$null)',
    `foreach ($variable in @(${variables.map((v) => `'${v}'`).join(', ')})) { $assignment = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq "\`$$variable" }, $false); Invoke-Expression $assignment.Extent.Text }`,
    `foreach ($name in @(${names.map((n) => `'${n}'`).join(', ')})) { $function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name }, $true); Invoke-Expression $function.Extent.Text }`,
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

function runWithSettings(call, config) {
  const script = [
    '$ast = [System.Management.Automation.Language.Parser]::ParseFile($env:START_SCRIPT, [ref]$null, [ref]$null)',
    `$setting = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-DiscordSetting' }, $true)`,
    'Invoke-Expression $setting.Extent.Text',
    call,
  ].join('; ');
  return runFunction('Get-TestGuildEnvironment', script, { CONFIG: JSON.stringify(config) });
}

function pickChannel(config) {
  const call = "$channel = Get-DiscordSetting ($env:CONFIG | ConvertFrom-Json) 'PickChannelId'; if ($null -eq $channel) { 'none' } else { $channel }";
  return runFunction('Get-DiscordSetting', call, { CONFIG: JSON.stringify(config) });
}

function testGuildEnvironment(config) {
  const call = '$found = Get-TestGuildEnvironment ($env:CONFIG | ConvertFrom-Json); ConvertTo-Json -Compress ([pscustomobject]$found)';
  return JSON.parse(runWithSettings(call, config));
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

test('the test guild id and name reach the server together', () => {
  assert.deepEqual(testGuildEnvironment({ Discord: { GuildId: GUILD, GuildName: GUILD_NAME } }), {
    Discord__TestGuild__Id: GUILD,
    Discord__TestGuild__Name: GUILD_NAME,
  });
});

test('a test guild without both its id and name is never passed, so the clear stays off', () => {
  assert.deepEqual(testGuildEnvironment({ Discord: { GuildId: GUILD } }), {});
  assert.deepEqual(testGuildEnvironment({ Discord: { GuildName: GUILD_NAME } }), {});
  assert.deepEqual(testGuildEnvironment({ User: {} }), {});
});

function writeFiles(root, files) {
  for (const [file, text] of Object.entries(files)) {
    fs.mkdirSync(path.dirname(path.join(root, file)), { recursive: true });
    fs.writeFileSync(path.join(root, file), text);
  }
}

function readIfThere(file) {
  return fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : null;
}

test('a start refreshes the staged battle-server code from the repo and keeps its runtime state', (t) => {
  const scratch = fs.mkdtempSync(path.join(os.tmpdir(), 'demo-refresh-'));
  t.after(() => fs.rmSync(scratch, { recursive: true, force: true }));
  const repo = path.join(scratch, 'repo');
  const site = path.join(scratch, 'site');
  writeFiles(path.join(repo, 'battle-server'), { 'scripts/serve-client.js': 'fixed', 'lib/new-patch.js': 'new' });
  writeFiles(path.join(site, 'battle-server'), { 'scripts/serve-client.js': 'stale', 'lib/dropped.js': 'gone upstream', ...KEPT });

  const call = '$RepoRoot = $env:REPO; $SiteDir = $env:SITE; Update-BattleServer';
  runFunctions(REFRESH_FUNCTIONS, call, { REPO: repo, SITE: site }, REFRESH_VARIABLES);

  const staged = (file) => readIfThere(path.join(site, 'battle-server', file));
  assert.equal(staged('scripts/serve-client.js'), 'fixed');
  assert.equal(staged('lib/new-patch.js'), 'new');
  assert.equal(staged('lib/dropped.js'), null);
  for (const [file, text] of Object.entries(KEPT))
    assert.equal(staged(file), text, `${file} should survive the refresh`);
});

test('every start refreshes the staged web and battle-server code, not only -Restage', () => {
  const call = '$start = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq "Start-Stack" }, $true); $calls = @($start.FindAll({ param($node) $node -is [System.Management.Automation.Language.CommandAst] }, $true) | ForEach-Object { $_.GetCommandName() }); ($calls | Where-Object { $_ -in @("Update-Web", "Update-BattleServer", "Build-Server") } | Sort-Object -Unique) -join ","';
  assert.equal(runFunctions([], call, {}), 'Build-Server,Update-BattleServer,Update-Web');
});
