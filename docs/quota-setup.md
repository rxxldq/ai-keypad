# 额度显示：怎么做到的，需要什么

默认只读本机已有的额度数字。小键盘本身不发额度请求，也不读取登录凭据。读不到时留空。

| | 数字从哪来 | 需要什么 | 什么时候更新 |
|---|---|---|---|
| Codex | 从本机 `state_5.sqlite` 找到最近活动的对话，读取 `sessions` 下的 rollout 尾部。首次启动最多查看最近五个对话，找到额度记录即停止 | 装好并登录 Codex，用订阅账号至少发过一条消息 | Codex 写出额度事件后，下次面板刷新时 |
| Claude | Claude Code 交给“状态栏”命令的额度数字 | 见下方“打开 Claude 额度” | 在终端里使用 Claude Code 时 |
| Nimbalyst 等其他应用 | 没有单独的额度，用的是你登录的 Claude 或 Codex 账号 | 无 | 无 |

有恢复时间的额度超过 30 分钟会变灰并显示数据年龄，到达恢复时间后隐藏。数据在 30 分钟内、已用为 0 且没有恢复时间时，显示剩余 100%，恢复时间显示为未知。其他没有恢复时间的窗口不显示百分比。API key 按量计费账号的额度不显示。

## 打开 Claude 额度（可选）

前置条件：
1. 安装 Claude Code 命令行版，用订阅账号登录。额度更新只按终端版说明。
2. 在小键盘右键菜单点“显示 Claude 额度”，确认后它会在 `%USERPROFILE%\.claude\settings.json` 里加一条状态栏设置。改之前先备份；你已有状态栏时会保留原来的显示，只多存一份额度数字。
3. 在终端里打开 Claude Code 发一条消息，数字就会出现。

选择“恢复 Claude 状态栏”并确认即可关闭，其他设置会保留。如果状态栏条目已被改写，会提示并保留它。Claude Code 设置文件同目录最多保留三份备份。移动小键盘后，选“修复 Claude 额度”可更新程序路径。新写入的状态栏命令在小键盘程序缺失时会执行原命令。[Claude Code 状态栏说明](https://code.claude.com/docs/zh-CN/statusline)

## 使用已有快照

在 `%LOCALAPPDATA%\AiKeypad\settings.json` 的 `quotaSnapshotPath` 填写本机 JSON 文件路径。快照缺失或该账号没有仍有效的额度窗口时，小键盘会尝试应用的本机来源。字段为 `claude` 或 `codex` 对象中的 `five_hour`、`seven_day`、`updated_at` 和 `resets.five_hour`、`resets.seven_day`。百分比表示已用，时间为 Unix 秒。

`quotaRefreshScript` 默认为空，此时“刷新额度”重新读取本机数据，无须 Node.js。若已有受信任的 Node.js 工具，可填入本机模块的完整路径。模块应导出 `snapshot`，接收 `minAgeSeconds`（自动 240，手动 30）和 `renew` 回调。Claude 凭据过期时，回调运行一次 `claude auth status --json`，超时 10 秒，不发送模型请求。

Claude 或 Codex 任一可见时，脚本每 5 分钟自动刷新。已知窗口到达恢复时间时，下一次每分钟检查可提前触发刷新。自动调用至少间隔 60 秒，手动最短间隔 30 秒。已有刷新在运行时，手动刷新沿用它的结果。脚本超时为 30 秒，由模块决定读取哪些数据以及是否联网。
