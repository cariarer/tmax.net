import { describe, expect, test } from 'vitest';
import {
  boardHint,
  currentOrderForCard,
  findOrdersForCard,
  formatProgress,
  matchesEnvFilter,
  normalizePath,
  pickCurrentOrder,
  statusTone,
  toKitchenBoard,
  type KitchenOrder,
} from '../../../src/shared/kitchen-board';

function order(partial: Partial<KitchenOrder> & { id: string }): KitchenOrder {
  return { copilotSessionIds: [], worktreePaths: [], steps: [], ...partial };
}

describe('findOrdersForCard', () => {
  const byId = order({ id: 'o-id', copilotSessionIds: ['s-1'], worktreePaths: ['C:\\wt\\other'] });
  const byPath = order({ id: 'o-path', worktreePaths: ['C:\\wt\\feature\\'] });

  test('matches the Copilot session id before looking at paths', () => {
    const found = findOrdersForCard([byPath, byId], { id: 's-1', cwd: 'C:\\wt\\feature' }, true);
    expect(found.map((o) => o.id)).toEqual(['o-id']);
  });

  test('falls back to the cwd when no order names the session', () => {
    const found = findOrdersForCard([byId, byPath], { id: 's-9', cwd: 'c:/WT/feature' }, true);
    expect(found.map((o) => o.id)).toEqual(['o-path']);
  });

  test('path comparison is case-sensitive outside Windows', () => {
    expect(findOrdersForCard([byPath], { id: 's-9', cwd: 'c:/WT/feature' }, false)).toEqual([]);
    expect(findOrdersForCard([order({ id: 'p', worktreePaths: ['/home/u/Wt'] })], { id: 's', cwd: '/home/u/Wt/' }, false)).toHaveLength(1);
  });

  test('a card without cwd never matches by path', () => {
    expect(findOrdersForCard([order({ id: 'e', worktreePaths: [''] })], { id: 's' }, true)).toEqual([]);
  });
});

describe('normalizePath', () => {
  test('unifies separators and drops trailing ones', () => {
    expect(normalizePath('C:\\a\\b\\\\', false)).toBe('C:/a/b');
    expect(normalizePath(undefined, true)).toBe('');
  });
});

describe('formatProgress', () => {
  const steps = [{ index: 1 }, { index: 2 }, { index: 3 }, { index: 4 }, { index: 5 }];

  test('shows active step number out of all steps with title and stored status', () => {
    const text = formatProgress(order({
      id: 'o', steps, progress: { completed: 2, total: 5 },
      activeStep: { index: 3, title: 'Umsetzen', status: 'needs-decision' },
    }));
    expect(text).toBe('3/5 ▶ Umsetzen · needs-decision');
  });

  test('derives the position from progress when the step carries no index', () => {
    const text = formatProgress(order({ id: 'o', steps, progress: { completed: 1, total: 5 }, activeStep: { title: 'Planen' } }));
    expect(text).toBe('2/5 ▶ Planen');
  });

  test('without an active step the order is shown as done', () => {
    expect(formatProgress(order({ id: 'o', steps, progress: { completed: 5, total: 5 } }))).toBe('5/5 ✓');
  });

  test('an order without steps has nothing to show', () => {
    expect(formatProgress(order({ id: 'o' }))).toBeNull();
  });
});

describe('statusTone', () => {
  test('highlights decisions and blockers, keeps the rest quiet', () => {
    expect(statusTone(order({ id: 'a', activeStep: { status: 'needs-decision' } }))).toBe('attention');
    expect(statusTone(order({ id: 'b', activeStep: { status: 'blocked' } }))).toBe('blocked');
    expect(statusTone(order({ id: 'c', status: 'failed' }))).toBe('blocked');
    expect(statusTone(order({ id: 'd', status: 'completed' }))).toBe('done');
    expect(statusTone(order({ id: 'e', activeStep: { status: 'active' } }))).toBe('normal');
  });
});

describe('pickCurrentOrder', () => {
  test('prefers unfinished orders, then the most recent update', () => {
    const done = order({ id: 'done', status: 'completed', updatedAt: '2026-05-01T10:00:00Z' });
    const old = order({ id: 'old', status: 'active', updatedAt: '2026-05-01T08:00:00Z' });
    const fresh = order({ id: 'fresh', status: 'active', updatedAt: '2026-05-01T09:00:00Z' });
    expect(pickCurrentOrder([done, old, fresh])?.id).toBe('fresh');
    expect(pickCurrentOrder([done])?.id).toBe('done');
    expect(pickCurrentOrder([])).toBeUndefined();
  });

  test('currentOrderForCard counts the further open orders of the card', () => {
    const orders = [
      order({ id: 'a', status: 'active', copilotSessionIds: ['s'], updatedAt: '2026-05-01T09:00:00Z' }),
      order({ id: 'b', status: 'blocked', copilotSessionIds: ['s'], updatedAt: '2026-05-01T08:00:00Z' }),
      order({ id: 'c', status: 'completed', copilotSessionIds: ['s'] }),
    ];
    const current = currentOrderForCard(orders, { id: 's' }, false);
    expect(current?.order.id).toBe('a');
    expect(current?.others).toBe(1);
    expect(currentOrderForCard(orders, { id: 'unknown' }, false)).toBeNull();
  });
});

describe('matchesEnvFilter', () => {
  const orders = [order({ id: 'o', environment: 'dev', copilotSessionIds: ['s-dev'] })];

  test('narrows Kitchen cards by the environment of their order', () => {
    expect(matchesEnvFilter('dev', { id: 's-dev', kitchen: true }, orders, false)).toBe(true);
    expect(matchesEnvFilter('release', { id: 's-dev', kitchen: true }, orders, false)).toBe(false);
  });

  test('uses the announced kitchen mode when no order matches', () => {
    expect(matchesEnvFilter('release', { id: 'x', kitchen: true, kitchenMode: 'release' }, orders, false)).toBe(true);
    expect(matchesEnvFilter('dev', { id: 'x', kitchen: true }, orders, false)).toBe(false);
  });

  test('never hides ordinary sessions', () => {
    expect(matchesEnvFilter('dev', { id: 'plain' }, orders, false)).toBe(true);
    expect(matchesEnvFilter('all', { id: 'x', kitchen: true }, orders, false)).toBe(true);
  });
});

describe('toKitchenBoard / boardHint', () => {
  test('tolerates missing lists and drops malformed orders', () => {
    const board = toKitchenBoard({ status: 'ok', orders: [{ id: 'o' }, { nope: true }, null] });
    expect(board?.orders).toEqual([{ id: 'o', copilotSessionIds: [], worktreePaths: [], steps: [] }]);
  });

  test('anything that is not a board means no kitchen', () => {
    expect(toKitchenBoard(null)).toBeNull();
    expect(toKitchenBoard('x')).toBeNull();
    expect(toKitchenBoard({ status: 'weird' })).toBeNull();
  });

  test('hints only when the board cannot be read', () => {
    expect(boardHint(toKitchenBoard({ status: 'ok', orders: [] }))).toBeUndefined();
    expect(boardHint(null)).toBeUndefined();
    expect(boardHint(toKitchenBoard({ status: 'unavailable', message: 'kpass not found' }))).toBe('Küchenpass board unavailable: kpass not found');
    expect(boardHint(toKitchenBoard({ status: 'incompatible' }))).toBe('Küchenpass board incompatible');
  });
});
