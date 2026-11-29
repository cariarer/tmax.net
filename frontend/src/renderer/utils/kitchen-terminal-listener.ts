import { useTerminalStore } from '../state/terminal-store';
import { waitForTerminalReady } from '../terminal-registry';

export function subscribeToKitchenTerminalRequests(): () => void {
  return window.terminalAPI.onKitchenOpenTerminal(async (requestId) => {
    try {
      const claim = await window.terminalAPI.claimKitchenTerminal(requestId);
      if (!claim) return;
      let error: string | undefined;
      const readiness = new AbortController();
      const ready = waitForTerminalReady(claim.paneId, readiness.signal);
      try {
        await useTerminalStore.getState().createTerminal(undefined, claim.cwd, {
          id: claim.paneId, requireCwd: true, kitchenStart: claim.kitchenStart,
        });
        if (!useTerminalStore.getState().terminals.has(claim.paneId)) throw new Error('No shell profile is available.');
        if (!await ready) throw new Error('The terminal did not become ready in this window.');
      } catch (reason) {
        error = reason instanceof Error ? reason.message : String(reason);
      } finally {
        readiness.abort();
      }
      if (!await window.terminalAPI.completeKitchenTerminal(requestId, claim.claimToken, error))
        throw new Error('The terminal request expired before it could be confirmed.');
      if (error) useTerminalStore.getState().addToast(`Kitchen terminal: ${error}`);
    } catch (reason) {
      const message = reason instanceof Error ? reason.message : String(reason);
      useTerminalStore.getState().addToast(`Kitchen terminal: ${message}`);
    }
  });
}
