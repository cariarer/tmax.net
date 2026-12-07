import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { expect, test, vi } from 'vitest';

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

test('AI Sessions shows a live kitchen without prompts and preserves its reported status', async () => {
  const { useTerminalStore } = await import('../../../src/renderer/state/terminal-store');
  const { default: CopilotPanel } = await import('../../../src/renderer/components/CopilotPanel');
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

test('an idle kitchen remains active with its name and goal despite an old completed override', async () => {
  const { useTerminalStore } = await import('../../../src/renderer/state/terminal-store');
  const { default: CopilotPanel } = await import('../../../src/renderer/components/CopilotPanel');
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

test('an ended kitchen is counted as completed rather than active', async () => {
  const { useTerminalStore } = await import('../../../src/renderer/state/terminal-store');
  const { default: CopilotPanel } = await import('../../../src/renderer/components/CopilotPanel');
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
