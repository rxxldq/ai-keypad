# manager-worker-policy

[中文](README.md)

A manager and worker skill for Claude Code and Codex. It splits a large task into task cards, suggests which model should take each one, and checks the result against the real files and tests. Use it for work that needs splitting, dispatching and review. Ordinary questions and one-step edits do not need it.

## Which version to install

This project has two separate skills. Install one.

- Claude Code, Codex or both, outside Nimbalyst: install this repository.
- Inside [Nimbalyst](https://nimbalyst.com/): install the [Nimbalyst version](https://github.com/rxxldq/manager-worker-policy-nimbalyst). It needs Nimbalyst installed first.

Pick one. You do not need both.

## What it does

- Splits a large task into task cards with a goal, inputs, outputs, acceptance checks and stop conditions.
- Suggests Claude or Codex from the task risk and the usage levels you enter. High-risk tasks never drop to a weaker tier.
- Works with both providers or just one. With one, the light, main and top models of that provider split the work by risk.
- Gets a second, independent plan when the direction is open. The other model sees your own words and the background, never the manager's draft.
- Sends the result to another model for a read-only review. Findings are rated high, medium or low, with at most two rounds. Only a high finding blocks delivery.
- Turns a repeated mistake into a check or a structural fix. Existing violations may only go down, and rule files say only what to do and what to avoid.
- Ships an offline routing script. It makes no network calls and starts no model.

## Install

The repository root is the skill folder. Install Claude Code or Codex first. The router needs Node 18+ and no dependencies.

Claude Code, Windows PowerShell:

```powershell
git clone https://github.com/rxxldq/manager-worker-policy.git (Join-Path $HOME '.claude/skills/manager-worker-policy')
```

Claude Code, macOS / Linux:

```sh
git clone https://github.com/rxxldq/manager-worker-policy.git ~/.claude/skills/manager-worker-policy
```

Codex, Windows PowerShell:

```powershell
git clone https://github.com/rxxldq/manager-worker-policy.git (Join-Path $HOME '.codex/skills/manager-worker-policy')
```

Codex, macOS / Linux:

```sh
git clone https://github.com/rxxldq/manager-worker-policy.git ~/.codex/skills/manager-worker-policy
```

Without git, download the [latest release](https://github.com/rxxldq/manager-worker-policy/releases/latest), or choose Code, then Download ZIP on the GitHub page. Unzip it, name the folder manager-worker-policy and put it in the matching skills folder. Check that SKILL.md sits directly inside that folder, with no extra folder of the same name around it. Then open a new session so the host loads the skill.

## When it starts

The manager and worker split applies to large tasks only. Ordinary chat, questions and one-step edits never start it and never trigger a question. The `start` setting in `config.json` decides what happens on a large task:

- `ask`: the default, also used when the line is missing. On a large task it asks once, "Split this task between a manager and workers, or should I do it directly?" It asks once per conversation.
- `auto`: starts right away and says so in one sentence. You can say "do it directly" at any time to leave.
- `manual`: starts only when you ask for it, for example "split this up" or "act as manager".

To change it, edit the `start` line in `config.json`, for example `"start": "auto"`. What you say in the moment wins over the setting. Saying "split this up" starts it without another question, and saying "do it directly" keeps it off for the rest of the conversation.

It does not change your answer style, and it does not override your own CLAUDE.md, AGENTS.md, project rules or permissions. If they conflict, yours win.

## One provider is enough

Using both providers is the default, and a `config.json` without a `use` line means both. If you use only one, add a `use` line (or change the existing one) and leave the rest:

```json
"use": "codex"
```

`use` takes `both`, `claude` or `codex`. When the line is missing, the manager asks which providers you use and writes it for you. Once it is there, nothing is asked again, and `"use": "both"` is a valid answer. With one provider:

- The router checks only that provider's usage and models. The other provider's model names can stay empty, and `workerPreference` and `highRiskWorker` are ignored.
- The model in your current session is the manager. It plans, dispatches and accepts. The workers are other models from the same provider.
- Reviews and independent plans also use a different model from the same provider. The same model reviews only when no other model is available, and the report says so.
- The `manager` field of a task card can be left out. Naming the other provider returns HOLD.

The settings used for each risk level. Replace `<provider>` with `claude` or `codex`:

| Risk | Tier used | Setting |
|---|---|---|
| Low risk, mechanical or implementation tasks | Light | `providers.<provider>.light`, or main when it is empty |
| Medium risk, and low-risk planning or review | Main | `providers.<provider>.main` |
| High risk | Top, never downgraded, no top-tier entry evidence needed | `providers.<provider>.top` |

Example 1, Codex only. Set `use` to `codex`. You only give the Codex usage level. The output below comes from a real run:

```sh
node scripts/route.cjs examples/card.json --codex green
```

```text
READY codex gpt-6-luna | 单家模式（use=codex）：低风险的机械或实施任务使用轻档。
```

With no usage level, the output names only this provider:

```sh
node scripts/route.cjs examples/card.json
```

```text
HOLD NO_WORKER_AVAILABLE: codex 额度为 unknown，暂停新模型任务。 Next: 请用户查看 codex 额度后加 --codex green|yellow|red，或提供有效 --usage 文件。
```

Example 2, Claude only. Set `use` to `claude`. You only give the Claude usage level:

```sh
node scripts/route.cjs examples/card.json --claude green
```

```text
READY claude haiku | 单家模式（use=claude）：低风险的机械或实施任务使用轻档。
```

## How to use it

You can say things like this to the AI:

- "Act as manager on this task. Split it into task cards I can accept, then give them to Codex."
- "The direction is open. Get a plan from each side, and give the other side only my words and the background, not your draft."
- "Have another model review this change read-only. Rate problems high, medium or low, and leave out any you can't explain."
- "Plan the models by usage: Claude green, Codex yellow. Do not downgrade high-risk work."

The manager and worker rules are in [SKILL.md](SKILL.md).

Try the router from the skill root. The output below comes from a real run. It only decides who can take the task, and it does not create the files described in the example card:

```sh
node scripts/route.cjs examples/card.json --codex green
```

```text
READY codex gpt-6.1-sol | 低/中风险使用首选主力。
```

Fill in your own task with the [task card guide](references/task-card.md).

- You read your usage yourself and enter it. If you give nothing, it counts as unknown.
- `--usage usage.json` takes percentages.
- `--claude` / `--codex` overrides the final level for one side.
- `--json` returns structured output.
- Handle HOLD by following Next.
- READY means the task can be dispatched. It does not mean a model was called or the work was accepted.

For Codex, keep `--sandbox workspace-write`, use `--sandbox read-only` for read-only review, and pass the task text on standard input. On the Claude side, use the host's own subagents. The full commands and authorization limits are in [SKILL.md](SKILL.md). Models, thresholds and exit codes are in the [model guide](references/models.md).

## Switch to a new model

1. Run `codex debug models` to see which models your local Codex supports. The output is JSON, and `slug` is the model name. This was checked with codex-cli 0.177.4. If the model is missing, update Codex first. Claude aliases such as `sonnet` and `opus` follow the version selected by the host and usually need no change.
2. Open `config.json` in the skill folder and edit the matching name. Each slot takes one name, with no fallback list.

   | Setting | Tier |
   |---|---|
   | `providers.claude.main` | Main |
   | `providers.claude.top` | Top |
   | `providers.claude.light` | Light, optional |
   | `providers.codex.main` | Main |
   | `providers.codex.top` | Top |
   | `providers.codex.light` | Light, optional |

   Change only the names in the `providers` section. Keep the rest of the file as it is.

   For example, to switch Codex top from `gpt-6-astra` to `gpt-6.3-astra`, use this providers section:

   ```json
   {
     "providers": {
       "claude": { "main": "sonnet", "top": "opus", "light": "haiku" },
       "codex": { "main": "gpt-6.1-sol", "top": "gpt-6.3-astra", "light": "gpt-6-luna" }
     }
   }
   ```

3. Run the tests: `node --test scripts/test-route.cjs`.
4. Check the selected model: `node scripts/route.cjs examples/card.json --codex green`. This example card selects Codex main. To select top, use a card that meets a top-tier entry condition.
5. To switch back, restore the old name and run the tests again.

- All names must be distinct (a `light` name counts) and contain no spaces.
- An old task card whose `requestedModel` names the replaced model returns `HOLD MODEL_UNSUPPORTED`. Update the name in the card too.
- Choose the manager's model yourself in Claude Code or Codex. `config.json` does not control it. Changing top does not require changing the manager.

The script does not call models. Passing tests do not prove that your account can use the model.

### Upgrade from an older version

For a git install, follow these steps in the skill folder:

1. If you edited `config.json`, copy it outside the skill folder as a backup, then run `git checkout -- config.json` to restore it. Skip this step if you have not edited it.
2. Run `git pull`.
3. Compare with the backup and reapply your changes to the new `config.json`.
4. Run `node --test scripts/test-route.cjs`.

For a zip install, back up `config.json` first, download the latest release and overwrite the files, then follow steps 3 and 4.

Upgrading to v1.2.0 needs no change to `config.json`. An old config without `use` and `light` still works and behaves as in v1.1.0. To use one provider only, see [One provider is enough](#one-provider-is-enough).

## Where the ideas came from

The ideas on corrections and short rule files come from Lauren Tan (online name poteto):

- The talk [All Code Is Slop (Except Mine)](https://www.youtube.com/watch?v=O_zcc6Xl12g), AI Engineer, 2026-11-14.
- The open source plugin [pstack](https://github.com/cursor/plugins/tree/main/pstack), MIT license.

Three pstack skills relate to this project:

- [/correct](https://github.com/cursor/plugins/blob/main/pstack/skills/correct/SKILL.md): a repeated mistake gets an architecture fix first, then types and lint, then tests, and a written rule last. When there are already many problems, block only new ones. Delete rules that can no longer be broken. This matches the "turn a correction into a check", "old debt only shrinks" and "keep rule files short" parts here.
- [/arena](https://github.com/cursor/plugins/blob/main/pstack/skills/arena/SKILL.md): several candidates each do the same task, then the results are merged. This is close to the independent plan here.
- [/interrogate](https://github.com/cursor/plugins/blob/main/pstack/skills/interrogate/SKILL.md): a review finding counts only if it can be reproduced. This is close to the rule here: if you can't explain how a problem happens, leave it out.

The last two are similar practice. They are not sources for this project.

This project is independent work. It has no affiliation with Lauren Tan or Cursor.

## What changed

| | Before | Now | Benefit |
|---|---|---|---|
| Plans | One manager writes the plan | A large plan with open direction can get a second, independent plan | The manager merges plans that rest on different evidence |
| Review | One round plus a targeted check, no severity levels | High, medium, low, at most two rounds, only high blocks delivery | You know how to handle each finding and when to stop |
| Corrections | Fixed, then done | The same delivery adds a check or a structural fix. A written rule is the last resort | Something concrete stops the same mistake |
| Rule files | Rules, history and notices mixed | Rules only, history moved to change records | Standing rules hold only what is needed to act |

## How it differs from pstack

- pstack is a full set of engineering skills, 60 in its skills folder, for Cursor and Claude Code. This project is one skill, for Claude Code and Codex.
- pstack's /setup-pstack configures a model and a reasoning budget per role. This project suggests Claude or Codex from the task risk and the usage level you enter (green, yellow, red, unknown), and high-risk work never drops a tier.
- pstack's playbooks take the agent through the work, writing code and opening PRs. This project gives rules, task cards and dispatch suggestions, and starts no model.
- Here the manager does not write the work by default. It splits tasks, dispatches and accepts. Review is rated high, medium or low with at most two rounds, and only a high finding blocks delivery.

Pick pstack if you want a full engineering workflow where the agent writes code and opens PRs. Pick this project if you only need task splitting, dispatch suggestions and acceptance rules.

## Limits

- The script checks card structure, entry fields and usage levels. It does not understand the task and cannot stop a manual bypass. The manager still verifies risk, capability, evidence and the hashes of the files under review.
- You supply the usage levels, and the script does not update them.
- The script reads no account credentials, makes no network calls and keeps no records. You track how often you used a top-tier model. It does not check script paths either. Authorization stays with you and the host.
- If information is missing or the chosen provider's usage is unknown, the script returns HOLD with the next step. It does not guess.
- The router covers Claude and Codex only. The rules and templates can be used with other tools.
- Model names go stale. The defaults come from the author's December 2026 setup and do not mean your host supports them. Check before dispatching.
- No controlled experiment was run, so there is no claim about tokens saved or quality gained.
- It was cleaned up from a personal policy. The public router was rewritten under the same rules and is a smaller version that needs usage entered by hand.
- READY means dispatchable. The host performs model calls, file edits and publishing. This skill grants no permission to push, publish, spend money or delete.

## Customize and test

Edit `use` and the model names (including the optional `light`) in [config.json](config.json), plus workerPreference for low and medium risk, highRiskWorker for high risk, and thresholds. Models and reasoning effort are chosen separately. The two top-tier entry points, the usage fallback thresholds and the switching floor are in the [model guide](references/models.md). For model changes, see [Switch to a new model](#switch-to-a-new-model).

Test the router:

```sh
node --test scripts/test-route.cjs
```

Check both READMEs for banned phrasing and broken relative links:

```sh
node scripts/check-readme.cjs
```

Rules are in [policy.md](references/policy.md), the independent plan template in [plan-card.md](references/plan-card.md), and the review template in [review-card.md](references/review-card.md).

See [CHANGELOG.md](CHANGELOG.md) for release history.

## License

MIT. The full text is in [LICENSE](LICENSE). The review card template is adapted from agent-cast (MIT, https://github.com/KKKKhazix/khazix-skills/tree/main/agent-cast). Its license text is in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
