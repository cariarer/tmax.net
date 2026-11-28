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
