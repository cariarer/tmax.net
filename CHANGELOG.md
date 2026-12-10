# Changelog

## 0.4.0 (2026-12-10)

- Show the Kitchen order and its progress on Kitchen session cards
- Show the worktree and branch on Kitchen session cards; ordinary sessions also show their recorded branch
- Click a Kitchen card's worktree to open the Worktrees panel with that worktree expanded and highlighted

## 0.2.0 (2026-11-28)

- Show running Gizmo's Kitchen sessions and their status in AI Sessions
- Add local MCP tools to open terminals and start Kitchen in a Git worktree
- Use the tmax icon and the window title "tmax.net"
- Fix a Windows startup crash when a restore event arrived before the native window handle was initialized

Kitchen session transcripts, history, and resume are not available yet.
Terminal opening requires shell working-directory and prompt reports (OSC 7 or 9;9 and OSC 133;A).

## 0.1.0 (2026-11-27)

First version of tmax.net, the .NET 10 + React port of tmax.

- Runs on Windows, macOS and Linux; builds with the .NET SDK and Node.js only (no Visual Studio, no node-gyp)
- Original tmax UI on a Photino window with an embedded, token-protected backend
- Terminals with shell integration, external pane titles (TMAX_TITLE_FILE), detached windows
- Git diff, worktrees, file explorer, Backlog.md board
- Copilot CLI and Claude Code session monitors with OS notifications
- Auto-update from GitHub releases via Velopack; no telemetry
