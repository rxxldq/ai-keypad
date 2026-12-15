# Nimbalyst 项目约定

所有脚本路径都相对 skill 根目录。`nimbalyst-local/` 相对项目根目录，属于本项目自己的约定。
需要 Node 18+，无需安装依赖。Claude Code 可手动启用 hook；Codex 遵守相同流程，没有同等工具拦截。

## 项目启用文件

`nimbalyst-local/manager-policy.json`：

```json
{
  "schemaVersion": 1,
  "enabled": true
}
```

schemaVersion 固定 1，enabled 必须是布尔值。
hook 从 cwd 的真实目录向上找最近的启用文件，该目录就是项目根。项目子目录也适用。
找不到或 enabled=false 时，所有事件输出 `{}`，不建状态、不影响其他项目。cwd 在项目外也不管。
配置损坏、字段错误或链接越界时，PreToolUse 仅允许只读和流程工具，其他工具拒绝，提示用户修复。
经理不能通过 Edit、Write、MultiEdit、NotebookEdit 修改启用文件，关闭也由用户本人操作。

## 需求记录

真实问答后用 Write 保存 `nimbalyst-local/project-brief.json`：

```json
{
  "schemaVersion": 1,
  "status": "confirmed",
  "answersSource": "user",
  "goal": "为已有文档生成相对链接索引。",
  "requirementsSummary": "读取给定文档，仅生成索引，保留原文。",
  "acceptanceCriteria": ["所有给定文档均有链接，链接可定位，原文无改动。"],
  "importance": "normal",
  "priority": "balanced",
  "urgency": "normal",
  "agentTier": "manager-decides",
  "deadline": "用户未指定日期",
  "agentAssignments": {}
}
```

| 字段 | 要求 |
|---|---|
| schemaVersion / status / answersSource | 固定 1 / confirmed / user |
| goal / requirementsSummary | 非空字符串，写结果、边界与需求摘要 |
| acceptanceCriteria | 至少一项非空字符串 |
| importance | low / normal / high / critical |
| priority | economy / balanced / quality |
| urgency | relaxed / normal / urgent |
| agentTier | manager-decides / mid / high |
| deadline | 可选非空字符串，记录用户给的时限 |
| agentAssignments | 可选对象，任务名映射到非空档位或模型字符串 |

未记录真实回答时不能写 brief。合法 brief 不证明内容忠实，经理须对照真实答案。
“你决定”可记录为 manager-decides，不代填用户尚未回答的偏好。
回答标记属于项目，后续会话可沿用；READY 属于会话和轮次，不能跨会话借用。

## 阶段任务卡

用 Write 保存 `nimbalyst-local/task-cards/<名>.json`，卡须直接位于 task-cards 下。
通用字段及顶档入口见 [任务卡](task-card.md)，以下示例包含完整日常卡：

```json
{
  "id": "document-index",
  "workflowVersion": 1,
  "phaseId": "index-1",
  "status": "active",
  "goal": "为给定文档生成索引，保留原文。",
  "risk": "low",
  "kind": "implementation",
  "inputs": ["references/"],
  "outputs": ["docs-index.md"],
  "acceptance": ["相对链接指向实际文件，原文无改动。"],
  "stopConditions": ["输入不可读或输出已存在时，停止并报告。"],
  "executionPlan": {
    "mode": "worker",
    "reason": "现有文档范围明确，可由有界工作者独立完成并核对",
    "deliverable": "docs-index.md 与链接核对结果"
  },
  "solution": {
    "method": "existing-project",
    "reason": "沿用现有文档和相对链接结构，无需增加新的依赖",
    "sources": ["references/"]
  }
}
```

| 扩展字段 | 要求 |
|---|---|
| workflowVersion | 固定 1 |
| phaseId | 非空阶段标识；用于交接文件名时选择安全文件名 |
| executionPlan.mode | worker / existing-script / manager-direct |
| executionPlan.reason | 去除首尾空白后至少 12 字符 |
| executionPlan.deliverable | worker 必填非空字符串 |
| solution | kind=implementation 必填对象 |
| solution.method | reuse / adapt / build / existing-project |
| solution.reason | 至少 12 字符的具体选型理由 |
| solution.sources | 数组，每项须为非空字符串；existing-project 可用空数组，reuse / adapt / build 至少一项 |
| status | 可选 active / completed / cancelled / paused / failed / blocked；省略为 active |
| userRequestedManagerDirect | 可选布尔值，真实用户要求经理实施时填 true |
| userInstructionEvidence | 可选非空字符串；经理直接实施的用户授权至少 12 字符 |

existing-script 必须填写非空 existingScript；existingScript 非空时 mode 必须为 existing-script。
manager-direct 只允许 kind=planning/review，或有上述真实用户授权。
hook 同时调用 `scripts/route.cjs` 的 decide，返回 CARD_INVALID 的卡也拒绝写入。
来源记录不能证明检索完整、许可适配或方案正确。先用现成工具，再比较改造与自写。
已完成、暂停、取消、失败、受阻的卡不能使用回执。恢复为 active 后重新路由。

## 输入分类

经理先理解原话，再按语义填写。脚本只校验字段和绑定。

| kind | 判断与处理 |
|---|---|
| new-requirement | 新成果、能力或范围、风险、权限、验收、依赖的实质变化；评估并入现有任务，新阶段重新路由 |
| supplement | 同阶段补充，五项条件均未变；复用原执行者 |
| correction | 同阶段纠正，五项条件均未变；复用原执行者 |
| continuation | 继续当前未完成阶段，五项条件均未变 |
| question | 直接答问题，不借此启动额外实施 |
| status | 报告实际状态，不把 READY 当完成 |
| notification | 纯告知，直接回复 |
| cancel | 先处理取消或暂停状态，不复活旧任务 |

普通文字回复与只读工具无需写分类文件。需要继承回执时，用 Write 保存本轮提示给出的绝对路径：
`nimbalyst-local/input-decisions/<turnId>.json`。

```json
{
  "schemaVersion": 1,
  "turnId": "example-turn-2",
  "promptHash": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "kind": "continuation",
  "reason": "用户要求继续同一阶段，范围风险与验收条件均未变化",
  "priorTurnId": "example-turn-1",
  "taskId": "document-index",
  "phaseId": "index-1",
  "scopeUnchanged": true,
  "riskUnchanged": true,
  "acceptanceUnchanged": true,
  "executorUnchanged": true,
  "toolsUnchanged": true
}
```

schemaVersion 固定 1；turnId、promptHash 必须原样使用本轮 additionalContext 的值。
turnId 只可含字母、数字、下划线和连字符，不接受路径。promptHash 为提示原文的 SHA-256。
kind 使用上表值，reason 至少 12 字符。
supplement/correction/continuation 另需非空 priorTurnId、taskId、phaseId，五项 Unchanged 全为 true。
priorTurnId 必须是同会话活动回执的轮次；任务、阶段、brief 哈希、卡哈希和 active 状态都须吻合。
任一项变化就写新需求并重新路由，不能通过标签放宽要求。

## 交接文件

阶段结束或更换经理前保存 `nimbalyst-local/handoff/<phaseId>.md`：

```markdown
# index-1 交接

目标：生成文档索引，保留原文。
任务卡：nimbalyst-local/task-cards/index.json
需求记录：nimbalyst-local/project-brief.json
状态：active，链接核对未完成。
产物：docs-index.md；记录实际候选哈希。
执行者：记录实际供应商、模型与强度。
检查：列出实际命令、退出码和证据位置。
未决项：列出失败、未知与未验证范围。
下一步：由原 worker 继续核对链接，经理验收。
```

恢复时只读本项目交接与仍获授权的未完成步骤。交接不能代替新会话 READY。
需求记录有效且已记录真实回答后，Write、Edit、MultiEdit 可写 handoff 下直接的 .md 文件，无需回执。
卡已完成或取消也可写交接。子目录、其他扩展名及经 `..` 或目录联接逃逸的路径不享受此放行。
用 Write 更新卡状态后，可用 Write 保存新卡，再重新路由下一阶段。

## 可选 hook 的启用与关闭

在 skill 根目录运行：

```sh
node scripts/setup.cjs <项目目录>
```

stdout 恰好两段 JSON，以一个空行分隔。第一段 `{file,content}` 给出项目启用文件路径与完整内容。
第二段为 `{"hooks":{...}}`，用户合并进该项目 `.claude/settings.local.json`，保留已有设置与 hook。
四个事件是 SessionStart、UserPromptSubmit、PreToolUse、PostToolUse，工具事件匹配全部工具。
命令项使用 exec 结构：`{"type":"command","command":"node","args":["<skill绝对路径>/scripts/hook.cjs"],"timeout":10}`。
setup 不写任何文件，不更改全局配置。用户确认宿主支持此命令结构后启用，必要时新开会话加载。
关闭时用户把 manager-policy.json 的 enabled 改为 false，或移除该项目对应四个 hook 项。
只有删除启用文件也会停止检查。用户可自行移除旧状态；它不包含问答原文。

## hook 行为与回执

- hook 只在用户手动启用的项目里生效，不读 `start`，也听不懂“直接做”。启用后，没有有效 READY 时普通写入类工具会被拒绝；不想拦截就把 `enabled` 改为 false 或移除该项目的 hook。
- 只用一家（`config.json` 的 `use` 为 claude 或 codex）时，hook 不要求另一家：拒绝提示里的示例命令改用这一家的 `--claude` 或 `--codex`，卡里 `manager` 写另一家会拒绝写入。
- 所有事件有 agent_id 时输出 `{}`，子代理不重走经理流程。agent_type 单独出现不豁免。
- SessionStart 通过 additionalContext 提示补齐缺失偏好；brief 有效时提示沿用并按消息类型处理。
- UserPromptSubmit 新建 turnId，保存 promptHash，保留上一个 READY 的 activeTurnId；提示本轮标识、priorTurnId 和分类文件绝对路径。
- PostToolUse 只认 AskUserQuestion、PromptForUserInput 及 `mcp__<server>__` 加这两个完整名字。相似名字无效。
- 答案可在 tool_response.answers、content 文本中的 JSON、或 JSON 字符串响应中；非空且非取消、非错误才记项目已答。支持选择、文本、排序与确认答案；false 也是有效确认。
- 路由只认 Bash/PowerShell 中单独的 `node <本skill的route绝对路径> <本项目task-cards内的卡> [--claude L] [--codex L] [--usage 文件] [--json]`。L=green/yellow/red，路径可带单引号或双引号。
- 单引号内按字面量处理。命令任何位置含换行或 U+2018 至 U+201F 弯引号均拒绝。双引号内拒绝 $ 和反引号，内容以反斜杠结尾也拒绝。
- 引号外拒绝 &、;、|、$、反引号、<、>、%、!、(、)。Bash 的未加引号 token 含反斜杠也拒绝。
- 卡和 --usage 额度文件须是已存在的普通文件。路径解析出错按非路由处理。
- 项目路径与 skill 安装路径均按上述规则解析。路径含 $ 或反引号时，提示命令用单引号；同时含单引号时提示换路径。路径含弯引号时提示换路径。
- 拒绝重复选项。形似路由的其他命令按普通命令处理，不生成回执。
- hook 按同样参数重新调用 decide，不相信命令输出。每次路由尝试先原子写本轮 revoked 标记，再删除当前和活动回执，清除 activeTurnId。HOLD 或 brief、卡无效时保持撤销。READY 写新回执并设为活动轮次。
- 继承回执带 inherited:true。本轮存在 revoked 标记时禁止继承，该轮已有的继承回执也失效，下一轮无法沿用。同轮重新路由 READY 写非继承回执，保留标记也可使用。之后再 HOLD 会删除回执。

回执字段为 sessionId（会话哈希）、turnId、cardPath（真实绝对路径）、cardHash、briefHash、taskId、phaseId、executionPlan.mode、provider、model、time（毫秒时间）。脚本执行的 model 为 null。
下例使用占位路径，真实回执由 hook 生成，不能手工复制代替：

```json
{
  "sessionId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "turnId": "example-turn-1",
  "cardPath": "<项目绝对路径>/nimbalyst-local/task-cards/index.json",
  "cardHash": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
  "briefHash": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
  "taskId": "document-index",
  "phaseId": "index-1",
  "executionPlan": { "mode": "worker" },
  "provider": "codex",
  "model": "gpt-6.1-sol",
  "time": 1800000000000
}
```

PreToolUse 按顺序处理：只读和流程工具；禁止写启用文件；已答后合法 Write brief；要求 brief 有效且已答；直接交接文件；合法 Write 卡；合法 Write 本轮分类；严格路由命令；查当前回执或继承；校验有效回执后按执行方式处理。
只读和流程工具包括 Read、Glob、Grep、Skill、ToolSearch、TodoWrite、EnterPlanMode、ExitPlanMode 及上述提问工具。
worker 模式下，经理的 Edit/Write/MultiEdit/NotebookEdit 只能写项目内 nimbalyst-local，启用文件始终禁止。
其他工具仍需原宿主权限。所有放行一律输出 `{}`，不使用 permissionDecision=allow，也不改 updatedInput。
拒绝返回 hookSpecificOutput，含 hookEventName=PreToolUse、permissionDecision=deny、中文 permissionDecisionReason。
路径按真实路径判断，处理不存在的文件、大小写、`..`、符号链接与目录联接。越界路径不能伪装成本项目文件。
仅 Edit、Write、MultiEdit、NotebookEdit 解析 tool_input 中的文件路径。空字节或不存在的盘符等无效写入路径返回中文拒绝。其他工具的 path 字段不参与文件解析。

## 状态、限制与故障处理

状态默认在用户主目录下 `.manager-worker-policy/state`，测试可给 evaluate(input, {stateDir}) 指定项目外目录。
项目真实路径的 SHA-256 为目录名，会话哈希和轮次为文件名。状态仅保存绑定哈希、标识、时间和上述回执定位与路由字段，不保存提问或答案原文。
问答标记只保存 sessionId 哈希与时间。轮次状态含 turnId、promptHash、可选 activeTurnId、time。
撤销标记文件名为 `<sessionHash>.<turnId>.revoked.json`，只含 turnId 和 time。标记独立于轮次状态，并发继承写回旧状态也无法覆盖撤销。
写入先创建唯一临时文件，再 rename；不会把半份 JSON 当成成功回执。
rename、读取状态和读取回执遇到 EPERM、EBUSY、EACCES 时，用 Atomics.wait 每次暂停 40 毫秒，最多重试 20 次，每项操作约一秒内结束。并发继承已写好的本轮回执直接使用。持续故障仍按内部错误处理。
项目根等于或包含用户主目录，导致状态目录落在项目内时，只读工具照常放行。其他 PreToolUse 返回拒绝；SessionStart、UserPromptSubmit 返回同样提示：请在具体项目目录启用，不要在用户主目录启用。

stdin 必须为 JSON，stdout 只写 JSON。stdin 无效退出 1。
已启用项目 PreToolUse 内部错误向 stderr 写短原因并退出 2；其他事件内部错误退出 1，保留用户输入。
配置错误会给修复提示；状态损坏、权限故障或路由读取错误时，先检查相应 JSON、文件权限和绝对路径。
真实回答未记录时，先检查 PostToolUse 配置及宿主是否发出答案事件。不要伪造标记；无回执就保持受阻并报告。
修复后从原会话重新执行单独路由命令。改 brief、卡或卡状态会使旧回执失效，外部终端输出不能代替本会话回执。

hook 不解析消息语义，不证明偏好已答全、需求摘要准确、实际模型已调用或复核已发生。
它只检查这些事件中的结构与绑定。shell、其他工具及手工操作仍可能绕过流程；worker 写入限制只覆盖列出的文件编辑工具。
没有系统隔离或不可篡改保证；同一轮里的新阶段由经理主动识别并重新路由。多会话可各持回执，项目文件变动会使相关旧回执失效。
未验证真实宿主加载、提问 UI 与模型端到端流程时，交付须明确说明。

## 本地验证

```sh
node --test scripts/test-hook.cjs
node --test scripts/test-route.cjs
node scripts/setup.cjs .
```

测试临时数据位于本 skill 目录内，skill 目录需可写。状态放在测试项目外，测试结束清理全部夹具。
test-route 若因系统临时目录 EPERM 受阻，可将 TEMP/TMP 指向 skill 内临时目录，结束后删除该目录。环境拒绝建目录或联接时保留失败证据，不降低断言。
可复制 `examples/nimbalyst/` 的四份示例作字段参考；turnId 与 promptHash 必须换成本轮真实值。
