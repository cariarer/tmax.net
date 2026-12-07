import { beforeAll, beforeEach, expect, test, vi } from 'vitest';
import type { AppConfig, LayoutNode, TerminalInstance } from '../../../src/renderer/state/types';
import type { CopilotSessionSummary, KitchenResume } from '../../../src/shared/copilot-types';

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
  window.terminalAPI.loadSession = async () => null;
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

test.each(['copilot', 'claude-code'] as const)(
  'finds an unloaded %s session when showing it from a pane',
  async (provider) => {
    const session = { ...kitchen, provider, kitchen: false };
    const listCopilotSessions = vi.fn(async () => ({ sessions: provider === 'copilot' ? [session] : [], totalEligible: 1 }));
    const listClaudeCodeSessions = vi.fn(async () => ({ sessions: provider === 'claude-code' ? [session] : [], totalEligible: 1 }));
    Object.assign(window.terminalAPI, { listCopilotSessions, listClaudeCodeSessions });
    useTerminalStore.setState({ terminals: new Map([['pane-1', { ...pane, aiSessionId: session.id }]]) });

    await useTerminalStore.getState().showAiSessionsForPane('pane-1');

    const state = useTerminalStore.getState();
    expect(state.showCopilotPanel).toBe(true);
    expect(provider === 'copilot' ? state.copilotSessions : state.claudeCodeSessions).toContainEqual(session);
    expect(listCopilotSessions).toHaveBeenCalledOnce();
    expect(listClaudeCodeSessions).toHaveBeenCalledOnce();
  },
);

test('does not reload an already visible linked session', async () => {
  const listCopilotSessions = vi.fn();
  const listClaudeCodeSessions = vi.fn();
  Object.assign(window.terminalAPI, { listCopilotSessions, listClaudeCodeSessions });
  useTerminalStore.setState({
    terminals: new Map([['pane-1', { ...pane, aiSessionId: kitchen.id }]]),
    copilotSessions: [kitchen],
  });

  await useTerminalStore.getState().showAiSessionsForPane('pane-1');

  expect(listCopilotSessions).not.toHaveBeenCalled();
  expect(listClaudeCodeSessions).not.toHaveBeenCalled();
});

test('ignores a session lookup after the pane is relinked', async () => {
  let resolve!: (value: { sessions: typeof kitchen[]; totalEligible: number }) => void;
  const response = new Promise<{ sessions: typeof kitchen[]; totalEligible: number }>(r => { resolve = r; });
  Object.assign(window.terminalAPI, {
    listCopilotSessions: () => response,
    listClaudeCodeSessions: async () => ({ sessions: [], totalEligible: 0 }),
  });
  useTerminalStore.setState({ terminals: new Map([['pane-1', { ...pane, aiSessionId: kitchen.id }]]) });

  const loading = useTerminalStore.getState().showAiSessionsForPane('pane-1');
  useTerminalStore.setState({ terminals: new Map([['pane-1', { ...pane, aiSessionId: 'other' }]]) });
  resolve({ sessions: [kitchen], totalEligible: 1 });
  await loading;

  expect(useTerminalStore.getState().copilotSessions).toEqual([]);
});

test.each(['copilot', 'claude-code'] as const)('does not reintroduce a %s session removed during lookup', async (provider) => {
  let resolve!: (value: { sessions: CopilotSessionSummary[]; totalEligible: number }) => void;
  const response = new Promise<{ sessions: CopilotSessionSummary[]; totalEligible: number }>(r => { resolve = r; });
  const warning = vi.spyOn(console, 'warn').mockImplementation(() => {});
  try {
    Object.assign(window.terminalAPI, {
      listCopilotSessions: () => provider === 'copilot' ? response : Promise.resolve({ sessions: [], totalEligible: 0 }),
      listClaudeCodeSessions: () => provider === 'claude-code' ? response : Promise.resolve({ sessions: [], totalEligible: 0 }),
    });
    useTerminalStore.setState({ terminals: new Map([['pane-1', { ...pane, aiSessionId: kitchen.id }]]) });

    const loading = useTerminalStore.getState().showAiSessionsForPane('pane-1');
    if (provider === 'copilot') useTerminalStore.getState().removeCopilotSession(kitchen.id);
    else useTerminalStore.getState().removeClaudeCodeSession(kitchen.id);
    resolve({ sessions: [{ ...kitchen, provider }], totalEligible: 1 });
    await loading;

    expect(useTerminalStore.getState().copilotSessions).toEqual([]);
    expect(useTerminalStore.getState().claudeCodeSessions).toEqual([]);
  } finally {
    warning.mockRestore();
  }
});

test('restores legacy terminals with the required instance defaults', async () => {
  Object.assign(window.terminalAPI, {
    loadSession: async () => ({ terminals: [{ title: 'Saved', shellProfileId: 'shell', cwd: '/project' }] }),
    createPty: async (options: { id: string }) => ({ id: options.id, pid: 456 }),
  });
  useTerminalStore.setState({
    config: { defaultShellId: 'shell', shells: [{ id: 'shell', name: 'Shell', path: '/bin/sh', args: [] }] } as AppConfig,
    terminals: new Map(),
    layout: { tilingRoot: null, floatingPanels: [] },
  });

  expect(await useTerminalStore.getState().restoreSession()).toBe(true);
  expect([...useTerminalStore.getState().terminals.values()][0]).toMatchObject({
    title: 'Saved', customTitle: true, lastProcess: '', startupCommand: '',
  });
});

const exactKitchen = (index: number): CopilotSessionSummary => ({
  ...kitchen,
  id: `10000000-0000-4000-8000-${String(index).padStart(12, '0')}`,
  summary: `Kitchen ${index}`,
  kitchenLive: true,
  kitchenPaneId: `pane-${index}`,
  kitchenMode: index % 2 ? 'release' : 'dev',
  kitchenWorktreePath: '/project',
  status: 'idle',
});

test('six kitchens in one directory retain exact identities through save and restore', async () => {
  vi.useFakeTimers();
  try {
    await useTerminalStore.getState().restoreSession();
    const sessions = Array.from({ length: 6 }, (_, i) => exactKitchen(i + 1));
    const leaf = (index: number): LayoutNode => ({ kind: 'leaf', terminalId: `pane-${index}` });
    const tree: LayoutNode = { kind: 'split', id: 'split', direction: 'horizontal', splitRatio: 0.5,
      first: leaf(1), second: leaf(2) };
    const floating = (index: number) => ({ terminalId: `pane-${index}`, x: 10, y: 20, width: 600, height: 400, zIndex: 100 });
    const config = { defaultShellId: 'shell', shells: [{ id: 'shell', name: 'Shell', path: '/bin/sh', args: [] }] } as AppConfig;
    useTerminalStore.setState({
      config,
      terminals: new Map(sessions.map((session, i) => [session.kitchenPaneId!, {
        ...pane, id: session.kitchenPaneId!, title: `Custom ${i + 1}`, customTitle: true,
      }])),
      focusedTerminalId: 'pane-6',
      layout: { tilingRoot: tree, floatingPanels: [floating(3)] },
      workspaces: new Map([
        ['first', { id: 'first', name: 'First', layout: { tilingRoot: tree, floatingPanels: [floating(3)] } }],
        ['second', { id: 'second', name: 'Second', layout: { tilingRoot: {
          kind: 'split', id: 'other', direction: 'vertical', splitRatio: 0.5, first: leaf(4), second: leaf(5),
        }, floatingPanels: [floating(6)] } }],
      ]),
      activeWorkspaceId: 'first',
    });
    for (const session of sessions) useTerminalStore.getState().addCopilotSession(session);
    await useTerminalStore.getState().saveSession(true);
    const snapshot = saveSession.mock.calls[0][0];
    const createPty = vi.fn(async (options: { id: string; kitchenResume?: KitchenResume }) => ({ id: options.id, pid: 456 }));
    const writePty = vi.fn();
    Object.assign(window.terminalAPI, { loadSession: async () => snapshot, createPty, writePty });
    useTerminalStore.setState({ terminals: new Map(), copilotSessions: [] });

    expect(await useTerminalStore.getState().restoreSession()).toBe(true);
    expect(createPty).toHaveBeenCalledTimes(6);
    expect(createPty.mock.calls.map(([options]) => options.kitchenResume?.sessionId).sort())
      .toEqual(sessions.map(session => session.id).sort());
    for (const [options] of createPty.mock.calls) {
      const source = sessions.find(session => session.id === options.kitchenResume?.sessionId)!;
      expect(options.kitchenResume?.mode).toBe(source.kitchenMode);
      const restored = useTerminalStore.getState().terminals.get(options.id)!;
      expect(restored.aiSessionId).toBe(source.id);
      expect(restored.title).toBe(`Custom ${sessions.indexOf(source) + 1}`);
      expect(restored.startupCommand).toBe('');
      useTerminalStore.getState().updateCopilotSession({ ...source, kitchenPaneId: options.id });
      expect(useTerminalStore.getState().terminals.get(options.id)?.aiSessionId).toBe(source.id);
    }
    await vi.advanceTimersByTimeAsync(2000);
    expect(writePty).not.toHaveBeenCalled();
  } finally {
    vi.useRealTimers();
  }
});

test('initial session loading binds a live idle kitchen only to its reported pane', async () => {
  const session = exactKitchen(1);
  Object.assign(window.terminalAPI, { listCopilotSessions: async () => ({ sessions: [session], totalEligible: 1 }) });
  useTerminalStore.setState({
    terminals: new Map([['pane-1', { ...pane }], ['other', { ...pane, id: 'other' }]]),
    focusedTerminalId: 'other',
  });

  await useTerminalStore.getState().loadCopilotSessions();

  expect(useTerminalStore.getState().terminals.get('pane-1')?.aiSessionId).toBe(session.id);
  expect(useTerminalStore.getState().terminals.get('other')?.aiSessionId).toBeUndefined();
});

test('a pending kitchen resume is not stopped by old history or stolen by another session', () => {
  const session = exactKitchen(1);
  const resume: KitchenResume = { sessionId: session.id, mode: 'release', worktreePath: '/project' };
  useTerminalStore.setState({ terminals: new Map([['pane-1', { ...pane, aiSessionId: session.id, kitchenResume: resume }]]) });

  useTerminalStore.getState().updateCopilotSession({ ...session, kitchenLive: false });
  useTerminalStore.getState().addCopilotSession({ ...kitchen, id: 'other', kitchen: false });

  expect(useTerminalStore.getState().terminals.get('pane-1')).toMatchObject({ aiSessionId: session.id, kitchenResume: resume });
  expect(useTerminalStore.getState().terminals.get('pane-1')?.kitchenLive).toBeUndefined();
});

test('a resumed kitchen UUID fallback does not replace its saved pane title', () => {
  const session = exactKitchen(1);
  useTerminalStore.setState({ terminals: new Map([['pane-1', { ...pane, title: 'My running kitchen' }]]) });

  useTerminalStore.getState().addCopilotSession({ ...session, summary: session.id });

  expect(useTerminalStore.getState().terminals.get('pane-1')?.title).toBe('My running kitchen');
});

test('an ended kitchen is not restarted on the next save', async () => {
  const session = exactKitchen(1);
  useTerminalStore.setState({ layout: { tilingRoot: { kind: 'leaf', terminalId: 'pane-1' }, floatingPanels: [] } });
  useTerminalStore.getState().addCopilotSession(session);
  useTerminalStore.getState().updateCopilotSession({ ...session, kitchenLive: false });

  await useTerminalStore.getState().saveSession(true);

  const snapshot = saveSession.mock.calls[0][0] as { tree: { terminal: { kitchenResume?: KitchenResume; startupCommand: string } } };
  expect(snapshot.tree.terminal.kitchenResume).toBeUndefined();
  expect(snapshot.tree.terminal.startupCommand).toBe('');
});

test('a failed exact resume reports the error and opens only a shell, never another AI session', async () => {
  vi.useFakeTimers();
  try {
    const session = exactKitchen(1);
    const resume: KitchenResume = { sessionId: session.id, mode: 'release', worktreePath: '/project' };
    const createPty = vi.fn()
      .mockRejectedValueOnce(new Error('Session not present'))
      .mockResolvedValueOnce({ id: 'restored', pid: 456 });
    const writePty = vi.fn();
    Object.assign(window.terminalAPI, { createPty, writePty, loadSession: async () => ({
      tree: { kind: 'leaf', terminal: { ...pane, title: 'My Kitchen', kitchenResume: resume, startupCommand: 'copilot --continue' } },
    }) });
    useTerminalStore.setState({
      config: { defaultShellId: 'shell', shells: [{ id: 'shell', name: 'Shell', path: '/bin/sh', args: [] }] } as AppConfig,
    });

    expect(await useTerminalStore.getState().restoreSession()).toBe(true);
    await vi.advanceTimersByTimeAsync(2000);

    expect(createPty.mock.calls[0][0].kitchenResume).toEqual(resume);
    expect(createPty.mock.calls[1][0].kitchenResume).toBeUndefined();
    expect(writePty).not.toHaveBeenCalled();
    expect(useTerminalStore.getState().toastNotifications[0]?.message).toContain('Session not present');
    expect([...useTerminalStore.getState().terminals.values()][0]).toMatchObject({
      title: 'My Kitchen', aiSessionId: session.id, kitchenLive: false, startupCommand: '',
    });
  } finally {
    vi.useRealTimers();
  }
});
