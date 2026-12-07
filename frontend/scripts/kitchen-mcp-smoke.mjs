import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { execFileSync, spawn } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, unlinkSync, writeFileSync } from 'node:fs';
import { request as httpRequest } from 'node:http';
import { tmpdir } from 'node:os';
import { delimiter, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const exe = join(root, 'src', 'Tmax.App', 'bin', process.env.TMAX_SMOKE_CONFIG ?? 'Debug', 'net10.0', process.platform === 'win32' ? 'tmax.exe' : 'tmax');
const dataDir = mkdtempSync(join(tmpdir(), 'tmax-kitchen-test-'));
const windows = process.platform === 'win32';
const launchDir = join(dataDir, 'launch');
const launchBin = join(launchDir, 'bin');
const gitMarker = join(dataDir, 'unexpected-git');
mkdirSync(launchBin, { recursive: true });
if (!windows) {
  for (const dir of [launchDir, launchBin]) {
    const impostor = join(dir, 'git');
    writeFileSync(impostor, '#!/bin/sh\nprintf invoked > "$TMAX_SMOKE_GIT_MARKER"\nexit 1\n');
    chmodSync(impostor, 0o700);
  }
}
const repoDir = join(dataDir, "repo '&%!");
const fakeWorktree = join(dataDir, 'fake-worktree');
const linkedWorktree = join(dataDir, 'linked-worktree');
mkdirSync(repoDir);
execFileSync('git', ['init', '--quiet', repoDir], { stdio: 'ignore' });
execFileSync('git', ['-C', repoDir, '-c', 'user.name=Smoke test', '-c', 'user.email=smoke@example.invalid', 'commit', '--allow-empty', '-m', 'smoke'], { stdio: 'ignore' });
execFileSync('git', ['-C', repoDir, 'worktree', 'add', '--quiet', '-b', 'kitchen-smoke-worktree', linkedWorktree], { stdio: 'ignore' });
mkdirSync(join(fakeWorktree, '.git'), { recursive: true });
const launcher = join(dataDir, windows ? 'kitchen.cmd' : 'kitchen');
writeFileSync(launcher, windows
  ? '@echo off\r\necho wrong-kitchen-executed\r\n'
  : '#!/bin/sh\nprintf "wrong-kitchen-executed\\n"\n');
if (!windows) chmodSync(launcher, 0o700);
const worktreeLauncher = join(repoDir, windows ? 'kitchen.cmd' : 'kitchen');
writeFileSync(worktreeLauncher, windows
  ? '@echo off\r\necho wrong-kitchen-executed\r\n'
  : '#!/bin/sh\nprintf "wrong-kitchen-executed\\n"\n');
if (!windows) chmodSync(worktreeLauncher, 0o700);
const kitchenRoot = join(dataDir, "Kitchen space '&%");
mkdirSync(join(kitchenRoot, 'bin'), { recursive: true });
// Exercise output arriving in separate PTY events.
writeFileSync(join(kitchenRoot, 'bin', 'kitchen.ps1'),
  'Write-Output "kitchen-test-started"\nStart-Sleep -Milliseconds 500\nWrite-Output "launch-args=$($args.Count)|$($args[0])|$($args[1])"\n$actual = [string]$args[2]\n$expected = [string]$env:TMAX_SMOKE_EXPECTED_WORKTREE\n$differences = @()\nfor ($index = 0; $index -lt [Math]::Max($actual.Length, $expected.Length); $index++) {\n  $actualCode = if ($index -lt $actual.Length) { [int][char]$actual[$index] } else { -1 }\n  $expectedCode = if ($index -lt $expected.Length) { [int][char]$expected[$index] } else { -1 }\n  if ($actualCode -ne $expectedCode) { $differences += "$($index):$actualCode/$expectedCode" }\n}\nWrite-Output "worktree-lengths=$($actual.Length)|$($expected.Length)"\nWrite-Output "worktree-diff=$($differences -join \',\')"\nWrite-Output "worktree-match=$($actual -ceq $expected)"\nif ($args.Count -eq 5) { Write-Output "resume-id=$($args[4])" }\nWrite-Output "mcp-config=$env:TMAX_MCP_CONFIG"\nWrite-Output "pane=$env:TMAX_PANE_ID"\n');
const shell = windows ? process.env.ComSpec : '/bin/sh';
writeFileSync(join(dataDir, 'tmax-config.json'), JSON.stringify({
  defaultShellId: 'smoke',
  shells: [{ id: 'smoke', name: 'Test shell', path: shell,
    args: windows ? ['/d', '/q', '/k', `cd /d "${dataDir}"`] : ['-c', `cd '${dataDir}'; exec /bin/sh`] }],
}));
const liveDir = join(dataDir, 'live-sessions');
mkdirSync(liveDir);
const hostEnv = { ...process.env, TMAX_DATA_DIR: dataDir, TMAX_KITCHEN_LIVE_DIR: liveDir, TMAX_KITCHEN_ROOT: kitchenRoot,
  TMAX_SMOKE_EXPECTED_WORKTREE: repoDir, TMAX_SMOKE_GIT_MARKER: gitMarker, ENV: '', BASH_ENV: '' };
const pathKey = Object.keys(hostEnv).find(key => key.toLowerCase() === 'path') ?? 'PATH';
hostEnv[pathKey] = `${launchBin}${delimiter}${dataDir}${delimiter}${hostEnv[pathKey] ?? ''}`;
const host = spawn(exe, ['--headless'], {
  stdio: ['ignore', 'pipe', 'ignore'],
  cwd: launchDir,
  env: hostEnv,
});
let ws;
let ws2;

try {
  const uiUrl = await Promise.race([
    new Promise((resolve, reject) => {
      let output = '';
      host.once('error', reject);
      host.once('exit', () => reject(new Error('Backend exited before becoming ready')));
      host.stdout.on('data', chunk => {
        output += chunk;
        const match = output.match(/TMAX_UI_URL=(\S+)/);
        if (match) resolve(match[1]);
      });
    }),
    delay(15000, undefined, { ref: false }).then(() => { throw new Error('Backend startup timed out'); }),
  ]);

  const discoveryDir = join(dataDir, 'mcp');
  assert.ok(existsSync(discoveryDir), 'MCP connection directory must exist');
  const files = readdirSync(discoveryDir).filter(name => name.endsWith('.json'));
  assert.equal(files.length, 1, 'Each running instance must publish one connection file');
  const config = JSON.parse(readFileSync(join(discoveryDir, files[0]), 'utf8'));
  assert.ok(config.mcpServers?.tmax?.url, 'MCP connection must provide a URL');
  assert.ok(config.mcpServers.tmax.headers?.Authorization, 'MCP connection must provide separate authorization');
  console.log('PASS: MCP connection discovery');

  const { url, headers } = config.mcpServers.tmax;
  const webSocketToken = new URLSearchParams(new URL(uiUrl).hash.slice(1)).get('token');
  assert.notEqual(headers.Authorization, `Bearer ${webSocketToken}`, 'MCP and WebSocket credentials must differ');
  const request = (extraHeaders, payload = { jsonrpc: '2.0', id: 1, method: 'tools/list', params: {} }) => fetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream', ...headers, ...extraHeaders },
    body: JSON.stringify(payload),
  });
  const readMessage = async response => {
    const text = await response.text();
    const data = response.headers.get('content-type')?.includes('text/event-stream')
      ? text.match(/^data: (.+)$/m)?.[1]
      : text;
    return JSON.parse(data);
  };
  const callTool = async (name, args) => readMessage(await request({}, {
    jsonrpc: '2.0', id: 2, method: 'tools/call', params: { name, arguments: args },
  }));
  assert.equal((await request({ Authorization: 'Bearer invalid' })).status, 403, 'Wrong MCP token must be refused');
  assert.equal((await request({ Origin: 'https://untrusted.invalid' })).status, 403, 'Foreign browser origin must be refused');
  const foreignHost = await new Promise((resolve, reject) => {
    const req = httpRequest(url, { method: 'POST', headers: { ...headers, Host: 'untrusted.invalid' } }, res => {
      res.resume();
      resolve(res.statusCode);
    });
    req.on('error', reject);
    req.end();
  });
  assert.ok(foreignHost === 400 || foreignHost === 403, `Foreign Host must be refused (HTTP ${foreignHost})`);
  assert.equal((await request({ Authorization: `Bearer ${webSocketToken}` })).status, 403, 'WebSocket token must not authorize MCP');
  const response = await request({});
  assert.equal(response.status, 200, 'Valid MCP request must be accepted');
  const message = await readMessage(response);
  assert.ok(message.result?.tools?.some(tool => tool.name === 'kitchen_start'), 'MCP must expose the kitchen start');
  assert.ok(!message.result?.tools?.some(tool => tool.name === 'report_kitchen_session'), 'Sessions come from the kitchen registry, not MCP reports');
  assert.ok(message.result?.tools?.some(tool => tool.name === 'open_terminal'), 'MCP must expose terminal opening');
  console.log('PASS: MCP authorization and tool discovery');

  const noWindow = await callTool('open_terminal', { cwd: dataDir });
  assert.equal(noWindow.result?.isError, true, 'Opening a terminal without a window must fail');
  assert.match(JSON.stringify(noWindow.result), /no tmax window/i, 'The failure must explain that no window is connected');
  console.log('PASS: terminal opening requires a window');

  const fakeGitRoot = await callTool('kitchen_start', { worktreePath: fakeWorktree });
  assert.equal(fakeGitRoot.result?.isError, true, 'A .git directory without a repository must be rejected');
  assert.match(JSON.stringify(fakeGitRoot.result), /root of an existing git worktree/i, `Invalid Git roots must be identified: ${JSON.stringify(fakeGitRoot.result)}`);
  const linkedGitRoot = await callTool('kitchen_start', { worktreePath: linkedWorktree });
  assert.equal(linkedGitRoot.result?.isError, true, 'A linked worktree without a connected window must fail');
  assert.match(JSON.stringify(linkedGitRoot.result), /no tmax window/i, 'A linked worktree must pass Git-root validation');
  assert.ok(!existsSync(gitMarker), 'Git in the host launch directory or its PATH subdirectory must not be executed');
  console.log('PASS: kitchen start requires a real Git worktree root');

  const uiParams = new URLSearchParams(new URL(uiUrl).hash.slice(1));
  ws = new WebSocket(`ws://127.0.0.1:${uiParams.get('port')}/ws?token=${encodeURIComponent(webSocketToken)}`);
  await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
  const pending = new Map();
  const events = [];
  let nextId = 1;
  ws.onmessage = event => {
    const msg = JSON.parse(event.data);
    if (msg.type === 'event') events.push(msg);
    if (msg.type === 'reply') {
      const callback = pending.get(msg.id);
      pending.delete(msg.id);
      if (msg.error != null) callback.reject(new Error(msg.error));
      else callback.resolve(msg.result);
    }
  };
  const invoke = (channel, ...args) => new Promise((resolve, reject) => {
    const id = nextId++;
    pending.set(id, { resolve, reject });
    ws.send(JSON.stringify({ type: 'invoke', id, channel, args }));
  });
  const waitFor = async (predicate, timeout = 3000) => {
    const until = Date.now() + timeout;
    while (!predicate() && Date.now() < until) await delay(25);
    assert.ok(predicate(), 'Expected event was not received');
  };
  const killPty = async (paneId, previousExits = 0) => {
    const exited = () => events.filter(event => event.channel === 'pty:exit' && event.args[0] === paneId).length;
    const exitsBefore = exited();
    await invoke('pty:kill', paneId);
    if (exitsBefore > previousExits) return;
    await waitFor(() => exited() > exitsBefore, 10000);
  };

  const sessionId = `kitchen-test-${process.pid}`;
  const entryPath = join(liveDir, `${sessionId}.json`);
  const now = new Date().toISOString();
  writeFileSync(entryPath, JSON.stringify({
    schemaVersion: 1, provider: 'gizmos-kitchen', sessionId, name: 'test-kitchen', cwd: dataDir, worktreePath: null,
    environment: 'release', status: 'waitingForUser', startedAt: now, updatedAt: now,
    launcherProcessId: process.pid,
    launcherProcessStart: new Date(Date.now() - process.uptime() * 1000).toISOString(),
    cliProcessId: null, cliProcessStart: null,
  }));
  await waitFor(() => events.some(event => event.channel === 'copilot:sessionAdded' && event.args[0].id === sessionId), 8000);
  const list = await invoke('copilot:listSessions', 50);
  const session = list.sessions.find(item => item.id === sessionId);
  assert.equal(session?.kitchen, true, 'Registered kitchen session must be listed');
  assert.equal(session?.messageCount, 0, 'The registry must not invent prompt history');
  assert.equal(session?.status, 'waitingForUser', 'Registered status must be listed');
  console.log('PASS: kitchen registry reaches AI sessions');

  unlinkSync(entryPath);
  await waitFor(() => events.some(event => event.channel === 'copilot:sessionRemoved' && event.args[0] === sessionId), 8000);
  assert.ok(!(await invoke('copilot:listSessions', 50)).sessions.some(item => item.id === sessionId), 'Ended session must disappear');
  console.log('PASS: kitchen registry removal reaches AI sessions');

  const noWorktree = await callTool('kitchen_start', { worktreePath: dataDir });
  assert.equal(noWorktree.result?.isError, true, 'A directory above a repository must be rejected as a worktree root');
  const badMode = await callTool('kitchen_start', { worktreePath: repoDir, mode: 'yolo' });
  assert.equal(badMode.result?.isError, true, 'An unknown mode must be rejected');

  const invalidDirectory = await callTool('open_terminal', { cwd: join(dataDir, 'missing') });
  assert.equal(invalidDirectory.result?.isError, true, 'A nonexistent directory must be rejected');

  ws2 = new WebSocket(`ws://127.0.0.1:${uiParams.get('port')}/ws?token=${encodeURIComponent(webSocketToken)}`);
  await new Promise((resolve, reject) => { ws2.onopen = resolve; ws2.onerror = reject; });
  const pending2 = new Map();
  const events2 = [];
  let nextId2 = 1;
  ws2.onmessage = event => {
    const msg = JSON.parse(event.data);
    if (msg.type === 'event') events2.push(msg);
    if (msg.type === 'reply') {
      const callback = pending2.get(msg.id);
      pending2.delete(msg.id);
      if (msg.error != null) callback.reject(new Error(msg.error));
      else callback.resolve(msg.result);
    }
  };
  const invoke2 = (channel, ...args) => new Promise((resolve, reject) => {
    const id = nextId2++;
    pending2.set(id, { resolve, reject });
    ws2.send(JSON.stringify({ type: 'invoke', id, channel, args }));
  });

  const uncreated = callTool('open_terminal', { cwd: dataDir });
  await waitFor(() => events.some(event => event.channel === 'kitchen:openTerminal'));
  const uncreatedId = events.find(event => event.channel === 'kitchen:openTerminal').args[0];
  const uncreatedClaim = await invoke('kitchen:claimTerminal', uncreatedId);
  assert.equal(await invoke('kitchen:completeTerminal', uncreatedId, uncreatedClaim.claimToken), true);
  assert.equal((await uncreated).result?.isError, true, 'An acknowledgement without a terminal must not report success');

  const previousRequests = events.filter(event => event.channel === 'kitchen:openTerminal').length;
  const previousRequests2 = events2.filter(event => event.channel === 'kitchen:openTerminal').length;
  const opening = callTool('kitchen_start', { worktreePath: repoDir, mode: 'release' });
  await waitFor(() => events.filter(event => event.channel === 'kitchen:openTerminal').length > previousRequests);
  await waitFor(() => events2.filter(event => event.channel === 'kitchen:openTerminal').length > previousRequests2);
  const requestId = events.filter(event => event.channel === 'kitchen:openTerminal').at(-1).args[0];
  const claims = await Promise.all([
    invoke('kitchen:claimTerminal', requestId),
    invoke2('kitchen:claimTerminal', requestId),
  ]);
  assert.equal(claims.filter(Boolean).length, 1, 'Only one window may claim a terminal request');
  const claim = claims.find(Boolean);
  const winner = claims[0] ? invoke : invoke2;
  const createOptions = {
    id: claim.paneId, shellPath: '', cwd: claim.cwd, requireCwd: true, cols: 80, rows: 24,
  };
  const attempts = await Promise.allSettled([
    winner('pty:create', createOptions), winner('pty:create', createOptions),
  ]);
  assert.equal(attempts.filter(attempt => attempt.status === 'fulfilled').length, 1, 'Only one PTY may use a claimed kitchen request');
  const created = attempts.find(attempt => attempt.status === 'fulfilled').value;
  assert.ok(created.pid > 0, 'The claimed terminal must start');
  await delay(4000);
  await assert.rejects(winner('pty:write', claim.paneId, '\r'), /not ready/i);
  const winnerSocket = claims[0] ? ws : ws2;
  winnerSocket.send(JSON.stringify({ type: 'send', channel: 'pty:write', args: [claim.paneId, '\r'] }));
  assert.ok(await winner('platform:getInfo'), 'Rejected keyboard input must not disconnect the window');
  await delay(2000);
  const earlyOutput = events.filter(event => event.channel === 'pty:data' && event.args[0] === claim.paneId)
    .map(event => event.args[1]).join('');
  assert.ok(!earlyOutput.includes('kitchen-test-started'), 'Early terminal input must not start the kitchen');
  assert.equal(await winner('kitchen:completeTerminal', requestId, claim.claimToken), true, 'The owning window must confirm the terminal');
  const opened = await opening;
  assert.ok(opened.result && !opened.result.isError, 'A confirmed terminal must be reported as opened');
  assert.match(JSON.stringify(opened.result), new RegExp(claim.paneId), 'The result must identify the opened pane');
  const terminalOutput = () => events
    .filter(event => event.channel === 'pty:data' && event.args[0] === claim.paneId)
    .map(event => event.args[1]).join('');
  await waitFor(() => terminalOutput().includes(`pane=${claim.paneId}`) || terminalOutput().includes('wrong-kitchen-executed'), 10000);
  assert.ok(!terminalOutput().includes('wrong-kitchen-executed'), 'A worktree launcher must never run');
  const actualLaunchArgs = terminalOutput().match(/launch-args=[^\r\n]*/)?.[0] ?? '<missing>';
  assert.ok(terminalOutput().includes('launch-args=3|release|-WorktreePath'),
    `The launcher must receive the selected mode and worktree separately; received ${actualLaunchArgs}`);
  const worktreeDiagnostics = terminalOutput().split(/\r?\n/)
    .filter(line => line.startsWith('worktree-lengths=') || line.startsWith('worktree-diff=')).join('; ') || '<missing>';
  assert.ok(terminalOutput().includes('worktree-match=True'),
    `The trusted launcher must receive the explicit worktree; ${worktreeDiagnostics}`);
  assert.ok(terminalOutput().includes(join(discoveryDir, files[0])), 'The shell must receive its own MCP connection file');
  await killPty(claim.paneId);
  console.log('PASS: exactly one window opens the terminal and requests the fixed kitchen launcher');

  const resumedPanes = [];
  for (let index = 0; index < 6; index++) {
    const id = randomUUID();
    const paneId = `resume-${index}`;
    const mode = index % 2 ? 'dev' : 'release';
    mkdirSync(join(kitchenRoot, 'user', 'copilot', 'session-state', id), { recursive: true });
    await invoke('pty:create', {
      id: paneId, shellPath: '', cwd: repoDir, cols: 80, rows: 24,
      kitchenResume: { sessionId: id, mode, worktreePath: repoDir },
    });
    const output = () => events.filter(event => event.channel === 'pty:data' && event.args[0] === paneId)
      .map(event => event.args[1]).join('');
    await waitFor(() => output().includes(`pane=${paneId}`), 15000);
    assert.ok(output().includes(`launch-args=5|${mode}|-WorktreePath`),
      'Each background pane must start with the exact kitchen mode and worktree argument');
    assert.ok(output().includes('worktree-match=True'), 'Each background pane must receive the explicit worktree');
    assert.ok(output().includes(`resume-id=${id}`),
      'Each background pane must start its exact kitchen session and mode without keyboard input');
    resumedPanes.push(paneId);
  }
  for (const paneId of resumedPanes) await killPty(paneId);
  await assert.rejects(invoke('pty:create', {
    id: 'missing-resume', cwd: repoDir,
    kitchenResume: { sessionId: randomUUID(), mode: 'release', worktreePath: repoDir },
  }), /not present/i);
  console.log('PASS: six kitchens resume exact sessions automatically; missing sessions are rejected');

  const failedCount = events.filter(event => event.channel === 'kitchen:openTerminal').length;
  const failed = callTool('kitchen_start', { worktreePath: repoDir });
  await waitFor(() => events.filter(event => event.channel === 'kitchen:openTerminal').length > failedCount);
  const failedId = events.filter(event => event.channel === 'kitchen:openTerminal').at(-1).args[0];
  const failedClaim = await invoke('kitchen:claimTerminal', failedId);
  await invoke('pty:create', { id: failedClaim.paneId, shellPath: '', cwd: failedClaim.cwd, requireCwd: true });
  assert.equal(await invoke('kitchen:completeTerminal', failedId, failedClaim.claimToken, 'Renderer not ready'), true);
  assert.equal((await failed).result?.isError, true, 'A renderer failure must not report a kitchen start');
  await waitFor(() => events.some(event => event.channel === 'pty:exit' && event.args[0] === failedClaim.paneId), 10000);
  await invoke('pty:write', failedClaim.paneId, '\r');
  assert.ok(!events.some(event => event.channel === 'pty:data' && event.args[0] === failedClaim.paneId &&
    event.args[1].includes('kitchen-test-started')), 'A failed request must not start later');
  console.log('PASS: a failed renderer request closes the waiting kitchen terminal');

  const expiredCount = events.filter(event => event.channel === 'kitchen:openTerminal').length;
  const expired = callTool('kitchen_start', { worktreePath: repoDir });
  await waitFor(() => events.filter(event => event.channel === 'kitchen:openTerminal').length > expiredCount);
  const expiredId = events.filter(event => event.channel === 'kitchen:openTerminal').at(-1).args[0];
  const expiredClaim = await invoke('kitchen:claimTerminal', expiredId);
  await invoke('pty:create', { id: expiredClaim.paneId, shellPath: '', cwd: expiredClaim.cwd, requireCwd: true });
  assert.equal((await expired).result?.isError, true, 'An unconfirmed kitchen request must time out');
  await waitFor(() => events.some(event => event.channel === 'pty:exit' && event.args[0] === expiredClaim.paneId), 10000);
  assert.ok(!events.some(event => event.channel === 'pty:data' && event.args[0] === expiredClaim.paneId &&
    event.args[1].includes('kitchen-test-started')), 'An unconfirmed kitchen must not start');
  const previousExits = events.filter(event => event.channel === 'pty:exit' && event.args[0] === expiredClaim.paneId).length;
  const late = await invoke('pty:create', { id: expiredClaim.paneId, shellPath: '', cwd: expiredClaim.cwd, requireCwd: true });
  assert.ok(late.pid > 0, 'A late ordinary terminal may still open');
  await invoke('pty:write', expiredClaim.paneId, '\r');
  await delay(500);
  assert.ok(!events.some(event => event.channel === 'pty:data' && event.args[0] === expiredClaim.paneId &&
    event.args[1].includes('kitchen-test-started')), 'A late terminal must not inherit the expired kitchen command');
  await killPty(expiredClaim.paneId, previousExits);
  console.log('PASS: an expired request cannot start a kitchen from a late terminal');

  const lastRequestCount = events2.filter(event => event.channel === 'kitchen:openTerminal').length;
  const unconfirmed = callTool('open_terminal', { cwd: dataDir });
  await waitFor(() => events2.filter(event => event.channel === 'kitchen:openTerminal').length > lastRequestCount);
  const unconfirmedId = events2.filter(event => event.channel === 'kitchen:openTerminal').at(-1).args[0];
  assert.ok(await invoke2('kitchen:claimTerminal', unconfirmedId));
  ws2.close();
  assert.ok(!await invoke('kitchen:claimTerminal', unconfirmedId), 'A claimed request must not be reassigned');
  const unknown = await unconfirmed;
  assert.equal(unknown.result?.isError, true, 'A lost confirmation must not report success');
  assert.match(JSON.stringify(unknown.result), /outcome is unknown/i, 'A lost confirmation must report an uncertain outcome');
  console.log('PASS: a disconnected claiming window leaves an explicitly unknown outcome');
} catch (error) {
  console.error(`FAIL: ${error.stack ?? error.message}`);
  process.exitCode = 1;
} finally {
  ws?.close();
  ws2?.close();
  host.kill();
  await Promise.race([new Promise(resolve => host.once('exit', resolve)), delay(3000, undefined, { ref: false })]);
  rmSync(dataDir, { recursive: true, force: true });
}
