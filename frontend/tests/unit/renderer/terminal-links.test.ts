import { afterEach, describe, expect, test, vi } from 'vitest';
import { Terminal, type ILink, type ILinkProvider } from '@xterm/xterm';
import { WebLinksAddon } from '@xterm/addon-web-links';
import { Backend } from '../../../src/backend';
import { createTerminalAPI } from '../../../src/bridge/terminal-api';
import { configureTerminalLinks } from '../../../src/renderer/utils/terminal-links';

const platformInfo = vi.hoisted(() => {
  globalThis.self = globalThis;
  const info = { platform: 'win32' };
  vi.stubGlobal('window', { platformInfo: info });
  vi.stubGlobal('navigator', { platform: 'Win32' });
  return info;
});

type LinkActivation = 'click' | 'modifier' | 'disabled';
const mouseEvent = (ctrlKey = false, metaKey = false) => ({ ctrlKey, metaKey }) as MouseEvent;

const terminals: Terminal[] = [];
afterEach(() => {
  for (const terminal of terminals.splice(0)) terminal.dispose();
  vi.restoreAllMocks();
});

async function renderLinks(
  output: string,
  cols = 80,
  getActivation: () => unknown = () => undefined,
  includeWebLinksAddon = false,
) {
  const terminal = new Terminal({ allowProposedApi: true, cols });
  terminals.push(terminal);
  const open = vi.fn();
  const openLink = configureTerminalLinks(terminal, open, getActivation);
  if (includeWebLinksAddon) {
    terminal.loadAddon(new WebLinksAddon((event, uri) => openLink(uri, event)));
  }
  await new Promise<void>(resolve => terminal.write(output, resolve));

  // xterm exposes registration publicly, but not querying registered providers.
  const core = (terminal as unknown as {
    _core: { _linkProviderService: { linkProviders: ILinkProvider[] } };
  })._core;
  const links: ILink[] = [];
  for (let row = 1; row <= terminal.rows; row++) {
    for (const provider of core._linkProviderService.linkProviders) {
      provider.provideLinks(row, result => links.push(...(result ?? [])));
    }
  }
  return { terminal, links, open, openLink };
}

function oscLink(uri: string, label: string, terminator = '\x07') {
  return `\x1b]8;;${uri}${terminator}${label}\x1b]8;;${terminator}`;
}

describe('embedded terminal links', () => {
  test.each(['\x07', '\x1b\\'])('opens the OSC 8 target behind a work-item label (%j)', async terminator => {
    const uri = 'https://dev.azure.com/example/project/_workitems/edit/42';
    const { links, open } = await renderLinks(oscLink(uri, 'Work Item #42', terminator) + ' plain text');
    expect(links).toHaveLength(1);
    expect(links[0].range).toEqual({ start: { x: 1, y: 1 }, end: { x: 13, y: 1 } });
    links[0].activate(mouseEvent(), links[0].text);
    expect(open.mock.calls).toEqual([[uri]]);
  });

  test('keeps wrapped labels clickable and deduplicates one activation burst', async () => {
    const uri = 'https://example.com/42';
    const { links, open, openLink } = await renderLinks(oscLink(uri, 'Work Item #42'), 8);
    expect(links).toHaveLength(2);
    for (const link of links) link.activate(mouseEvent(), link.text);
    openLink(uri, mouseEvent());
    expect(open.mock.calls).toEqual([[uri]]);
  });

  test('uses each target and does not leak the previous OSC 8 target', async () => {
    const first = 'https://example.com/first';
    const second = 'https://example.com/second';
    const { links, open } = await renderLinks(oscLink(first, 'First') + ' plain ' + oscLink(second, 'Second'));
    expect(links).toHaveLength(2);
    links[0].activate(mouseEvent(), links[0].text);
    links[1].activate(mouseEvent(), links[1].text);
    expect(open.mock.calls).toEqual([[first], [second]]);
  });

  test.each(['javascript:alert(1)', 'file:///etc/passwd', 'not a URL'])('does not activate unsafe targets (%s)', async uri => {
    const { links, open } = await renderLinks(oscLink(uri, 'Unsafe'));
    expect(links).toHaveLength(0);
    expect(open).not.toHaveBeenCalled();
  });

  test.each(['javascript:alert(1)', 'file:///etc/passwd', 'not a URL'])('refuses unsafe direct activations (%s)', async uri => {
    const error = vi.spyOn(console, 'error').mockImplementation(() => {});
    const { open, openLink } = await renderLinks('');
    openLink(uri, mouseEvent());
    expect(open).not.toHaveBeenCalled();
    expect(error).toHaveBeenCalledWith('Invalid terminal web link.');
  });

  test('opens web links through the native OS bridge', () => {
    const openWebLink = vi.fn().mockResolvedValue(undefined);
    Object.assign(window, { terminalAPI: { openWebLink } });
    try {
      const terminal = new Terminal({ allowProposedApi: true });
      terminals.push(terminal);
      const openLink = configureTerminalLinks(terminal);
      openLink('https://example.com/42', mouseEvent());
      expect(openWebLink).toHaveBeenCalledWith('https://example.com/42');
    } finally {
      Reflect.deleteProperty(window, 'terminalAPI');
    }
  });

  test('marks browser openings as web-only without changing file openings', async () => {
    const backend = Object.create(Backend.prototype) as Backend;
    const invoke = vi.spyOn(backend, 'invoke').mockResolvedValue(undefined);
    const api = createTerminalAPI(backend, async () => null);
    await api.openWebLink('https://example.com/42');
    await api.openPath('/tmp/example.txt');
    expect(invoke.mock.calls).toEqual([
      ['shell:openPath', 'https://example.com/42', true],
      ['shell:openPath', '/tmp/example.txt'],
    ]);
  });

  test('reports native browser launch failures', async () => {
    const error = vi.spyOn(console, 'error').mockImplementation(() => {});
    const failure = new Error('browser unavailable');
    Object.assign(window, { terminalAPI: { openWebLink: vi.fn().mockRejectedValue(failure) } });
    try {
      const terminal = new Terminal({ allowProposedApi: true });
      terminals.push(terminal);
      configureTerminalLinks(terminal)('https://example.com/42', mouseEvent());
      await Promise.resolve();
      expect(error).toHaveBeenCalledWith('Failed to open terminal web link.', failure);
    } finally {
      Reflect.deleteProperty(window, 'terminalAPI');
    }
  });

  test('allows a later intentional click on the same target', async () => {
    const uri = 'https://example.com/42';
    vi.spyOn(Date, 'now').mockReturnValue(1000);
    const { open, openLink } = await renderLinks('');
    openLink(uri, mouseEvent());
    vi.mocked(Date.now).mockReturnValue(1500);
    openLink(uri, mouseEvent());
    expect(open).toHaveBeenCalledTimes(2);
  });

  test('modifier mode requires Ctrl on Windows for both embedded and visible links', async () => {
    const uri = 'https://example.com/42';
    const visibleUri = 'https://example.com/visible';
    const { links, open, openLink } = await renderLinks(oscLink(uri, 'Work Item'), 80, () => 'modifier');
    links[0].activate(mouseEvent(), links[0].text);
    openLink(visibleUri, mouseEvent(false, true));
    expect(open).not.toHaveBeenCalled();

    links[0].activate(mouseEvent(true), links[0].text);
    openLink(visibleUri, mouseEvent(true));
    expect(open.mock.calls).toEqual([[uri], [visibleUri]]);
  });

  test('disabled mode blocks both kinds of links and changes take effect immediately', async () => {
    const uri = 'https://example.com/42';
    let activation: LinkActivation = 'disabled';
    const { links, open, openLink } = await renderLinks(oscLink(uri, 'Work Item'), 80, () => activation);
    links[0].activate(mouseEvent(), links[0].text);
    openLink(uri, mouseEvent(true));
    expect(open).not.toHaveBeenCalled();

    activation = 'click';
    links[0].activate(mouseEvent(), links[0].text);
    expect(open.mock.calls).toEqual([[uri]]);
  });

  test('visible links from WebLinksAddon follow the current activation mode', async () => {
    const uri = 'https://example.com/visible';
    let activation: LinkActivation = 'modifier';
    vi.spyOn(Date, 'now').mockReturnValue(1000);
    const { links, open } = await renderLinks(uri, 80, () => activation, true);
    expect(links).toHaveLength(1);
    links[0].activate(mouseEvent(), links[0].text);
    expect(open).not.toHaveBeenCalled();
    links[0].activate(mouseEvent(true), links[0].text);
    expect(open.mock.calls).toEqual([[uri]]);

    vi.mocked(Date.now).mockReturnValue(2000);
    activation = 'disabled';
    links[0].activate(mouseEvent(true), links[0].text);
    expect(open).toHaveBeenCalledTimes(1);
    activation = 'click';
    links[0].activate(mouseEvent(), links[0].text);
    expect(open).toHaveBeenCalledTimes(2);
  });

  test('an invalid stored mode does not silently enable links', async () => {
    const error = vi.spyOn(console, 'error').mockImplementation(() => {});
    const { links, open } = await renderLinks(
      oscLink('https://example.com/42', 'Work Item'),
      80,
      () => 'invalid',
    );
    links[0].activate(mouseEvent(), links[0].text);
    expect(open).not.toHaveBeenCalled();
    expect(error).toHaveBeenCalledWith('Invalid terminal link activation setting.');
  });

  test('modifier mode requires Command rather than Ctrl on macOS', async () => {
    platformInfo.platform = 'darwin';
    vi.resetModules();
    try {
      const { configureTerminalLinks: configureMacLinks } = await import('../../../src/renderer/utils/terminal-links');
      const terminal = new Terminal({ allowProposedApi: true });
      terminals.push(terminal);
      const open = vi.fn();
      const openLink = configureMacLinks(terminal, open, () => 'modifier');
      const uri = 'https://example.com/42';

      openLink(uri, mouseEvent(true));
      expect(open).not.toHaveBeenCalled();
      openLink(uri, mouseEvent(false, true));
      expect(open.mock.calls).toEqual([[uri]]);
    } finally {
      platformInfo.platform = 'win32';
      vi.resetModules();
    }
  });
});
