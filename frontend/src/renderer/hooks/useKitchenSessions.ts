import { useCallback, useMemo, useState } from 'react';
import {
  boardHint,
  matchesEnvFilter,
  type KitchenCard,
  type KitchenEnvFilter,
  type KitchenOrder,
} from '../../shared/kitchen-board';
import { pathsCaseInsensitive, useKitchenBoard } from './useKitchenBoard';

export interface KitchenSessions {
  /** Orders of a readable board; null while there is no board or it cannot be read. */
  orders: KitchenOrder[] | null;
  /** Hint for an unavailable / incompatible kpass; undefined while the board is fine. */
  hint?: string;
  /** Whether any Kitchen session exists at all, regardless of the active filter. */
  hasKitchenSessions: boolean;
  filter: KitchenEnvFilter;
  setFilter: (filter: KitchenEnvFilter) => void;
  /** Applies the dev/release filter to the session list; ordinary sessions always stay. */
  narrow: <T extends KitchenCard>(sessions: T[]) => T[];
}

/** Everything the Sessions tab needs from the Küchenpass board; inert (no filter, no hint) without a readable board. */
export function useKitchenSessions(active: boolean, sessionLists: ReadonlyArray<readonly KitchenCard[]>): KitchenSessions {
  const board = useKitchenBoard(active);
  const [chosenFilter, setFilter] = useState<KitchenEnvFilter>('all');
  const orders = board?.status === 'ok' ? board.orders : null;
  const filter: KitchenEnvFilter = orders ? chosenFilter : 'all';
  const hasKitchenSessions = useMemo(() => sessionLists.some((list) => list.some((s) => s.kitchen)), sessionLists);

  const narrow = useCallback(<T extends KitchenCard>(sessions: T[]): T[] => {
    if (!orders || filter === 'all') return sessions;
    const caseInsensitive = pathsCaseInsensitive();
    return sessions.filter((s) => matchesEnvFilter(filter, s, orders, caseInsensitive));
  }, [orders, filter]);

  return { orders, hint: boardHint(board), hasKitchenSessions, filter, setFilter, narrow };
}
