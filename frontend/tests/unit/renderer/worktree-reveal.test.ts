import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { beforeAll, beforeEach, expect, test, vi } from 'vitest';

const listWorktrees = vi.fn();
vi.stubGlobal('window', { terminalAPI: { listWorktrees }, platformInfo: { platform: 'linux' } });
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
let WorktreePanel: typeof import('../../../src/renderer/components/WorktreePanel').default;

beforeAll(async () => {
  ({ useTerminalStore } = await import('../../../src/renderer/state/terminal-store'));
  ({ default: WorktreePanel } = await import('../../../src/renderer/components/WorktreePanel'));
}, 30_000);

const repoRoot = '/home/dev/repo';
const feature = '/home/dev/worktrees/feature';

beforeEach(() => {
  listWorktrees.mockReset();
  listWorktrees.mockImplementation(async (dir: string) => (dir.startsWith('/home/dev/')
    ? {
      gitRoot: repoRoot, isExpanded: false, worktrees: [
        { path: repoRoot, head: 'a', branch: 'main', isWorktree: false },
        { path: feature, head: 'b', branch: 'feature/x', isWorktree: true },
      ],
    }
    : { gitRoot: '', isExpanded: false, worktrees: [] }));
  useTerminalStore.setState({
    showWorktreePanel: false, worktreeRepos: [{ gitRoot: repoRoot, isExpanded: false, worktrees: [] }],
    worktreeHighlight: null, favoriteDirs: [], recentDirs: [], toastNotifications: [],
  });
});

test('revealing a session worktree opens the panel, expands its repo and marks only that worktree', async () => {
  await useTerminalStore.getState().revealWorktree(feature);

  const state = useTerminalStore.getState();
  expect(listWorktrees).toHaveBeenCalledWith(feature);
  expect(state.showWorktreePanel).toBe(true);
  expect(state.worktreeHighlight).toMatchObject({ path: feature, worktreePath: feature });
  expect(state.worktreeRepos[0].isExpanded).toBe(true);

  const html = renderToStaticMarkup(React.createElement(WorktreePanel));
  expect(html).toContain(`class="wt-worktree-item highlighted" aria-current="true" title="${feature}"`);
  expect(html).toContain(`class="wt-worktree-item" title="${repoRoot}"`);
});

test('closing the worktree panel drops the mark', async () => {
  await useTerminalStore.getState().revealWorktree(feature);

  useTerminalStore.getState().toggleWorktreePanel();

  expect(useTerminalStore.getState().showWorktreePanel).toBe(false);
  expect(useTerminalStore.getState().worktreeHighlight).toBeNull();
});

test('a worktree outside every listed repo is reported instead of marked', async () => {
  await useTerminalStore.getState().revealWorktree('/elsewhere/project');

  const state = useTerminalStore.getState();
  expect(state.showWorktreePanel).toBe(true);
  expect(state.worktreeHighlight).toBeNull();
  expect(state.toastNotifications.map((t) => t.message)).toContain('Worktree not found: /elsewhere/project');
});
