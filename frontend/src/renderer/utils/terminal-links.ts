import type { Terminal } from '@xterm/xterm';
import type { TerminalLinkActivation } from '../state/types';
import { hasPrimaryMod } from './platform';

export function resolveTerminalLinkActivation(value: unknown): TerminalLinkActivation {
  if (value === undefined || value === 'click') return 'click';
  if (value === 'modifier' || value === 'disabled') return value;
  console.error('Invalid terminal link activation setting.');
  return 'disabled';
}

export function configureTerminalLinks(
  term: Terminal,
  open: (uri: string) => void = uri => {
    void window.terminalAPI.openWebLink(uri).catch(error => console.error('Failed to open terminal web link.', error));
  },
  getActivation: () => unknown = () => undefined,
): (uri: string, event: Pick<MouseEvent, 'ctrlKey' | 'metaKey'>) => void {
  let lastOpen: { uri: string; time: number } | undefined;
  const openLink = (uri: string, event: Pick<MouseEvent, 'ctrlKey' | 'metaKey'>) => {
    const activation = resolveTerminalLinkActivation(getActivation());
    if (activation === 'disabled' || (activation === 'modifier' && !hasPrimaryMod(event))) return;
    let url: URL;
    try {
      url = new URL(uri);
    } catch {
      console.error('Invalid terminal web link.');
      return;
    }
    if (url.protocol !== 'http:' && url.protocol !== 'https:') {
      console.error('Invalid terminal web link.');
      return;
    }
    const now = Date.now();
    if (lastOpen?.uri === uri && now - lastOpen.time < 500) return;
    lastOpen = { uri, time: now };
    open(uri);
  };

  // Keep xterm's OSC 8 provider for labels, but bypass its confirm/empty-window
  // default. Share activation with visible URLs to avoid duplicate opens.
  term.options.linkHandler = { activate: (event, uri) => openLink(uri, event) };
  return openLink;
}
