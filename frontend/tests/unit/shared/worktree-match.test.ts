import { expect, test } from 'vitest';
import { findWorktreeForPath } from '../../../src/shared/worktree-match';
import type { RepoWorktrees } from '../../../src/shared/worktree-types';

function repo(gitRoot: string, paths: string[]): RepoWorktrees {
  return { gitRoot, isExpanded: false, worktrees: paths.map((path) => ({ path, head: 'abc', isWorktree: path !== gitRoot })) };
}

test.each([
  ['/home/dev/repo', '/home/dev/repo'],
  ['/home/dev/worktrees/feature/', '/home/dev/worktrees/feature'],
  ['/home/dev/worktrees/feature/src/app', '/home/dev/worktrees/feature'],
])('resolves %s to the deepest listed worktree', (target, expected) => {
  const repos = [repo('/home/dev/repo', ['/home/dev/repo', '/home/dev/worktrees/feature', '/home/dev/worktrees/feature-two'])];

  expect(findWorktreeForPath(repos, target, false)?.worktree.path).toBe(expected);
});

test('a worktree nested inside the main checkout wins over the checkout', () => {
  const repos = [repo('C:\\repos\\tmax', ['C:\\repos\\tmax', 'C:\\repos\\tmax\\.worktrees\\feature'])];

  expect(findWorktreeForPath(repos, 'C:\\repos\\tmax\\.worktrees\\feature', true)).toEqual({
    gitRoot: 'C:\\repos\\tmax',
    worktree: expect.objectContaining({ path: 'C:\\repos\\tmax\\.worktrees\\feature' }),
  });
});

test('Windows paths match independent of case and separator; other platforms stay case-sensitive', () => {
  const windows = [repo('C:\\Repos\\Tmax', ['C:\\Repos\\Tmax'])];
  const unix = [repo('/home/dev/Tmax', ['/home/dev/Tmax'])];

  expect(findWorktreeForPath(windows, 'c:/repos/tmax/', true)?.worktree.path).toBe('C:\\Repos\\Tmax');
  expect(findWorktreeForPath(unix, '/home/dev/tmax', false)).toBeUndefined();
});

test('a sibling path sharing a prefix or an empty path does not match', () => {
  const repos = [repo('/home/dev/repo', ['/home/dev/repo'])];

  expect(findWorktreeForPath(repos, '/home/dev/repo-other', false)).toBeUndefined();
  expect(findWorktreeForPath(repos, '', false)).toBeUndefined();
});
