# manager-worker-policy

[English](README.en.md)

给 Claude Code 和 Codex 用的经理与 worker 协作 skill。大任务先拆成任务卡，派给合适的模型，最后按实际文件和测试验收。适合需要拆分、派发和复核的任务。普通问答和单步小改用不上。

## 选哪个版本

本项目有两个独立的 skill，装一个就行。

- 在 Claude Code 或 Codex 里用，一家或两家都行：装这个仓库。
- 在 [Nimbalyst](https://nimbalyst.com/) 里用：装 [Nimbalyst 版](https://github.com/rxxldq/manager-worker-policy-nimbalyst)。它要求先装好 Nimbalyst。

二选一，不用两个都装。

## 能做什么

- 把大任务拆成任务卡，写清目标、输入、输出、验收和停止条件。
- 按任务风险和你填的额度档位，建议派给 Claude 还是 Codex。高风险不降档。
- 两家都用或只用一家都行。只用一家时，同一家里的轻档、主力、顶档按风险分工。
- 方向没定时，另取一份独立方案。只给对方你的原话和背景，不给经理草稿。
- 让另一个模型只读复核。问题分高、中、低三级，最多两轮，只有“高”会挡住交付。
- 同类错误改成检查或改结构，旧账只减不增，规则文件只写做什么、不做什么。
- 带一个离线路由脚本。它不联网，不启动模型。

## 安装

仓库根目录就是 skill 目录。先装好自己要用的 Claude Code 或 Codex。运行路由需要 Node 18+，不需要安装依赖。

Claude Code，Windows PowerShell：

```powershell
git clone https://github.com/rxxldq/manager-worker-policy.git (Join-Path $HOME '.claude/skills/manager-worker-policy')
```

Claude Code，macOS / Linux：

```sh
git clone https://github.com/rxxldq/manager-worker-policy.git ~/.claude/skills/manager-worker-policy
```

Codex，Windows PowerShell：

```powershell
git clone https://github.com/rxxldq/manager-worker-policy.git (Join-Path $HOME '.codex/skills/manager-worker-policy')
```

Codex，macOS / Linux：

```sh
git clone https://github.com/rxxldq/manager-worker-policy.git ~/.codex/skills/manager-worker-policy
```

不用 git 的话，可以到 [最新 release](https://github.com/rxxldq/manager-worker-policy/releases/latest) 下载，或在 GitHub 页面选择 Code → Download ZIP。解压后把文件夹命名为 manager-worker-policy，放进对应的 skills 目录。确认该目录里直接有 SKILL.md，没有多套一层同名目录。最后重新打开会话，让宿主加载 skill。

## 什么时候启用

分工只用在够大的任务上。普通聊天、问答和单步小改不启用，也不问。`config.json` 的 `start` 决定大任务怎么启用：

- `ask`：默认，没写也按它。遇到够大的任务，问一次“这个任务按分工做，还是我直接做？”，同一段对话只问一次。
- `auto`：直接按分工做，开头用一句话告诉你，随时可以说“直接做”退出。
- `manual`：只有你点名才启用，比如说“按分工做”或“当经理来推进”。

改法是编辑 `config.json` 里的 `start` 那一行，例如 `"start": "auto"`。你当次说的话优先于设置：说“按分工做”就启用且不再问，说“直接做”或“这次不用分工”，本段对话就不启用。

它不会改你的回答风格，也不会覆盖你已有的 CLAUDE.md、AGENTS.md、项目规则和权限。有冲突时按你的。

## 只用一个也行

两家都用是默认，`config.json` 里没有 `use` 这一行就按两家都用。只用一家时，加一行 `use`（已有就改这一行），别的不用动：

```json
"use": "codex"
```

`use` 可填 `both`、`claude`、`codex`。没有这一行时，经理会问你用哪几家，再替你写进去；写了就不再问，两家都用也可以写 `"use": "both"`。改成单家后：

- 路由只看这一家的额度和模型。另一家的模型名可以不填，`workerPreference` 和 `highRiskWorker` 不再起作用。
- 你当前会话里的模型当经理，只规划、派发、验收。干活的是同一家的别的模型。
- 复核和独立方案也换同一家的另一个模型。没有别的模型可用时才让同一模型复核，汇报里会写明。
- 任务卡的 `manager` 可以省略，写成另一家会 HOLD。

按风险用到的配置项，把 `<家>` 换成 `claude` 或 `codex`：

| 风险 | 用的档位 | 配置项 |
|---|---|---|
| 低风险的机械、实施任务 | 轻档 | `providers.<家>.light`，没填就用主力 |
| 中风险，以及低风险的规划、复核 | 主力 | `providers.<家>.main` |
| 高风险 | 顶档，不降档，不需要顶档入口证据 | `providers.<家>.top` |

例一，只用 Codex。把 `use` 改成 `codex`，只需要给 Codex 的额度。下面的输出来自实际运行：

```sh
node scripts/route.cjs examples/card.json --codex green
```

```text
READY codex gpt-6-luna | 单家模式（use=codex）：低风险的机械或实施任务使用轻档。
```

不给额度时，输出只提这一家：

```sh
node scripts/route.cjs examples/card.json
```

```text
HOLD NO_WORKER_AVAILABLE: codex 额度为 unknown，暂停新模型任务。 Next: 请用户查看 codex 额度后加 --codex green|yellow|red，或提供有效 --usage 文件。
```

例二，只用 Claude。把 `use` 改成 `claude`，只需要给 Claude 的额度：

```sh
node scripts/route.cjs examples/card.json --claude green
```

```text
READY claude haiku | 单家模式（use=claude）：低风险的机械或实施任务使用轻档。
```

## 怎么用

可以直接对 AI 说：

- “当经理来推进这个任务，先拆成能验收的任务卡，再派给 Codex。”
- “方向还没定，两边各出一份方案；只给另一边我的原话和背景，不给你的草稿。”
- “让另一个模型只读审一下这次改动，按高、中、低列出能解释发生路径的问题。”
- “按额度安排模型：Claude green，Codex yellow；高风险不要降档。”

经理与 worker 的执行规则在 [SKILL.md](SKILL.md)。

在 skill 根目录试跑路由。下面的输出来自实际运行。它只判断可以派给谁，不会生成示例卡里的文件：

```sh
node scripts/route.cjs examples/card.json --codex green
```

```text
READY codex gpt-6.1-sol | 低/中风险使用首选主力。
```

自己的任务按 [任务卡说明](references/task-card.md) 填写。

- 额度自己查看后给出。不提供就是 unknown。
- `--usage usage.json` 输入百分数。
- `--claude` / `--codex` 覆盖某一家的最终档位。
- `--json` 得到结构化结果。
- HOLD 按 Next 处理。
- READY 只表示可以派发，不表示已经调用或验收。

Codex 派发保留 `--sandbox workspace-write`，只读审查用 `--sandbox read-only`，任务正文从标准输入传入。Claude 使用宿主自带的子 agent。完整命令和授权边界见 [SKILL.md](SKILL.md)。模型、阈值与退出码见 [模型说明](references/models.md)。

## 换新模型

1. 运行 `codex debug models`，看本机 Codex 支持哪些模型。输出是 JSON，`slug` 就是模型名；在 codex-cli 0.177.4 上核对过。列表里没有所需模型，就先更新 Codex。Claude 一侧用 `sonnet`、`opus` 这类别名时，会跟随宿主指向的版本，一般不用改。
2. 打开 skill 目录里的 `config.json`，改对应的名字。每个位置只填一个名字，没有备用列表。

   | 配置项 | 档位 |
   |---|---|
   | `providers.claude.main` | 主力 |
   | `providers.claude.top` | 顶档 |
   | `providers.claude.light` | 轻档，可省略 |
   | `providers.codex.main` | 主力 |
   | `providers.codex.top` | 顶档 |
   | `providers.codex.light` | 轻档，可省略 |

   只改 `providers` 段里的名字，文件其余内容保留。

   例如，把 Codex 顶档从 `gpt-6-astra` 换成 `gpt-6.3-astra`，修改后的 providers 段如下：

   ```json
   {
     "providers": {
       "claude": { "main": "sonnet", "top": "opus", "light": "haiku" },
       "codex": { "main": "gpt-6.1-sol", "top": "gpt-6.3-astra", "light": "gpt-6-luna" }
     }
   }
   ```

3. 跑测试：`node --test scripts/test-route.cjs`。
4. 核对实际选中的模型：`node scripts/route.cjs examples/card.json --codex green`。这条示例卡走 Codex 主力；顶档要用满足顶档入口的卡才会选到。
5. 换回旧模型：把名字改回去，再跑一次测试。

- 所有名字不能重复（填了的 `light` 也算），不能有空格。
- 旧任务卡里 `requestedModel` 写的是被换掉的名字时，会返回 `HOLD MODEL_UNSUPPORTED`。把卡里的名字一起改掉。
- 经理用哪个模型，在 Claude Code 或 Codex 里自己选，不归 `config.json` 管。换顶档时不用跟着换。

这个脚本不调用模型，测试通过不代表你的账号能用这个模型。

### 从旧版升级

用 git 安装的，在 skill 目录按下面的步骤操作：

1. 改过 `config.json` 的，先把它复制到 skill 目录外备份，再运行 `git checkout -- config.json` 还原。没改过的跳过这步。
2. 运行 `git pull`。
3. 对照备份，把自己的改动重新填进新的 `config.json`。
4. 跑 `node --test scripts/test-route.cjs`。

用 zip 安装的，先备份 `config.json`，下载最新 release 覆盖，再照第 3、4 步做。

升级到 v1.2.0 不用改 `config.json`：旧配置没有 `use` 和 `light` 也能用，行为和 v1.1.0 一样。想只用一家，见 [只用一个也行](#只用一个也行)。

## 灵感来源

纠错和精简规则这两块，思路来自 Lauren Tan（网名 poteto）：

- 演讲 [All Code Is Slop (Except Mine)](https://www.youtube.com/watch?v=O_zcc6Xl12g)，AI Engineer，2026-11-14。
- 开源插件 [pstack](https://github.com/cursor/plugins/tree/main/pstack)，MIT 许可。

pstack 里有三个 skill 和本项目相关：

- [/correct](https://github.com/cursor/plugins/blob/main/pstack/skills/correct/SKILL.md)：反复犯的错先改架构，再靠类型和 lint，再靠测试，文字规则放最后。问题已经很多时，只拦新增的。已经不会再犯的规则就删掉。对应本项目的“纠错变成检查”“旧账只减不增”“规则文件保持精简”。
- [/arena](https://github.com/cursor/plugins/blob/main/pstack/skills/arena/SKILL.md)：多个候选拿同一份任务各自做，再合并。和本项目的“独立方案”做法相近。
- [/interrogate](https://github.com/cursor/plugins/blob/main/pstack/skills/interrogate/SKILL.md)：审查发现要能跑出来才算数。和本项目的“说不清怎么发生就不报”做法相近。

后两个只是做法相近，没有当作来源。

本项目是独立作品，与 Lauren Tan、Cursor 没有隶属关系。

## 改了什么

| | 以前 | 现在 | 好处 |
|---|---|---|---|
| 方案 | 一个经理出方案 | 方向未定的大方案可另取一份独立方案 | 可以对照不同依据，再由经理合并 |
| 复核 | 默认审一轮，再核对修复，没有统一分级 | 高、中、低三级，最多两轮，只有“高”会挡住交付 | 每条意见怎么处理、什么时候停都有规定 |
| 纠错 | 改完就算 | 同一次交付里做成检查或改结构，最后才写规则 | 同类错误有具体的拦截措施 |
| 规则文件 | 规则、历史和通知混在一起 | 只写规则，历史放进变更记录 | 常驻规则只留执行所需的内容 |

## 和 pstack 的区别

- pstack 是一整套工程 skill，skills 目录下有 60 个，支持 Cursor 和 Claude Code。本项目只有一个 skill，支持 Claude Code 和 Codex。
- pstack 的 /setup-pstack 按角色配置模型和推理预算。本项目按任务风险和你填的额度档位（green、yellow、red、unknown）建议派给 Claude 还是 Codex，高风险不降档。
- pstack 的 playbook 直接带着 agent 干活、写代码、开 PR。本项目只给规则、任务卡和派发建议，不启动模型。
- 本项目里经理默认不亲自写，只拆任务、派发和验收。审查分高、中、低三级，最多两轮，只有“高”会挡住交付。

想要一整套工程流程，让 agent 直接写代码、开 PR，选 pstack。只需要拆任务、派发建议和验收规则，用本项目。

## 限制

- 脚本只检查任务卡结构、入口字段和额度档位。它不理解任务内容，拦不住手工绕过。风险、能力、证据和待审文件的哈希仍由经理核实。
- 额度要自己提供，脚本不会自动更新。
- 脚本不读账户凭据，不联网，不保存记录，顶档模型用过几次要自己记。脚本路径也不验证。授权由用户和宿主控制。
- 信息不足或所选供应商额度未知时，脚本给出 HOLD 和下一步，不猜。
- 路由脚本只覆盖 Claude 和 Codex。规则和模板可以拿去给其他工具用。
- 模型名会过时。默认名称来自作者 2026 年 12 月的设置，不代表你的宿主支持，派发前要核对。
- 没做过对照实验，不声称能省多少 token 或提升多少质量。
- 由自用策略整理而来。公开版路由脚本按同一规则重写，是需要显式输入额度的精简版。
- READY 只表示可派发。模型调用、文件修改、发布由宿主执行。本 skill 不增加推送、发布、花钱或删除的权限。

## 自定义与测试

修改 [config.json](config.json) 里的 `use`、模型名（含可选的 `light`）、低/中风险 workerPreference、高风险 highRiskWorker 和 thresholds。模型与推理强度分开选择。两个顶档入口、额度回落阈值和切换底线见 [模型说明](references/models.md)。换模型的步骤见 [换新模型](#换新模型)。

测试路由脚本：

```sh
node --test scripts/test-route.cjs
```

检查两份 README 的禁用句式和相对链接：

```sh
node scripts/check-readme.cjs
```

规则见 [policy.md](references/policy.md)，独立方案模板见 [plan-card.md](references/plan-card.md)，复核模板见 [review-card.md](references/review-card.md)。

更新记录见 [CHANGELOG.md](CHANGELOG.md)。

## 协议

MIT，许可全文见 [LICENSE](LICENSE)。复核卡模板改写自 agent-cast（MIT，https://github.com/KKKKhazix/khazix-skills/tree/main/agent-cast），许可全文见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
