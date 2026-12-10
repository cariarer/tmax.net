import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { beforeAll, expect, test, vi } from 'vitest';

vi.stubGlobal('window', { terminalAPI: {} });
vi.stubGlobal('document', { hasFocus: () => true });

vi.mock('../../../src/renderer/state/terminal-store', async (importOriginal) => {
  const original = await importOriginal<typeof import('../../../src/renderer/state/terminal-store')>();
  const store = original.useTerminalStore;
  const hook = Object.assign(
    (selector: (state: ReturnType<typeof store.getState>) => unknown) => selector(store.getState()),
    store,
  );
  return { ...original, useTerminalStore: hook };
});

let useTerminalStore: typeof import('../../../src/renderer/state/terminal-store').useTerminalStore;
let CopilotPanel: typeof import('../../../src/renderer/components/CopilotPanel').default;

beforeAll(async () => {
  ({ useTerminalStore } = await import('../../../src/renderer/state/terminal-store'));
  ({ default: CopilotPanel } = await import('../../../src/renderer/components/CopilotPanel'));
}, 30_000);

test('AI Sessions shows a live kitchen without prompts and preserves its reported status', () => {
  useTerminalStore.setState({
    showCopilotPanel: true,
    copilotSessions: [{
      id: 'kitchen-1', provider: 'copilot', kitchen: true, cwd: '/project', branch: '', repository: '',
      summary: 'calm-kitchen', status: 'thinking', messageCount: 0, toolCallCount: 0,
      lastActivityTime: Date.now() - 60_000,
    }],
    claudeCodeSessions: [],
    terminals: new Map(),
    sessionNameOverrides: {},
    sessionLifecycleOverrides: {},
    sessionPinned: {},
  });

  const html = renderToStaticMarkup(React.createElement(CopilotPanel));

  expect(html).toContain('calm-kitchen');
  expect(html).toContain('Thinking');
  expect(html).toContain('Kitchen');
});

test('an idle kitchen remains active with its name and goal despite an old completed override', () => {
  useTerminalStore.setState({
    showCopilotPanel: true,
    copilotSessions: [{
      id: 'kitchen-idle', provider: 'copilot', kitchen: true, kitchenLive: true,
      cwd: '/project', branch: '', repository: '', summary: 'calm-kitchen',
      goal: 'Build release', status: 'idle', messageCount: 0, toolCallCount: 0,
      lastActivityTime: Date.now(),
    }],
    claudeCodeSessions: [], terminals: new Map(), sessionNameOverrides: {},
    sessionLifecycleOverrides: { 'kitchen-idle': 'completed' }, sessionPinned: {},
  });

  const html = renderToStaticMarkup(React.createElement(CopilotPanel));
  expect(html).toContain('calm-kitchen');
  expect(html).toContain('Goal: Build release');
  expect(html).toContain('Idle');
  expect(html).toContain('Active (1)');
  expect(html).not.toContain('Mark as completed');
});

test('an ended kitchen is counted as completed rather than active', () => {
  useTerminalStore.setState({
    showCopilotPanel: true,
    copilotSessions: [{
      id: 'kitchen-ended', provider: 'copilot', kitchen: true, kitchenLive: false,
      cwd: '/project', branch: '', repository: '', summary: 'finished-kitchen',
      status: 'idle', messageCount: 0, toolCallCount: 0, lastActivityTime: Date.now(),
    }],
    claudeCodeSessions: [], terminals: new Map(), sessionNameOverrides: {},
    sessionLifecycleOverrides: {}, sessionPinned: {},
  });

  const html = renderToStaticMarkup(React.createElement(CopilotPanel));
  expect(html).toContain('Completed (1)');
  expect(html).not.toContain('finished-kitchen');
});

test.each([
  ['C:\\repos\\tmax.net', 'C:\\worktrees\\session-context', 'session-context'],
  ['/Users/dev/repos/tmax.net', '/Users/dev/worktrees/session-context/', 'session-context'],
  ['/home/dev/repos/tmax.net', '/home/dev/worktrees/session-context', 'session-context'],
])('a kitchen card shows its worktree and branch without replacing its name (%s)', (cwd, worktree, label) => {
  useTerminalStore.setState({
    showCopilotPanel: true,
    copilotSessions: [{
      id: 'kitchen-context', provider: 'copilot', kitchen: true, kitchenLive: true,
      cwd, kitchenWorktreePath: worktree, branch: 'feature/session-context', repository: '',
      summary: 'calm-kitchen', status: 'idle', messageCount: 0, toolCallCount: 0,
      lastActivityTime: Date.now(),
    }],
    claudeCodeSessions: [], terminals: new Map(), sessionNameOverrides: {},
    sessionLifecycleOverrides: {}, sessionPinned: {},
  });

  const html = renderToStaticMarkup(React.createElement(CopilotPanel));

  expect(html).toContain('class="ai-session-name" title="calm-kitchen"');
  expect(html).toContain(`Worktree: ${label}`);
  expect(html).toContain(`<button type="button" class="ai-session-cwd ai-session-worktree-link" title="Show in Worktrees panel: ${worktree}">`);
  expect(html).toContain('Branch: feature/session-context');
});

test('a legacy kitchen uses its working directory and explicitly marks an unavailable branch', () => {
  useTerminalStore.setState({
    showCopilotPanel: true,
    copilotSessions: [{
      id: 'kitchen-legacy', provider: 'copilot', kitchen: true, cwd: '/home/dev/project',
      branch: '', repository: '', summary: 'calm-kitchen', status: 'idle',
      messageCount: 0, toolCallCount: 0, lastActivityTime: Date.now(),
    }],
    claudeCodeSessions: [], terminals: new Map(), sessionNameOverrides: {},
    sessionLifecycleOverrides: {}, sessionPinned: {},
  });

  const html = renderToStaticMarkup(React.createElement(CopilotPanel));

  expect(html).toContain('Worktree: project');
  expect(html).toContain('title="Show in Worktrees panel: /home/dev/project"');
  expect(html).toContain('Branch: unknown');
});

test('kitchen worktrees with the same folder name remain distinguishable', () => {
  useTerminalStore.setState({
    showCopilotPanel: true,
    copilotSessions: ['one', 'two'].map(name => ({
      id: `kitchen-${name}`, provider: 'copilot', kitchen: true, cwd: 'C:\\repos\\kitchen',
      kitchenWorktreePath: `C:\\worktrees\\${name}\\project`, branch: `feature/${name}`,
      repository: '', summary: `kitchen-${name}`, status: 'idle',
      messageCount: 0, toolCallCount: 0, lastActivityTime: Date.now(),
    })),
    claudeCodeSessions: [], terminals: new Map(), sessionNameOverrides: {},
    sessionLifecycleOverrides: {}, sessionPinned: {},
  });

  const html = renderToStaticMarkup(React.createElement(CopilotPanel));

  expect(html).toContain('Worktree: one\\project');
  expect(html).toContain('Worktree: two\\project');
  expect(html).toContain('Branch: feature/one');
  expect(html).toContain('Branch: feature/two');
});

test('an ordinary session keeps its working directory and shows its recorded branch', () => {
  useTerminalStore.setState({
    showCopilotPanel: true,
    copilotSessions: [{
      id: 'copilot-context', provider: 'copilot', cwd: '/home/dev/project', branch: 'main',
      repository: '', summary: 'Ordinary session', status: 'idle',
      messageCount: 1, toolCallCount: 0, lastActivityTime: Date.now(),
    }],
    claudeCodeSessions: [], terminals: new Map(), sessionNameOverrides: {},
    sessionLifecycleOverrides: {}, sessionPinned: {},
  });

  const html = renderToStaticMarkup(React.createElement(CopilotPanel));

  expect(html).toContain('class="ai-session-cwd" title="/home/dev/project">project</div>');
  expect(html).toContain('Branch: main');
  expect(html).not.toContain('Worktree:');
});
