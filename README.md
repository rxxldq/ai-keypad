# AI Keypad

[中文说明](README.zh-CN.md)

![AI Keypad: usage, one chat expanded to show its progress, and the bottom controls](docs/images/panel-en.png)

[Try the interactive demo](https://rxxldq.club/ai-keypad/)

AI Keypad is a small floating panel for Windows. It shows what your AI apps (Claude, Codex and Nimbalyst) are doing and lets you open a chat, allow or deny a request, or start a new chat. It never takes the keyboard focus from the window you are typing in.

Optionally it also shows which AI is doing which part of a big task (a "roles" view). By default that view is off.

## What you need

- Windows 10 or 11, 64-bit.
- At least one of Claude, Codex or Nimbalyst installed and signed in.
- Nothing else. The package already contains what it needs to run; you do not install .NET.

## Download and open

1. Download `AiKeypad-1.2.0-win-x64.zip` from the [latest release](https://github.com/rxxldq/ai-keypad/releases/latest) of this project.
2. Right-click the zip, choose Extract All, and pick a folder you will keep, for example a folder in your Documents. Do not run it from inside the zip.
3. Open the extracted folder and double-click `AiKeypad.exe`.

The first start opens a short tutorial. You can open it again any time from the tray icon menu (Tutorial) or look at About.

### The "unknown publisher" warning

The program is not signed with a paid certificate, so Windows SmartScreen may say it protected your PC. This is expected for a small open-source tool. Choose More info, then Run anyway, if you downloaded the zip from the project's own release page above. You can compare the file with `SHA256SUMS.txt` published next to it.

## Screenshots

| | |
| --- | --- |
| ![Chat list with waiting, running, and completed chats](docs/images/shot-list-en.png)<br>See which chats are waiting, running, or finished. | ![Weekly report expanded to show its plan](docs/images/shot-progress-en.png)<br>Expand a chat to see its plan and progress. |
| ![Codex approval with four choices](docs/images/shot-approval-en.png)<br>Review the four choices for a pending Codex approval. | ![New chat menu with Claude, Codex, and Nimbalyst](docs/images/shot-newchat-en.png)<br>Choose an app to start a new chat. |
| ![Everyday use, page three of the tutorial](docs/images/shot-guide-en.png)<br>Find the controls you’ll use most on page three of the tutorial. | |

## First-time setup

The tutorial has four short pages. Closing it at any point means it will not open by itself again; open it again from Settings (the gear at the top right) or the tray menu.

1. Let's get you set up: tick the AI apps you use (Claude, Codex, Nimbalyst). Only the ones you tick appear in the keypad; an app you tick but have not installed shows up once it is installed. Nothing is saved until you press Continue.
2. Keep it within reach: a desktop icon, a taskbar icon, and opening at sign-in. These three switches take effect when you press Next. Settings switches take effect immediately. To keep the keypad pinned to the taskbar even when it is closed, right-click its taskbar icon and choose Pin to taskbar (Windows does not let a program do that for you).
3. Everyday use: spotting AI questions, opening chats, using the launcher, and starting a new chat.
4. If something looks off: a few small fixes, and a quiet link to the roles page.

If something is not working, Settings has a "Let AI set it up" row: it shows the exact text first, and only then opens a new chat in your AI app; you press Send yourself.

Using only one of the three apps is fine: the other two do not appear anywhere.

## Which apps work

| App | Status |
| --- | --- |
| Claude desktop | Chats, approvals and new chats |
| Claude Code CLI | Optional usage display for subscription accounts |
| Codex | Chats, approvals, new chats and usage |
| Nimbalyst (optional) | Shows chats. New chat opens a blank chat and the launcher copies text for you to paste |
| DeepSeek Harness, Microsoft Copilot | Recognized only. No keypad actions or chat list |
| VS Code, Cursor | Recognized only. No keypad actions or chat list. Detection has not been tested on an actual installation |

## Local files and network access

AI Keypad reads these local sources:

- Codex: the read-only `state_5.sqlite` database and local rollout records for chats, projects, progress, roles, usage and unanswered questions.
- Claude: desktop session metadata for titles, status and working folders; terminal runtime metadata and local project transcripts for task progress, roles and unanswered questions. AI Keypad also checks whether the named session process is still running.
- Nimbalyst: the read-only `nimbalyst.sqlite` session database and `app-settings.json` for recent workspaces. Questions appear when a session maps to a unique local Claude provider transcript and contains a supported question record.
- AI Keypad: its own files listed below, optional `apps.json` overrides, and any local usage snapshot or routing log you configure.

The keypad checks local records for pending questions. It retains only the kind, question count, and call identifier. Question, option, and reply text is not saved by the keypad.

AI Keypad writes these files under `%LOCALAPPDATA%\AiKeypad`:

- `settings.json` for interface choices, app visibility and paths, and feature options. `projects.json` for your project directories and keyword preferences. `position.json` for the panel's screen position.
- `actions.log` for app and action IDs, fixed result codes, and timing. It omits titles, paths and chat text.
- `dispatch-cache.json` and `trace-checkpoints*.json` for roles and progress records, including IDs, times, offsets, and project paths where applicable. They omit chat text, plan text and commands.
- `claude-statusline-quota.json` and the active status line recovery records when you enable Claude usage. The quota file contains only usage numbers and timestamps. The recovery records contain the original command and keypad invocation. Enabling, repairing or turning off usage also edits `~/.claude/settings.json` and keeps up to three `settings.json.aikeypad-*.bak` backups beside it. [Claude and Codex usage setup](docs/quota-setup.en.md)
- If you explicitly run diagnostics, `--probe` produces `probe.txt` with button counts by state, and `--dump-work` writes task and roles data, including titles and project paths, to the output file you name.

By default, AI Keypad makes no network requests and never reads passwords, tokens or sign-in files. It asks GitHub for the latest version number only when you click Check for updates, or after you turn on Check for updates automatically in Settings (once after it starts, then every 24 hours). The request carries only the program name; GitHub can see your IP address. It never downloads or installs anything by itself. When there is a new version, a small dot appears on the gear. If you configure a usage refresh script, that script controls what it reads and whether it uses the network. A configured script can run when Claude or Codex is visible. AI Keypad opens fixed links in your browser, or the email address in your mail app, when you click, and shows prompts for you to review before sending them in your AI app.

## Panel and usage

Click a chat to expand it and see its steps and roles. Click it again to close it; it never closes by itself. The Open button on each row takes you to the AI app.

A row turns red when an AI has a question. Click Open to go to the conversation and answer there. For Nimbalyst, the keypad can switch to the corresponding project window when it identifies one. Choose the conversation and approve or reject requests in Nimbalyst itself. Click New chat and pick Claude, Codex or Nimbalyst.

Open-ended questions appear for up to 24 hours after a turn ends, or until you open that chat. Question cards and approvals stay visible while they are pending. Closed apps have no red markers.

In Claude and Codex, clicking a chat marked Needs approval expands Allow once, Allow for this chat, Always allow and Decline. They are enabled after the foreground window passes the chat check. Review the request before approving. Always allow creates a rule you can undo in the AI app. Once you have answered, the chat stays expanded and shows its next steps.

The panel shows the five-hour percentage and bar plus the weekly percentage. Hover for both remaining amounts and reset times. A stale or unreadable value gets a short notice. Idle and finished chats show how long ago they stopped, running chats show the current step. Open Settings from the gear to change colors, language, apps or where the keypad appears.

Click **Refresh usage** next to the gear, or click a usage card, to refresh the visible apps. The default setup rereads local data. An optional refresh script can check every five minutes and run `claude auth status --json` once if Claude's credentials have expired, without sending a model request. See [Quota display](docs/quota-setup.en.md).

## Start, quit, autostart, uninstall

- Start: double-click `AiKeypad.exe`. A second start just shows the panel that is already running.
- Minimize: the dash on the panel sends it to the taskbar. Double-click `AiKeypad.exe` or click it in the taskbar to bring it back.
- Quit: the cross on the panel quits completely. You can also right-click the tray icon (or the panel) and choose Exit.
- Desktop and taskbar icons: right-click and open Where to find it. The desktop icon is a normal shortcut to this program; turning it off removes only the shortcut this program made.
- Autostart: off by default. The tutorial and tray menu (Where to find it) manage the current user's `AiKeypad` Run entry. An entry for a different location shows as off. Turning it on writes the current location, and turning it off removes the entry.
- Uninstall: if you enabled Claude usage, choose Restore Claude status line in the tray menu first. Then turn autostart off, quit, and delete the extracted folder and `%LOCALAPPDATA%\AiKeypad`.

## The roles method (optional)

Open the gear at the top right, choose Roles, and pick Don't split it, Ask me first, Split it automatically, or Only when I ask. Done applies the choice. New installs start with roles off. The package includes both v1.2.0 versions of the [roles method](https://github.com/rxxldq/manager-worker-policy), and setup works offline. The roles method needs Node 18 or later.

- Claude writes to `~/.claude/skills/manager-worker-policy`.
- Codex writes to `~/.codex/skills/manager-worker-policy`.
- If Nimbalyst is the only app you picked, it writes to `~/.claude/skills/manager-worker-policy-nimbalyst`.

An app without its settings folder is skipped. A new install is staged in a temporary sibling folder before it is renamed into place. For an existing skill, only `start` and, where applicable, `use` in `config.json` are updated. Turning roles off sets `start` to `manual` on existing copies at those locations. Setup leaves `CLAUDE.md`, `AGENTS.md`, app settings, hooks and permissions alone. To uninstall the method, delete its skill folder at the location above.

Use Done on the Roles page to install the skill. The right-click menu saves your keypad preference and updates any existing skill config.

With roles enabled and installed, the launcher offers Just do it or Use roles for a new chat. Automatic mode preselects Use roles. The launcher can add one line to that request and you can edit it before sending. Everyday chats and your own rules stay the same.

## Build from source

Requirements: Windows, the .NET 10 SDK (set `AIKEYPAD_DOTNET` to its `dotnet.exe` if it is not on PATH), and Git for Windows for cloning and the Bash tests.

```
git clone https://github.com/rxxldq/ai-keypad
cd ai-keypad
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Output dist-next
```

This runs all tests, then publishes a self-contained win-x64 build into `dist-next`. Use an output folder that is not the one you are running from.

## For developers

- `src/AiKeypad` is the program (WPF, one project); `tests/AiKeypad.Tests` holds the tests, including tests that render every window to PNG files in a local output folder.
- Texts live in two tables, `strings-zh.json` and `strings-en.json`, which must have the same keys; tests check this, plus wording rules for the English table.
- [Usage setup](docs/quota-setup.en.md) describes the optional sources.
- `scripts/export-public.ps1 -Output <empty folder>` tests and builds the listed files in `scripts/public-files.txt`, then publishes the checked source tree, ZIP and checksums to that folder. `-SkipTests` marks the ZIP name with `-untested`.

## Credits and license

© 2026 rxxldq (Haozhe Zhang). Based on Codex Micro Monitor, © 2026 gantrol. Free software under [GPL-3.0-only](LICENSE), with no warranty. The AI Keypad name and icon belong to rxxldq and are excluded from the license grant under GPL-3.0 section 7(e). See [SOURCE.md](SOURCE.md) and [NOTICE](NOTICE).

- [Website](https://rxxldq.club/)
- [GitHub](https://github.com/rxxldq)
- rxxldq@gmail.com
