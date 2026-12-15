# Quota display

By default, AI Keypad reads quota numbers that are already available locally. The keypad makes no quota requests and reads no login credentials. Unavailable numbers are left blank.

| App | Source | Requirement | When it updates |
| --- | --- | --- | --- |
| Codex | The local `state_5.sqlite` identifies the most recent threads. The keypad reads rollout tails under `sessions`. At startup it tries up to five threads, stopping at the first quota record. | Send at least one message using a Codex subscription. | On the next panel refresh after Codex records a quota event. |
| Claude | Quota numbers from the Claude Code status line. | Follow the opt-in steps below. | When using Claude Code in a terminal. |
| Nimbalyst and others | Use the underlying Claude or Codex account. | No separate setup. | As the corresponding provider updates. |

Values older than 30 minutes turn gray and show their age. Values disappear once their reset time passes. API-key billing accounts do not display subscription quota.

## Show Claude usage

1. Sign in to the Claude Code CLI with a subscription.
2. From the keypad’s right-click menu, choose **Show Claude usage** and confirm. The keypad backs up `%USERPROFILE%\.claude\settings.json`, then wraps the existing status line command if present. The previous command’s output is forwarded, and only quota numbers and a timestamp are saved by the keypad.
3. Send a message in Claude Code in a terminal. The quota becomes available after the first reply. Claude Desktop status line updates have not been verified.

Choose **Restore Claude status line** and confirm to undo the keypad’s change. Unrelated settings are preserved. If the status line entry has been edited, the keypad leaves it as it is and reports the conflict. Up to three backups are kept beside the Claude Code settings file. After moving the keypad, choose **Repair Claude usage** to update the executable path. The new wrapper runs the original command if the keypad executable is missing. [Claude Code status line reference](https://code.claude.com/docs/en/statusline)

## Use an existing snapshot

Set `quotaSnapshotPath` in `%LOCALAPPDATA%\AiKeypad\settings.json` to the path of a local JSON snapshot. For each account, the keypad tries the app’s local source when the snapshot is missing or has no current usage window for that account. A snapshot contains a `claude` or `codex` object with `five_hour`, `seven_day`, `updated_at`, `resets.five_hour`, and `resets.seven_day`. Percentages are usage. Timestamps are Unix seconds.

`quotaRefreshScript` defaults to empty. To opt in to a trusted local Node.js module, supply its full path. The module exports `snapshot`, which receives `{renew:false}`. It can run when Claude or Codex is visible. Calls are at least 60 seconds apart and time out after 20 seconds. The module controls what it reads and whether it accesses the network. Reading an existing file requires no Node.js installation.
