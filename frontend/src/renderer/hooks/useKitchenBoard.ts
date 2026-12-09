import { useEffect, useState } from 'react';
import { toKitchenBoard, type KitchenBoard } from '../../shared/kitchen-board';

/** Windows paths compare case-insensitively; everywhere else they do not. */
export function pathsCaseInsensitive(): boolean {
  return typeof window !== 'undefined' && (window as { platformInfo?: { platform?: string } }).platformInfo?.platform === 'win32';
}

/** The backend polls kpass only while it keeps being asked; asking again renews its lease (which lapses after ~20 s). */
const RENEW_MS = 10_000;

/**
 * Küchenpass board while `active` (the Sessions tab is visible). Returns null until a board arrives, and stays null
 * when the backend cannot answer, so callers render exactly what they did before the Küchenpass existed.
 */
export function useKitchenBoard(active: boolean): KitchenBoard | null {
  const [board, setBoard] = useState<KitchenBoard | null>(null);

  useEffect(() => {
    const api = window.kitchenAPI;
    if (!active || !api?.watchKitchenBoard) return;

    let cancelled = false;
    const apply = (raw: unknown) => { if (!cancelled) setBoard(toKitchenBoard(raw)); };
    const renew = () => { api.watchKitchenBoard().then(apply, () => apply(null)); };

    renew();
    const timer = setInterval(renew, RENEW_MS);
    const unsubscribe = api.onKitchenBoardUpdated?.(apply);
    return () => {
      cancelled = true;
      clearInterval(timer);
      unsubscribe?.();
    };
  }, [active]);

  return board;
}
