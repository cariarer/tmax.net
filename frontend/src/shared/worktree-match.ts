import { normalizePath } from './kitchen-board';
import type { RepoWorktrees, WorktreeInfo } from './worktree-types';

export interface WorktreeMatch {
  gitRoot: string;
  worktree: WorktreeInfo;
}

/**
 * The listed worktree that contains `path`: an exact match or the deepest worktree the path lies inside, so a
 * session cwd in a subfolder still resolves to its worktree.
 */
export function findWorktreeForPath(
  repos: readonly RepoWorktrees[],
  path: string | undefined,
  caseInsensitive: boolean,
): WorktreeMatch | undefined {
  const target = normalizePath(path, caseInsensitive);
  if (!target) return undefined;
  let best: WorktreeMatch | undefined;
  let bestLength = -1;
  for (const repo of repos) {
    for (const worktree of repo.worktrees) {
      const candidate = normalizePath(worktree.path, caseInsensitive);
      if (!candidate || candidate.length <= bestLength) continue;
      if (target === candidate || target.startsWith(`${candidate}/`)) {
        best = { gitRoot: repo.gitRoot, worktree };
        bestLength = candidate.length;
      }
    }
  }
  return best;
}
