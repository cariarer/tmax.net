import type { TerminalAPI, PlatformInfo } from './terminal-api';
import type { KitchenAPI } from './kitchen-api';

declare global {
  interface Window {
    terminalAPI: TerminalAPI;
    kitchenAPI?: KitchenAPI;
    platformInfo: PlatformInfo;
  }
}
