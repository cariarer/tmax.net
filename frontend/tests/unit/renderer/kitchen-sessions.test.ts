import { beforeAll, beforeEach, expect, test, vi } from 'vitest';
import type { AppConfig, TerminalInstance } from '../../../src/renderer/state/types';

const getCopilotSession = vi.fn(async () => ({ workspace: { cwd: '/project' } }));
const saveSession = vi.fn(async (_value: unknown) => {});
vi.stubGlobal('window', { terminalAPI: { diagLog: vi.fn(), getCopilotSession, saveSession, loadSession: async () => null } });
vi.stubGlobal('document', { hasFocus: () => true });

let useTerminalStore: typeof import('../../../src/renderer/state/terminal-store').useTerminalStore;

const pane: TerminalInstance = {
  id: 'pane-1',
  title: 'Shell',
  customTitle: false,
  shellProfileId: 'shell',
  cwd: '/project',
  mode: 'tiled',
  pid: 123,
  lastProcess: '',
  startupCommand: '',
};

const kitchen = {
  id: 'session-1',
  provider: 'copilot' as const,
  status: 'thinking' as const,
  cwd: '/project',
  branch: '',
  repository: '',
  summary: 'Kitchen',
  messageCount: 0,
  toolCallCount: 0,
  lastActivityTime: Date.now(),
  kitchen: true,
};

beforeAll(async () => {
  ({ useTerminalStore } = await import('../../../src/renderer/state/terminal-store'));
});

beforeEach(() => {
  useTerminalStore.setState({
    terminals: new Map([['pane-1', { ...pane }]]),
    focusedTerminalId: 'pane-1',
    copilotSessions: [],
    copilotSearchQuery: '',
    copilotSearching: false,
    claudeCodeSessions: [],
    sessionNameOverrides: {},
    sessionLifecycleOverrides: {},
    sessionPinned: {},
    toastNotifications: [],
    transcriptOpen: false,
    transcriptSessionId: null,
  });
  getCopilotSession.mockClear();
  saveSession.mockClear();
});

test('a reported kitchen session does not claim an unrelated pane in the same directory', () => {
  useTerminalStore.getState().addCopilotSession(kitchen);

  expect(useTerminalStore.getState().terminals.get('pane-1')?.aiSessionId).toBeUndefined();
});

test('opening an external kitchen session explains that it cannot be resumed here', async () => {
  useTerminalStore.setState({ copilotSessions: [kitchen] });

  await useTerminalStore.getState().openCopilotSession(kitchen.id);

  expect(getCopilotSession).not.toHaveBeenCalled();
  expect(useTerminalStore.getState().toastNotifications[0]?.message).toContain('Kitchen');
});

test('a live kitchen is not automatically archived due to its age or lack of prompts', () => {
  useTerminalStore.setState({
    copilotSessions: [{ ...kitchen, lastActivityTime: Date.now() - 40 * 24 * 60 * 60 * 1000 }],
  });

  useTerminalStore.getState().autoArchiveStaleSessions();

  expect(useTerminalStore.getState().sessionLifecycleOverrides).toEqual({});
});

test.each([
  ['load', () => useTerminalStore.getState().loadCopilotSessions()],
  ['load more', () => useTerminalStore.getState().loadMoreSessions(25)],
  ['load all', () => useTerminalStore.getState().loadAllSessions()],
  ['clear search', () => useTerminalStore.getState().searchCopilotSessions('')],
])('%s preserves session events received while the response is pending', async (_label, load) => {
  const removed = { ...kitchen, id: 'removed' };
  const old = { ...kitchen, id: 'changed', summary: 'Old name' };
  const updated = { ...old, summary: 'New name', status: 'waitingForUser' as const };
  let resolve!: (value: { sessions: typeof kitchen[]; totalEligible: number }) => void;
  const response = new Promise<{ sessions: typeof kitchen[]; totalEligible: number }>(r => { resolve = r; });
  Object.assign(window.terminalAPI, {
    listCopilotSessions: () => response,
    listClaudeCodeSessions: async () => ({ sessions: [], totalEligible: 0 }),
    searchCopilotSessions: async () => (await response).sessions,
  });
  useTerminalStore.setState({ copilotSessions: [removed, old] });

  const loading = load();
  useTerminalStore.getState().removeCopilotSession(removed.id);
  useTerminalStore.getState().updateCopilotSession(updated);
  useTerminalStore.getState().addCopilotSession(kitchen);
  resolve({ sessions: [removed, old], totalEligible: 2 });
  await loading;

  expect(useTerminalStore.getState().copilotSessions).toEqual(
    expect.arrayContaining([updated, kitchen]),
  );
  expect(useTerminalStore.getState().copilotSessions.some(session => session.id === removed.id)).toBe(false);
});

test('a session event that does not match an in-flight search is not added to the results', async () => {
  let resolve!: (value: typeof kitchen[]) => void;
  const response = new Promise<typeof kitchen[]>(r => { resolve = r; });
  Object.assign(window.terminalAPI, { searchCopilotSessions: () => response });

  const loading = useTerminalStore.getState().searchCopilotSessions('Kitchen');
  useTerminalStore.getState().addCopilotSession({ ...kitchen, id: 'unrelated', summary: 'Other' });
  resolve([kitchen]);
  await loading;

  expect(useTerminalStore.getState().copilotSessions.map(session => session.id)).toEqual([kitchen.id]);
});

test('session events refresh search membership through the backend', async () => {
  vi.useFakeTimers();
  try {
    const matching = { ...kitchen, id: 'matching' };
    const search = vi.fn()
      .mockResolvedValueOnce([kitchen])
      .mockResolvedValueOnce([kitchen, matching])
      .mockResolvedValueOnce([matching]);
    Object.assign(window.terminalAPI, { searchCopilotSessions: search });
    await useTerminalStore.getState().searchCopilotSessions('Kitchen');

    useTerminalStore.getState().addCopilotSession({ ...kitchen, id: 'unrelated', summary: 'Other' });
    useTerminalStore.getState().addCopilotSession(matching);
    expect(useTerminalStore.getState().copilotSessions.map(session => session.id)).toEqual([kitchen.id]);
    await vi.advanceTimersByTimeAsync(500);

    expect(search).toHaveBeenCalledTimes(2);
    expect(useTerminalStore.getState().copilotSessions.map(session => session.id)).toEqual([kitchen.id, matching.id]);
    useTerminalStore.getState().updateCopilotSession({ ...kitchen, summary: 'Other' });
    await vi.advanceTimersByTimeAsync(500);
    expect(useTerminalStore.getState().copilotSessions.map(session => session.id)).toEqual([matching.id]);
  } finally {
    vi.useRealTimers();
  }
});

test('events during a slow search wait for its response before refreshing', async () => {
  vi.useFakeTimers();
  try {
    let resolve!: (value: typeof kitchen[]) => void;
    const response = new Promise<typeof kitchen[]>(r => { resolve = r; });
    const search = vi.fn().mockReturnValueOnce(response).mockResolvedValueOnce([kitchen]);
    Object.assign(window.terminalAPI, { searchCopilotSessions: search });
    const loading = useTerminalStore.getState().searchCopilotSessions('Kitchen');
    useTerminalStore.getState().addCopilotSession({ ...kitchen, id: 'new' });

    await vi.advanceTimersByTimeAsync(500);
    expect(search).toHaveBeenCalledTimes(1);
    resolve([kitchen]);
    await loading;
    await vi.advanceTimersByTimeAsync(500);
    expect(search).toHaveBeenCalledTimes(2);
  } finally {
    vi.useRealTimers();
  }
});

test('a late response does not replace results for a newer search', async () => {
  let resolve!: (value: typeof kitchen[]) => void;
  const first = new Promise<typeof kitchen[]>(r => { resolve = r; });
  const newer = { ...kitchen, id: 'newer' };
  const search = vi.fn().mockReturnValueOnce(first).mockResolvedValueOnce([newer]);
  Object.assign(window.terminalAPI, { searchCopilotSessions: search });

  const oldSearch = useTerminalStore.getState().searchCopilotSessions('old');
  await useTerminalStore.getState().searchCopilotSessions('new');
  resolve([kitchen]);
  await oldSearch;

  expect(useTerminalStore.getState().copilotSessions).toEqual([newer]);
});

test('a late unfiltered load does not replace active search results', async () => {
  let resolve!: (value: { sessions: typeof kitchen[]; totalEligible: number }) => void;
  const response = new Promise<{ sessions: typeof kitchen[]; totalEligible: number }>(r => { resolve = r; });
  Object.assign(window.terminalAPI, {
    listCopilotSessions: () => response,
    searchCopilotSessions: async () => [kitchen],
  });

  const loading = useTerminalStore.getState().loadCopilotSessions();
  await useTerminalStore.getState().searchCopilotSessions('Kitchen');
  resolve({ sessions: [{ ...kitchen, id: 'unrelated' }], totalEligible: 1 });
  await loading;

  expect(useTerminalStore.getState().copilotSessions).toEqual([kitchen]);
});

test('a search keeps updates and removals while results are pending', async () => {
  let resolve!: (value: typeof kitchen[]) => void;
  const response = new Promise<typeof kitchen[]>(r => { resolve = r; });
  Object.assign(window.terminalAPI, { searchCopilotSessions: () => response });
  const removed = { ...kitchen, id: 'removed' };
  const updated = { ...kitchen, status: 'waitingForUser' as const };

  const loading = useTerminalStore.getState().searchCopilotSessions('Kitchen');
  useTerminalStore.getState().updateCopilotSession(updated);
  useTerminalStore.getState().removeCopilotSession(removed.id);
  resolve([kitchen, removed]);
  await loading;

  expect(useTerminalStore.getState().copilotSessions).toEqual([updated]);
});

test('a reported kitchen does not open a file-based transcript', () => {
  useTerminalStore.setState({ copilotSessions: [kitchen] });

  useTerminalStore.getState().openTranscriptForSession(kitchen.id);

  expect(useTerminalStore.getState().transcriptOpen).toBe(false);
  expect(useTerminalStore.getState().toastNotifications[0]?.message).toContain('Kitchen');
});

test('saving a pane linked to a kitchen does not create a Copilot resume command', async () => {
  vi.useFakeTimers();
  try {
    await useTerminalStore.getState().restoreSession();
    useTerminalStore.setState({
      config: { defaultShellId: 'shell', shells: [] } as AppConfig,
      terminals: new Map([['pane-1', { ...pane, aiSessionId: kitchen.id }]]),
      layout: { tilingRoot: { kind: 'leaf', terminalId: 'pane-1' }, floatingPanels: [] },
      copilotSessions: [kitchen],
    });

    await useTerminalStore.getState().saveSession();
    await vi.advanceTimersByTimeAsync(350);

    const saved = saveSession.mock.calls[0][0] as { tree: { terminal: { startupCommand: string; aiSessionId?: string } } };
    expect(saved.tree.terminal.startupCommand).toBe('');
    expect(saved.tree.terminal.aiSessionId).toBeUndefined();
  } finally {
    vi.useRealTimers();
  }
});

test('a claimed kitchen request opens and confirms one strict terminal without a saved startup command', async () => {
  let onRequest: (id: string) => unknown = () => {};
  const createPty = vi.fn(async (options: { id: string }) => ({ id: options.id, pid: 456 }));
  const complete = vi.fn(async () => true);
  Object.assign(window.terminalAPI, {
    onKitchenOpenTerminal: (callback: (id: string) => void) => { onRequest = callback; return () => {}; },
    claimKitchenTerminal: async () => ({ cwd: '/requested', paneId: 'kitchen-pane', claimToken: 'claim' }),
    completeKitchenTerminal: complete,
    createPty,
  });
  useTerminalStore.setState({
    config: { defaultShellId: 'shell', shells: [{ id: 'shell', name: 'Shell', path: '/bin/sh', args: [] }] } as AppConfig,
    layout: { tilingRoot: { kind: 'leaf', terminalId: 'pane-1' }, floatingPanels: [] },
  });
  const { subscribeToKitchenTerminalRequests } = await import('../../../src/renderer/utils/kitchen-terminal-listener');
  const unsubscribe = subscribeToKitchenTerminalRequests();

  const processing = onRequest('request-1');
  await new Promise(resolve => setTimeout(resolve, 0));
  expect(complete).not.toHaveBeenCalled();
  const { notifyTerminalReady } = await import('../../../src/renderer/terminal-registry');
  notifyTerminalReady('kitchen-pane');
  await processing;

  expect(createPty).toHaveBeenCalledOnce();
  expect(createPty).toHaveBeenCalledWith(expect.objectContaining({
    id: 'kitchen-pane', cwd: '/requested', requireCwd: true,
  }));
  expect(complete).toHaveBeenCalledWith('request-1', 'claim', undefined);
  expect(useTerminalStore.getState().terminals.get('kitchen-pane')?.startupCommand).toBe('');
  unsubscribe();
});

test('a failed kitchen terminal creation is reported instead of confirmed as opened', async () => {
  let onRequest: (id: string) => unknown = () => {};
  const complete = vi.fn(async () => true);
  Object.assign(window.terminalAPI, {
    onKitchenOpenTerminal: (callback: (id: string) => void) => { onRequest = callback; return () => {}; },
    claimKitchenTerminal: async () => ({ cwd: '/missing', paneId: 'kitchen-pane', claimToken: 'claim' }),
    completeKitchenTerminal: complete,
    createPty: async () => { throw new Error('Working directory no longer exists'); },
  });
  useTerminalStore.setState({
    config: { defaultShellId: 'shell', shells: [{ id: 'shell', name: 'Shell', path: '/bin/sh', args: [] }] } as AppConfig,
  });
  const { subscribeToKitchenTerminalRequests } = await import('../../../src/renderer/utils/kitchen-terminal-listener');
  const unsubscribe = subscribeToKitchenTerminalRequests();

  await onRequest('request-2');

  expect(complete).toHaveBeenCalledWith('request-2', 'claim', 'Working directory no longer exists');
  expect(useTerminalStore.getState().terminals.has('kitchen-pane')).toBe(false);
  unsubscribe();
});

test('a kitchen start does not require a default shell profile', async () => {
  let onRequest: (id: string) => unknown = () => {};
  const complete = vi.fn(async () => true);
  Object.assign(window.terminalAPI, {
    onKitchenOpenTerminal: (callback: (id: string) => void) => { onRequest = callback; return () => {}; },
    claimKitchenTerminal: async () => ({
      cwd: '/requested', paneId: 'kitchen-no-default', claimToken: 'claim', kitchenStart: true,
    }),
    completeKitchenTerminal: complete,
    createPty: async (options: { id: string }) => ({ id: options.id, pid: 456 }),
  });
  useTerminalStore.setState({
    config: { defaultShellId: 'missing', shells: [] } as AppConfig,
    layout: { tilingRoot: { kind: 'leaf', terminalId: 'pane-1' }, floatingPanels: [] },
  });
  const { subscribeToKitchenTerminalRequests } = await import('../../../src/renderer/utils/kitchen-terminal-listener');
  const unsubscribe = subscribeToKitchenTerminalRequests();

  const processing = onRequest('request-no-default');
  await new Promise(resolve => setTimeout(resolve, 0));
  const { notifyTerminalReady } = await import('../../../src/renderer/terminal-registry');
  notifyTerminalReady('kitchen-no-default');
  await processing;

  expect(complete).toHaveBeenCalledWith('request-no-default', 'claim', undefined);
  expect(useTerminalStore.getState().terminals.has('kitchen-no-default')).toBe(true);
  unsubscribe();
});
