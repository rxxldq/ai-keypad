# AI 小键盘

[English](README.md)

![AI 小键盘：额度、展开的一条对话进度和底部按钮](docs/images/panel-zh.png)

[体验互动演示](https://rxxldq.club/ai-keypad/)

AI 小键盘是 Windows 上的一个小悬浮面板。它显示 Claude、Codex 和 Nimbalyst 里的对话在做什么，也可以打开对话、批准或拒绝请求，以及新建对话。它不会抢走你正在输入的窗口的焦点。

可选功能：当几个 AI 一起做大任务时，还能看到谁在做哪一步（“分工”视图）。默认关闭。

## 需要什么

- Windows 10 或 11，64 位。
- 至少装好并登录 Claude、Codex、Nimbalyst 中的一个。
- 不需要别的。安装包已带齐运行所需内容，不用另外装 .NET。

## 怎么下载、怎么打开

1. 在本项目的[最新发布页](https://github.com/rxxldq/ai-keypad/releases/latest)下载 `AiKeypad-1.2.0-win-x64.zip`。
2. 右键压缩包，选“全部解压缩”，解压到一个你会长期保留的文件夹（比如“文档”里的一个文件夹）。不要在压缩包里直接运行。
3. 打开解压后的文件夹，双击 `AiKeypad.exe`。

第一次打开会出现一个简短的新手教程。以后随时可以从托盘图标右键菜单里重新打开（新手教程），也可以看“关于”。

### “未知发布者”提示

程序没有用付费证书签名，所以 Windows 可能弹出“已保护你的电脑”。这是小型开源工具的正常情况。如果压缩包确实来自本项目自己的发布页，选“更多信息”，再选“仍要运行”。也可以拿它和发布页里同放的 `SHA256SUMS.txt` 核对。

## 截图

| | |
| --- | --- |
| ![对话列表显示等待批准、运行中和已完成的对话](docs/images/shot-list-zh.png)<br>一眼看到哪些对话在等你批准、正在运行或已经完成。 | ![展开周报草稿，显示计划步骤](docs/images/shot-progress-zh.png)<br>展开一条对话，查看计划和进度。 |
| ![Codex 批准列表显示四个选项](docs/images/shot-approval-zh.png)<br>在 Codex 批准列表里查看四个选项。 | ![新对话菜单显示 Claude、Codex 和 Nimbalyst](docs/images/shot-newchat-zh.png)<br>选择应用，开启新对话。 |
| ![新手教程第三页「平时这样用」](docs/images/shot-guide-zh.png)<br>新手教程第三页介绍常用操作。 | |

## 第一次使用

教程有四页，每页都很短。中途关掉，以后就不会再自动弹出；想再看，点右上角的齿轮，在设置里选「新手教程」。托盘菜单也能打开。

1. 先认识一下：勾选你用的 AI 应用（Claude、Codex、Nimbalyst）。只有勾选的会出现在小键盘里；勾了但还没装的，装好后会自动出现。按“继续”之前不会保存任何东西。
2. 放在顺手的地方：桌面图标、任务栏图标、开机自动打开。这三个开关在按「下一步」时生效，设置里的开关点了就生效。想让小键盘关闭后也固定在任务栏，右键它的任务栏图标选“固定到任务栏”（Windows 不允许程序代做）。
3. 平时这样用：找到 AI 的问题、打开对话、用启动器、新建对话。
4. 万一遇到这些：几个小问题的处理办法，底部有个不起眼的“看看分工”入口。

遇到问题可以在“设置”里点“让 AI 帮我设置”：会先显示将要发送的完整文字，然后才在你的 AI 应用里打开新对话，由你自己点发送。

只用三个应用中的一个也行，另外两个不会出现在任何地方。

## 哪些应用能用

| 应用 | 情况 |
| --- | --- |
| Claude 桌面版 | 支持对话、批准请求和新对话 |
| Claude Code 命令行版 | 订阅账号可选开通额度显示 |
| Codex | 支持对话、批准请求、新对话和额度 |
| Nimbalyst（可选） | 显示对话。新对话会打开空白对话，启动器会复制待粘贴的文字 |
| DeepSeek Harness、Microsoft Copilot | 只识别，未适配面板操作和对话列表 |
| VS Code、Cursor | 只识别，未适配面板操作和对话列表。尚未在实际安装环境中验证识别 |

## 本机文件和网络访问

AI 小键盘读取以下本机内容。

- Codex：只读的 `state_5.sqlite` 和本机 rollout 记录，用于显示对话、项目、任务进度、分工、额度和未回答的问题。
- Claude：桌面会话元数据中的标题、状态和工作目录，以及终端运行元数据和本机项目会话记录中的进度、分工和未回答的问题。小键盘也会检查会话对应的进程是否仍在运行。
- Nimbalyst：只读的 `nimbalyst.sqlite` 会话数据库，以及 `app-settings.json` 中的最近工作区。只有会话能唯一对应 Claude 的本机会话记录且记录中包含支持的提问时，才显示问题。
- 小键盘：下方列出的自身文件、可选的 `apps.json` 应用覆盖，以及你配置的本机额度快照和派发记录。

小键盘通过本机记录判断有没有待回答的问题，只保留种类、题数和调用 ID。题目、选项和回答文字不会被小键盘保存。

AI 小键盘在 `%LOCALAPPDATA%\AiKeypad` 写入以下文件。

- `settings.json` 保存界面选项、应用显隐和路径、功能设置。 `projects.json` 保存项目目录和关键词偏好。 `position.json` 保存面板的屏幕位置。
- `actions.log` 保存应用与动作标识、固定结果代码和用时。日志省略标题、路径和对话正文。
- `dispatch-cache.json` 和 `trace-checkpoints*.json` 保存分工和进度记录，包括标识、时间、偏移和适用的项目路径。缓存省略对话正文、计划文字和命令。
- 开启 Claude 额度后，`claude-statusline-quota.json` 保存额度数字和时间，活动恢复记录保存原命令和小键盘的调用命令。开启、修复或关闭额度还会更新 `~/.claude/settings.json`，并在同目录保留最近三份 `settings.json.aikeypad-*.bak` 备份。[Claude 和 Codex 额度设置](docs/quota-setup.md)
- 主动运行诊断时，`--probe` 将按钮的总数与状态计数写入 `probe.txt`，`--dump-work` 将任务和分工数据（含标题和项目路径）写入你指定的输出文件。

AI 小键盘默认不发网络请求，从不读取密码、令牌或登录文件。只有点“检查更新”，或在设置里打开“自动检查更新”后，它才会向 GitHub 查询最新版本号（自动检查在启动后查一次，之后每 24 小时一次）。请求里只有程序名，GitHub 能看到你的 IP 地址。它不会自己下载或安装，发现新版时齿轮上会多一个小圆点。如果你填写了额度刷新脚本，由该脚本决定读什么和是否联网。Claude 或 Codex 任一可见时，配置的脚本即可执行。点击固定链接会打开浏览器，点邮箱地址会打开邮件程序。发送提示词前，小键盘会先显示全文，由你在 AI 应用里确认。

## 面板和额度

点一条对话会展开，显示步骤和分工，再点一下收起，它不会自己收回去。每条右边的“打开”才会跳到对应的 AI 应用。

AI 有问题时会标红，点“打开”去那条对话回答。Nimbalyst 只能切到能确认的对应项目窗口，请在 Nimbalyst 里选对话、批准或拒绝请求。点新对话，选 Claude、Codex 或 Nimbalyst。

开放式问题在本轮结束后的 24 小时内显示，打开对应对话后提示消失。提问卡和待批准项会显示到处理为止。应用关闭后不标红。

Claude 和 Codex 里，点“等你批准”的那条对话，展开批准一次、本会话允许、始终允许和拒绝。前台窗口通过对话检查后才能点击。请先看清请求，“始终允许”建立的规则可以回到对应 AI 应用撤销。处理完后，这条对话会继续展开，显示后面的步骤。

额度显示 5 小时剩余百分比、进度条和本周百分比。悬停可以看两个时段的剩余量和恢复时间。数据过旧或读不到时会显示提示。空闲和已完成的对话显示多久前停下，运行中的显示正在做哪一步。颜色、语言、应用和图标设置都在右上角的齿轮里。

点齿轮旁的“刷新额度”，或点额度卡片，即可刷新当前可见应用的额度。默认重新读取本机数据。配置可选脚本后，每 5 分钟刷新一次。Claude 凭据过期时，脚本可运行一次 `claude auth status --json`，不发送模型请求。详见[额度设置](docs/quota-setup.md)。

## 启动、退出、开机自启、卸载

- 启动：双击 `AiKeypad.exe`。再次启动只会让已经在运行的面板显示出来。
- 最小化：点面板上的横线，收到任务栏。双击 `AiKeypad.exe` 或点任务栏上的它即可恢复。
- 退出：点面板上的叉，完全退出。也可以右键托盘图标（或面板），选“退出”。
- 桌面图标和任务栏图标：右键打开“放在哪里”。桌面图标就是指向本程序的普通快捷方式；关掉时只删除本程序建的那一个。
- 开机自启：默认关闭。教程和托盘菜单（放在哪里）可管理当前用户的 `AiKeypad` 开机运行项。登记的是另一个位置时，开关显示为关。打开会写入当前位置，关闭会删除登记项。
- 卸载：如果开启过 Claude 额度，先从托盘菜单选择“恢复 Claude 状态栏”。再关闭开机自启、退出程序，并删除解压目录和 `%LOCALAPPDATA%\AiKeypad`。

## 分工方法（可选）

点右上角的齿轮，选「分工」，再选「不用分工」「先问我」「自动分工」或「我说了才分工」。按「好」生效。新装默认关闭分工。安装包自带两种 v1.2.0 [分工方法](https://github.com/rxxldq/manager-worker-policy)，可以离线安装。运行分工方法需要 Node 18 或更新版本。

- Claude 写入 `~/.claude/skills/manager-worker-policy`。
- Codex 写入 `~/.codex/skills/manager-worker-policy`。
- 只选 Nimbalyst 时写入 `~/.claude/skills/manager-worker-policy-nimbalyst`。

找不到应用设置目录时会跳过。新装先复制到同级临时文件夹，再改名。已装过的只改 `config.json` 中的 `start`，适用时再改 `use`。关闭分工会把这些位置已有副本的 `start` 设为 `manual`。安装不碰 `CLAUDE.md`、`AGENTS.md`、应用设置、钩子或权限。卸载分工方法时，删除上面对应的文件夹。

在设置的分工页按「好」安装。右键菜单保存小键盘自己的设置，并更新已有技能的配置。

分工打开且已安装时，「今天想做什么」会为新对话提供「直接做」和「按分工做」。自动模式默认选「按分工做」。小键盘最多只给这次请求加一句话，发送前仍可编辑。平时聊天照旧，你自己的规则优先。

## 从源码构建

需要 Windows 和 .NET 10 SDK。如果 SDK 不在 PATH 里，用 `AIKEYPAD_DOTNET` 指向它的 `dotnet.exe`。克隆仓库和 Bash 测试需要 Git for Windows。

```
git clone https://github.com/rxxldq/ai-keypad
cd ai-keypad
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Output dist-next
```

它会先跑全部测试，再发布自包含的 win-x64 版本到 `dist-next`。请用一个不是你正在运行的那个文件夹的输出目录。

## 给开发者

- `src/AiKeypad` 是程序本体（WPF，单个项目）；`tests/AiKeypad.Tests` 是测试，其中有把每个窗口渲染成 PNG（输出到本地的输出目录）的测试。
- 文字在两张表里：`strings-zh.json` 和 `strings-en.json`，键必须一致；测试会检查，也检查英文措辞规则。
- [额度设置](docs/quota-setup.md)说明可选的额度来源。
- `scripts/export-public.ps1 -Output <空文件夹>` 使用 `scripts/public-files.txt` 里的文件测试和构建，通过检查后，将公开源码、ZIP 和校验和移入该目录。`-SkipTests` 会在 ZIP 名中加上 `-untested`。

## 署名与许可

© 2026 rxxldq（Haozhe Zhang）。基于 gantrol 的 Codex Micro Monitor，© 2026 gantrol。本软件免费，按 [GPL-3.0-only](LICENSE) 发布，不提供担保。根据 GPL-3.0 第 7(e) 条，「AI 小键盘」的名称和图标归 rxxldq，不随许可授权。见 [SOURCE.md](SOURCE.md) 和 [NOTICE](NOTICE)。

- [网站](https://rxxldq.club/)
- [GitHub](https://github.com/rxxldq)
- rxxldq@gmail.com
