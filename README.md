# Lantern

A status light for every running Claude Code chat on Windows.

Lantern is a small always-on-top window and tray icon that lists all your open Claude Code chats with a coloured status, so you can see at a glance which chat is working, which one needs you and which one just finished. Click a chat to see its latest output without switching windows.

![Lantern showing four chats, one expanded](docs/screenshot.png)

## Overview

| Colour | Status | Meaning |
|---|---|---|
| 🔵 Blue (pulsing) | Waiting for you | Claude asked a question, wants plan approval or needs a permission |
| 🟢 Green | Just completed | The chat finished its turn. Turns red after 5 minutes |
| 🟠 Orange (pulsing) | Working | Claude is thinking or running tools |
| 🔴 Red | Idle | The chat is open but nothing is happening |

Chats are sorted with the ones that need you at the top.

- **One window for every chat:** CLI, VS Code and other Claude Code surfaces, across all projects.
- **Latest output inline:** click a chat to expand it (accordion style) and read its last reply, or the question it is waiting on.
- **Always visible:** stays on top, follows you across virtual desktops and sits above full-screen Remote Desktop sessions.
- **Tray icon:** the badge shows the most urgent status. Hover for counts per status.
- **Light:** a single ~40 KB exe with no runtime to install. It uses the .NET Framework that ships with Windows.

### How it works

Lantern reads two sources and merges them:

1. **Claude Code's own session registry** (`%USERPROFILE%\.claude\sessions\<pid>.json`), which lists every running chat with a busy or idle flag. This is why chats that were open before you installed Lantern still appear.
2. **Lantern's hooks.** `install.ps1` registers `Lantern.exe hook` for a few [Claude Code hook events](https://docs.claude.com/en/docs/claude-code/hooks). Each event writes a tiny status file to `%USERPROFILE%\.claude\lantern\sessions\`. This is what tells Lantern a chat is *waiting for you* or *just completed*, which the registry cannot.

| Hook event | Status |
|---|---|
| `UserPromptSubmit`, `PreToolUse`, `PostToolUse` | Working |
| `PreToolUse` for `AskUserQuestion` / `ExitPlanMode`, `Notification` (permission prompt) | Waiting for you |
| `Stop` | Just completed |
| `SessionStart` | Idle |
| `SessionEnd` | Removed from the list |

Titles come from the chat transcript: your own name for the chat if you renamed it, otherwise the title Claude generated. The expanded view shows the last assistant message from the transcript with markdown stripped.

Lantern only reads files on your machine. It makes no network calls.

## Requirements

- Windows 10 or 11
- .NET Framework 4.x (included with Windows)
- [Claude Code](https://docs.claude.com/en/docs/claude-code/overview)

## Installation

### From a release

1. Download `Lantern-vX.Y.Z.zip` from [Releases](https://github.com/akibeulah/Lantern/releases) and extract it.
2. In the extracted folder, run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```

### From source

```powershell
git clone https://github.com/akibeulah/Lantern.git
cd Lantern
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

No SDK is needed. `build.ps1` uses the C# compiler that ships with the .NET Framework.

### What the installer does

1. Builds (or copies) `Lantern.exe` to `%LOCALAPPDATA%\Lantern`.
2. Adds Lantern's hooks to your global Claude Code settings (`%USERPROFILE%\.claude\settings.json`). Your existing hooks are kept, and a backup is saved as `settings.json.lantern-backup`.
3. Adds a `Lantern` shortcut to your Startup folder so it starts when you sign in.
4. Starts Lantern.

Options: `-InstallDir <path>`, `-NoStartup`, `-NoLaunch`. Run it again at any time to upgrade.

## Running

After installing, Lantern is already running. Look for the lantern in the system tray.

| To | Do this |
|---|---|
| Show or hide the window | Left-click the tray icon |
| Hide the window | Click **×** in the window header (Lantern keeps running in the tray) |
| Move the window | Drag the header. The position is remembered |
| See a chat's latest output | Click the chat. Click again to collapse |
| Remove a stale entry | Right-click the chat, then **Dismiss** |
| Copy a chat's folder path | Right-click the chat, then **Copy folder path** |
| About, Help, quit | Right-click the tray icon, then **About**, **Help** or **Close** |

To start Lantern manually, run `%LOCALAPPDATA%\Lantern\Lantern.exe`. Starting it again while it is running just brings the window back.

### Configuration

| Environment variable | Effect |
|---|---|
| `CLAUDE_CONFIG_DIR` | Claude Code config folder, if you moved it (Lantern follows the same variable as Claude Code) |
| `LANTERN_HOME` | Where Lantern keeps its status files and window position. Default `%USERPROFILE%\.claude\lantern` |

## Uninstalling

```powershell
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
```

This stops Lantern, removes its hooks (and only its hooks) from your Claude Code settings, deletes the Startup shortcut, the program folder and the data folder. Add `-KeepData` to keep the data folder.

## Troubleshooting

| Symptom | Fix |
|---|---|
| A chat never turns blue or green | It was opened before Lantern was installed. It shows red or orange until its next prompt, then gets full statuses |
| A chat stays orange after I pressed Esc | Claude Code sends no hook on interrupt. Lantern corrects this from the session registry within a second or two. If it persists, right-click and **Dismiss** |
| No chats at all | Check that `%USERPROFILE%\.claude\settings.json` contains `Lantern.exe hook` entries (re-run `install.ps1`) and that `%USERPROFILE%\.claude\sessions` exists |
| Hook errors | See `%USERPROFILE%\.claude\lantern\hook-errors.log`. Hooks always exit 0, so Lantern never blocks or breaks a chat |
| Window is off screen | Delete `%USERPROFILE%\.claude\lantern\window.txt` and restart Lantern |

## Development

```powershell
./build.ps1                 # builds bin\Lantern.exe
./tests/run-tests.ps1       # hook state machine, title/output parsing, registry merge
./docs/make-screenshot.ps1  # re-renders docs/screenshot.png from demo data
```

The tests run against a throwaway `CLAUDE_CONFIG_DIR` and `LANTERN_HOME`, so they never touch your real settings or chats. `Lantern.exe dump` prints what the window would show as JSON, which is handy for debugging.

The whole app is one file, [`src/Lantern.cs`](src/Lantern.cs), written in C# 5 so it compiles with the in-box .NET Framework compiler.

## Contributing

Improvement requests and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) for how requests, reviews and the CI bot work.

## License

[MIT](LICENSE) © 2026 Beulah Akindele
