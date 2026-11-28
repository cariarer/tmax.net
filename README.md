# tmax.net

Port of [tmax](https://github.com/InbarR/tmax) by Inbar Rotem from Electron to **C# (.NET 10) + React**.
Runs on Windows, macOS and Linux. Building needs only the .NET SDK and Node.js — no Visual Studio, no node-gyp.

## Architecture

```
tmax (.NET, self-contained)
├─ Photino window (WebView2 / WKWebView / WebKitGTK)
│    └─ frontend (Vite build, served from wwwroot)
│         └─ backend.ts ── WebSocket 127.0.0.1:<random>/ws?token=… ──┐
└─ Kestrel (embedded)                                                 ▼
     ├─ RpcServer   invoke / send / event, channel names from tmax's ipc-channels.ts
     └─ Tmax.Core   PtyManager (Porta.Pty: ConPTY / forkpty), later Config, Watcher, Git, …
```

Security: the backend binds to loopback only, requires a per-launch random token (passed in the URL
fragment) and rejects WebSocket upgrades from foreign `Origin`s. An open terminal is code execution.

## Layout

| Path | Content |
|---|---|
| `src/Tmax.Core` | UI-independent services (PTY so far). Also the future home of what the MCP server will use. |
| `src/Tmax.App` | Entry point: Kestrel + RPC + Photino window. `Rpc/PendingChannels.cs` lists the channels whose service is not ported yet |
| `frontend/src/renderer`, `frontend/src/shared` | The original tmax React renderer, copied with minimal changes (marked `tmax.net:`) |
| `frontend/src/bridge` | `window.terminalAPI` on top of the WebSocket (same surface as the Electron preload), clipboard, context menu |
| `tests/Tmax.Core.Tests` | xUnit tests for the core services |

## Build & run

Requirements: .NET SDK 10 (see `global.json`), Node.js 20+.

```sh
dotnet build                       # also builds the frontend into wwwroot
dotnet run --project src/Tmax.App  # opens the window
dotnet test                        # core tests
cd frontend && npm test            # renderer unit tests (vitest)
cd frontend && npm run test:rpc    # end-to-end smoke test over the real WebSocket protocol
```

Frontend development with hot reload:

```sh
cd frontend && npm run dev                                   # Vite on :5995
TMAX_DEV_URL=http://localhost:5995 dotnet run --project src/Tmax.App -p:SkipFrontend=true
```

`--headless` starts only the backend and prints `TMAX_UI_URL=…`, which can be opened in a browser.

### Kitchen integration and MCP

Every running tmax.net instance exposes an MCP server on its own loopback port. Its connection file
is `<data directory>/mcp/<instance-id>.json` and contains an MCP client configuration under
`mcpServers.tmax`. The file is private to the current OS user (Windows ACL or Unix mode `0600`)
and contains a separate per-launch bearer token. Any process running as that user that can read the
file can use the tools, including opening terminals; do not copy the file or token into logs or share
them. The server also checks the request host and browser origin.

tmax.net sets `TMAX_MCP_CONFIG` to this **file path** in its panes. On Windows, WSL receives a
translated path through `WSLENV`. An external Kitchen can discover files in the data directory above.
Do not silently pick one if multiple instances are running: select the intended instance, and verify
it is still running and its endpoint responds. Normal shutdown removes its own file; a crash can leave
a stale one.

Live Kitchen sessions do not come from MCP. tmax.net polls the Kitchen live registry
`~/GizmosKitchen/live-sessions/<sessionId>.json` every two seconds (schema version 1, provider
`gizmos-kitchen`; contract in the Gizmo's Kitchen repository under `docs/integrations/tmax-net.md`).
An entry is shown only while its launcher process, and once set its CLI process, still runs with the
recorded start time; stale files left by a crash are ignored. Entries with invalid IDs, paths, names or
statuses are skipped. Live Kitchen sessions appear in AI Sessions, but their transcript and resume
actions are not inferred from a directory or another session. `TMAX_KITCHEN_LIVE_DIR` overrides the
registry folder (used by tests).

The MCP tools are:

- `open_terminal(cwd)` opens one terminal pane in a connected tmax.net window. `cwd` must be an
  existing absolute path on the host OS; relative paths and WSL-only paths are not accepted. A missing
  window, invalid directory or failed creation returns an error. The shell must report its initial
  working directory using OSC 7 or OSC 9;9 and its prompt using OSC 133;A; otherwise the request
  fails. Shell startup commands can change the directory, and the shell may change it again after
  confirmation. A failed or disconnected request can leave a terminal open: inspect the window
  before retrying.
- `kitchen_start(worktreePath, mode = "auto")` opens a PowerShell 7 terminal without shell profiles
  and runs the installed `~/GizmosKitchen/bin/kitchen.ps1` with an explicit, Git-validated worktree
  root and optional `dev` or `release` mode. It requires `pwsh` on an absolute `PATH` entry.
  `TMAX_KITCHEN_ROOT` can override the installation root with an absolute path. It returns
  `{ terminalId }` but does not verify that Kitchen started; the session appears once Kitchen writes
  its registry entry. The request is not replayed when restoring a layout.

Git commands use absolute `PATH` entries and exclude Git executables in the target directory or
the directory where tmax.net was started. When starting from the home directory or filesystem root,
standard system Git installations are still accepted; custom Git installations under the home
directory may require starting tmax.net from another directory.
Release builds: `dotnet publish src/Tmax.App -c Release -r <win-x64|osx-arm64|linux-x64> --self-contained`.
Do not enable Native AOT — on Windows it requires the MSVC linker (Visual Studio).

Linux needs `libwebkit2gtk-4.1` at runtime.

Data lives in `~/Library/Application Support/tmax.net` (macOS), `%APPDATA%\tmax.net` (Windows) or
`~/.config/tmax.net` (Linux); override with `TMAX_DATA_DIR`. `--no-restore` starts without the saved session.

### Differences to the Electron version

- Clipboard: the WebView can read the clipboard synchronously only inside a `paste` event.
  Ctrl/Cmd+V and the context menu use `terminalAPI.clipboardSnapshot()` (async) instead.
- The terminal context menu is HTML instead of a native menu.
- File delete uses `/usr/bin/trash` (macOS 15+) or Finder, `gio trash` on Linux, the Recycle Bin on Windows.
- Process tree on Windows uses a Toolhelp32 snapshot instead of `wmic`.
- `TMAX_PRINT_URL=1` prints the UI URL (with token) for test scripts; never set it in normal use.
- `npm run typecheck` reports 16 errors that already exist in the original renderer; the build does not run tsc (as in the original).

## Releases and updates

Push a tag `vX.Y.Z` (or run the *Release* workflow manually with a version). `.github/workflows/release.yml`
builds and tests on each platform, publishes self-contained apps for win-x64, win-arm64, osx-arm64,
osx-x64 and linux-x64, packs them with [Velopack](https://velopack.io) (one update channel per
platform, delta updates from the previous release) and uploads everything into a single GitHub
release, which is published after the last upload. Per platform you get a setup
(`tmax.net-<channel>-Setup.exe` / `.pkg` / `.AppImage`), a portable zip and the update packages.
The build bakes the repository URL into the app (`-p:TmaxUpdateRepo=…`), so installed copies update
themselves from this repo's releases. Dev builds never update. There is no telemetry. Installers are
not code-signed yet.

```sh
git tag v0.2.0 && git push origin v0.2.0
```

`.github/workflows/ci.yml` builds and runs all tests (xUnit, vitest, RPC smoke test) on Windows, macOS and Linux.

## Status

All IPC channels of the original are implemented (see `src/Tmax.App/Rpc/*Channels.cs`):
PTY (shell integration, `TMAX_TITLE_FILE`, process tree, batching), config, session, keybindings.json,
diagnostics log, git diff, worktrees, file explorer, Backlog board, detached terminal/backlog windows,
Copilot CLI and Claude Code session monitors (SQLite, WSL distros, OS notifications), Windows 11
backdrop materials, auto-update.

Known gaps:
- Clicking an OS notification does not focus tmax (Photino has no click callback).
- Installers are not code-signed: macOS Gatekeeper and Windows SmartScreen will warn on first start.
- Turning on a Windows backdrop material from "none" takes effect after a restart (WebView2 limitation).
- The native window was verified on macOS only; Windows/Linux are covered by CI builds and headless tests.

The MCP server exposes terminal opening and Kitchen startup; live Kitchen sessions are read from the
Kitchen registry and surfaced in AI Sessions.

## Credits and license

tmax.net is based on [tmax](https://github.com/InbarR/tmax) by Inbar Rotem and contributors, licensed
under MIT. The React UI (`frontend/src/renderer`, `frontend/src/shared`) is taken from tmax largely
unchanged; the backend was rewritten in C# following the original's behaviour.

tmax.net is licensed under the MIT License, see [LICENSE](LICENSE). Third-party components shipped
with the app and their licenses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
(regenerate with `node scripts/generate-third-party-notices.mjs` after dependency updates).
