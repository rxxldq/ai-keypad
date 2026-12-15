# 模型与额度

当前模型名称以 [config.json](../config.json) 为准。下表列出配置项。使用前核对宿主支持情况。

| 档位 | Claude | Codex | 用途 |
|---|---|---|---|
| 主力 | `providers.claude.main` | `providers.codex.main` | 规划、实现、调试、分析和通常审查 |
| 轻档，可选 | `providers.claude.light` | `providers.codex.light` | 低风险的机械和实施任务；两家都用时只在 `requestedModel` 指定时使用，只用一家时自动选用，没填就用主力 |
| 顶档，默认关闭 | `providers.claude.top` | `providers.codex.top` | 下面两个入口；只用一家时高风险直接用 |

两家都用时，低/中风险首选 Codex 主力，高风险固定 Claude 主力。可在配置改供应商偏好；风险和能力仍须经理判断。用户明确指定模型优先，不自动替换。经理角色的模型由用户或宿主选择，脚本不会更改当前会话。

## 顶档只有两个入口

1. 主力确有能力失败证据：目标清楚、材料齐全、已合理尝试，且证据显示需要更强判断。先排除环境、权限、登录、额度、工具不支持和材料缺失。填 `topTrigger=capability-failure` 和非空 `failureEvidence`，经理核实证据。
2. 冻结候选后的整体最后检查：原件对照、原生检查、主力实现及通常独立审查已通过。填 `topTrigger=final-review`、`checksPassed=true` 和真实 64 位十六进制 `candidateSha256`，经理核对实际候选。

任务叫规划、架构、高风险、审查或返工都不自动获得顶档。顶档不能用来弥补额度不足。指定顶档名称同样受入口限制。

`tier=top` 默认用 `manager` 所在供应商的顶档，未填 manager 时两家都用为 Claude，只用一家为这一家；明确 requestedModel 时用该名称所属供应商。顶档入口成立后，供应商 green 可放行；yellow 仅 risk=high 放行，low/medium 返回 HOLD TOP_TIER_UNAVAILABLE，等待额度回到 green 后在任务边界重跑，或改用主力。red 或 unknown 就 HOLD，不跨供应商替代；requestedModel 指定顶档时同样适用。

一次整体交付候选默认最多一次顶档最后检查，只选一位 reviewer。只传必要源材料、约束、候选与哈希、已验项目和未决问题，不让顶档做机械修复或复述日志。经理负责跟踪使用次数；脚本不写文件，不会记忆上次 READY。新缺陷证明仍需顶档时，经理记录具体原因后安排。

## 只用一家

`use` 为 `claude` 或 `codex` 时只看这一家的额度和模型。另一家的模型名可以不填或不合法，`workerPreference`、`highRiskWorker` 被忽略，usage 输出仍有两家字段但另一家不参与判断。经理是用户当前会话，脚本不选。

| 任务 | 选用 |
|---|---|
| 低风险，kind 为 mechanical 或 implementation | 轻档；没填 `light` 就用主力 |
| 中风险，以及低风险的 planning、review | 主力 |
| 高风险 | 顶档，不降档，不需要 `topTrigger` |

- 明确写 `tier=top` 的低/中风险卡仍须满足上面两个顶档入口和额度限制；高风险卡写 `tier=top` 不另要证据。
- `requestedModel` 照旧优先。指定另一家的模型返回 HOLD MODEL_UNSUPPORTED，提示改 `use` 或改卡。`manager` 写了另一家返回 HOLD CARD_INVALID，省略时默认这一家。
- green、yellow 可派，高风险 yellow 也可派。red、unknown 返回 HOLD：高风险为 HIGH_RISK_WAIT，其余为 NO_WORKER_AVAILABLE，按 Next 等待或提供这一家的档位。

## 模型与推理强度分开选

先满足模型入口，再按任务选强度。降低强度不能作为扩大顶档调用的理由。Codex 顶档默认 medium；边界清楚、非高风险且非整体最后检查的单点判断可选 low。high、xhigh、max 应写明为什么需要更多判断，明确困难任务可从合适强度开始，不逐档付费重跑。

Codex 主力保留主力强度设置，不凭其他模型的旧比较降强度。Claude 不照搬 Codex 的强度名称。用户指定的强度不可替换；宿主不支持就停下报告。经理在派发正文写清强度与理由，用宿主对应参数传入；公开路由只返回模型，不选择或验证强度。

同一任务不自动换模型或强度，高风险不因额度紧张降低强度。比较总任务成本时分别看成功率、返工、总 token、缓存、时间、订阅额度和现金；没有对照数据就不作效果承诺。

## 换新模型

1. 运行 `codex debug models` 查看本机支持的模型。输出是 JSON，`slug` 就是模型名；在 codex-cli 0.177.4 上核对过。列表里没有就先更新 Codex。Claude 的别名跟随宿主版本，一般不用改。
2. 只改 [config.json](../config.json) 中对应的配置项，位置见开头表格。每个位置只填一个名字，没有备用列表；所有名字（填了的 `light` 也算）须互不重复且无空白。
3. 运行 `node --test scripts/test-route.cjs`。
4. 运行 `node scripts/route.cjs examples/card.json --codex green` 核对选中的模型。这条示例卡走 Codex 主力，顶档须用满足顶档入口的卡。
5. 换回旧模型时，把名字改回去，再跑测试。

顶档只放该供应商最新一代里最高的模型，旧一代不作为顶档的备用。低于顶档系列的模型不算顶档；顶档不可用时返回 HOLD，不拿主力顶替。经理用什么模型由用户在宿主里单独选，不跟着顶档换，也不必用顶档。

旧任务卡的 `requestedModel` 若仍是被换掉的名字，会返回 `HOLD MODEL_UNSUPPORTED`，须一起修改。脚本不调用模型，测试通过不代表账号可用。完整示例和升级步骤见 [README](../README.md#换新模型)。

## 额度三档与回落

百分数表示已用比例，h5 是 5 小时窗口，d7 是 7 天窗口。判定先看 red，再看 yellow，否则 green。

| 档位 | 进入条件 | 新任务安排 |
|---|---|---|
| green | 5h < 60% 且 7d < 70% | 正常分工 |
| yellow | 5h ≥ 60% 或 7d ≥ 70%，且未达 red | 低/中风险主力优先另一家 green；否则仍用首选。顶档须满足入口且仅高风险放行；低/中风险 HOLD |
| red | 5h ≥ 85% 或 7d ≥ 90% | 不接新模型任务，保留在手任务；高风险或指定模型等待 |
| unknown | 无有效数据 | 不猜 green；可用另一家已知主力时按规则安排，否则 HOLD |

| 上次档位 | 回落条件 |
|---|---|
| yellow 回 green | 5h < 50% 且 7d < 60% |
| red 回 yellow | 5h < 75% 且 7d < 80% |

有 previous 时使用滞回；恰好等于回落阈值不回落。red 先回 yellow；下次由调用者携带该结果，再判断是否回 green。脚本不保存状态。

只在任务边界查看额度。一个任务从开始到验收用同一执行者；高风险不因额度降档、不跨供应商。低/中风险改派也须有明确验收、可验证且能力匹配，简短交接目标、已完成、剩余工作和验收，不交整段历史。确实遇到额度耗尽时停下处理，不能趁机静默改派。

## 输入、决策顺序与命令

用用户查看后提供的档位，或显式提供 usage 文件。脚本不联网、不读取凭据或自动抓取额度。无数据、旧快照或无法确认新鲜度时按 unknown；文件数值不合法或缺失也是 unknown。建议只使用任务边界刚查看的数据。usage 格式：

```json
{
  "claude": { "h5": 35, "d7": 20, "previous": "green" },
  "codex": { "h5": 60, "d7": 30, "previous": "yellow" }
}
```

previous 可省略；合法值 green、yellow、red。命令行 `--claude` / `--codex` 优先于文件，直接指定最终档位。

```sh
node scripts/route.cjs examples/card.json --usage usage.json --claude green --json
```

顺序是：卡结构 → 配置 → 只用一家时检查 manager → 既有脚本 → 指定模型 → 顶档入口与额度限制（green 放行；yellow 仅高风险放行，低/中风险 HOLD TOP_TIER_UNAVAILABLE；red/unknown HOLD）→ 高风险主力 → 低/中风险主力额度选择。指定顶档也须通过顶档限制；配置缺字段或非法为 HOLD CONFIG_INVALID。

低/中风险主力先看 workerPreference：green 用首选；yellow 且另一家 green 时改派，否则仍用首选；red/unknown 且另一家 green/yellow 时改派；两家均 red/unknown 就 HOLD。高风险仅用 highRiskWorker 主力，red/unknown 就 HOLD。

卡结构错返回 CARD_INVALID，未知模型返回 MODEL_UNSUPPORTED，指定模型不可用返回 REQUESTED_MODEL_UNAVAILABLE，顶档缺证据返回 TOP_TIER_NOT_JUSTIFIED，顶档不可用返回 TOP_TIER_UNAVAILABLE，高风险等待返回 HIGH_RISK_WAIT，其余不可用返回 NO_WORKER_AVAILABLE。requestedModel 为主力却同时 tier=top 也是卡冲突。既有脚本优先于模型要求和额度，但仍须合法任务卡与配置。

READY 退出码 0，HOLD 退出码 2，用法错误、文件无法读取或 JSON 语法错误退出码 1。`--json` 的决策结果含 status、code、provider、model、reason、next、usage；脚本路径还含 executor=script，provider=script、model=null。脚本不验证 existingScript 是否存在或安全，经理须核对后执行。

config 的 `use` 可选 both / claude / codex，缺省为 both。没有 `use` 表示还没问过用哪几家，写了（包括 both）就不再问；`start` 可选 ask / auto / manual，缺省为 ask，只决定何时启用，不影响路由，其他值 HOLD CONFIG_INVALID；`light` 可选，没填视为没有轻档。thresholds 含 yellow、red、yellowRecovery、redRecovery，每项含 h5/d7。各窗口须满足 yellowRecovery < yellow ≤ redRecovery < red，数值限 0–100；启用的模型名（含填了的 `light`）须非空、无空白且互不重复，只用一家时只检查这一家。workerPreference 和 highRiskWorker 仅 claude/codex，只用一家时忽略。修改配置后运行 `node --test scripts/test-route.cjs`。
