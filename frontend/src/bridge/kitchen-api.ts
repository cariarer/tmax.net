/** `window.kitchenAPI`: the Küchenpass board channel, kept apart from the general terminal API. */
import type { Backend } from '../backend';
import { IPC } from '../shared/ipc-channels';

export interface KitchenAPI {
  /** Asks the backend to keep polling kpass for a while and returns the latest (raw) snapshot result. */
  watchKitchenBoard(): Promise<unknown>;
  onKitchenBoardUpdated(cb: (board: unknown) => void): () => void;
}

export function createKitchenAPI(backend: Backend): KitchenAPI {
  return {
    watchKitchenBoard: () => backend.invoke(IPC.KITCHEN_BOARD_WATCH),
    onKitchenBoardUpdated: (cb) => backend.on(IPC.KITCHEN_BOARD_UPDATED, cb),
  };
}
