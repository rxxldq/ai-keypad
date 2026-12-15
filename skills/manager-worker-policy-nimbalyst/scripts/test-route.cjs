'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const path = require('node:path');
const fs = require('node:fs');
const os = require('node:os');
const { decide, levelFor } = require('./route.cjs');
// Tests build their own config, so editing the shipped `use` does not affect them.
const shipped = require('../config.json');
const config = { ...JSON.parse(JSON.stringify(shipped)), use: 'both' };
const M = {
  claudeMain: config.providers.claude.main, claudeTop: config.providers.claude.top,
  codexMain: config.providers.codex.main, codexTop: config.providers.codex.top
};
const example = require('../examples/card.json');
const clone = value => JSON.parse(JSON.stringify(value));
const card = changes => ({ ...clone(example), ...changes });
const choose = (changes = {}, claude = 'green', codex = 'green', cfg = config) =>
  decide(card(changes), cfg, {}, { claude, codex });
const frozen = { tier: 'top', topTrigger: 'final-review', checksPassed: true, candidateSha256: 'a'.repeat(64) };
const failure = { tier: 'top', topTrigger: 'capability-failure', failureEvidence: '原件齐全、工具正常，主力合理尝试和一次定向修复后仍无法满足边界案例。' };

test('卡结构：逐项列出错误及改法，优先于脚本与额度', () => {
  const answer = decide({ existingScript: 'reuse.cjs' }, config);
  assert.equal(answer.code, 'CARD_INVALID');
  for (const field of ['id', 'goal', 'risk', 'kind', 'inputs', 'outputs', 'acceptance', 'stopConditions']) {
    assert.match(answer.reason, new RegExp(field));
  }
  assert.match(answer.next, /修改/);
  for (const value of [null, [], 'card']) assert.equal(decide(value).code, 'CARD_INVALID');
});

test('必填数组、非空条目、实施输出和各类任务', () => {
  for (const field of ['id', 'goal']) assert.equal(choose({ [field]: ' ' }).code, 'CARD_INVALID');
  for (const field of ['inputs', 'outputs', 'acceptance', 'stopConditions']) {
    for (const value of [null, undefined, 'x', [1], [' ']]) {
      assert.equal(choose({ [field]: value }).code, 'CARD_INVALID', field);
    }
  }
  for (const field of ['acceptance', 'stopConditions', 'outputs']) assert.equal(choose({ [field]: [] }).code, 'CARD_INVALID');
  assert.equal(choose({ inputs: [] }).status, 'READY');
  assert.equal(choose({ kind: 'mechanical', outputs: [] }).code, 'CARD_INVALID');
  for (const kind of ['planning', 'review']) assert.equal(choose({ kind, outputs: [] }).status, 'READY');
  for (const change of [{ risk: 'urgent' }, { kind: 'write' }, { manager: 'other' }, { tier: 'main' },
    { topTrigger: 'other' }, { checksPassed: 'true' }, { requestedModel: '' }]) assert.equal(choose(change).code, 'CARD_INVALID');
  for (const field of ['existingScript', 'requestedModel', 'failureEvidence', 'candidateSha256']) {
    assert.equal(choose({ [field]: 123 }).code, 'CARD_INVALID');
  }
});

test('配置缺失、非法值、重复名称与错序阈值均 HOLD', () => {
  for (const value of [null, {}, []]) assert.equal(choose({}, 'green', 'green', value).code, 'CONFIG_INVALID');
  for (const provider of ['claude', 'codex']) for (const tier of ['main', 'top']) {
    const cfg = clone(config);
    delete cfg.providers[provider][tier];
    assert.equal(choose({}, 'green', 'green', cfg).code, 'CONFIG_INVALID');
    cfg.providers[provider][tier] = 'bad model';
    assert.equal(choose({}, 'green', 'green', cfg).code, 'CONFIG_INVALID');
  }
  for (const field of ['workerPreference', 'highRiskWorker']) {
    const cfg = clone(config);
    cfg[field] = 'other';
    assert.equal(choose({}, 'green', 'green', cfg).code, 'CONFIG_INVALID');
  }
  for (const group of Object.keys(config.thresholds)) for (const window of ['h5', 'd7']) {
    const cfg = clone(config);
    delete cfg.thresholds[group][window];
    assert.equal(choose({}, 'green', 'green', cfg).code, 'CONFIG_INVALID');
    cfg.thresholds[group][window] = 101;
    assert.equal(choose({}, 'green', 'green', cfg).code, 'CONFIG_INVALID');
  }
  const duplicate = clone(config);
  duplicate.providers.codex.main = duplicate.providers.claude.main;
  assert.equal(choose({}, 'green', 'green', duplicate).code, 'CONFIG_INVALID');
  const disorder = clone(config);
  disorder.thresholds.yellow.h5 = disorder.thresholds.red.h5;
  assert.equal(choose({}, 'green', 'green', disorder).code, 'CONFIG_INVALID');
});

test('既有脚本优先于指定模型、顶档、高风险与未知额度，不执行脚本', () => {
  const answer = choose({ existingScript: 'tools/reuse.cjs', requestedModel: 'unsupported', tier: 'top', risk: 'high' }, 'unknown', 'red');
  assert.equal(answer.status, 'READY');
  assert.equal(answer.executor, 'script');
  assert.equal(answer.provider, 'script');
  assert.equal(answer.model, null);
  assert.equal(choose({ existingScript: ' ' }).provider, 'codex');
});

test('指定模型：四个名称、不可替换、主力和顶档冲突', () => {
  assert.equal(choose({ requestedModel: 'unsupported' }).code, 'MODEL_UNSUPPORTED');
  for (const provider of ['claude', 'codex']) {
    for (const tier of ['main', 'top']) {
      const changes = { ...(tier === 'top' ? failure : {}), requestedModel: config.providers[provider][tier] };
      for (const available of ['green', 'yellow']) {
        const answer = choose({ ...changes, ...(tier === 'top' ? { risk: 'high' } : {}) }, available, available);
        assert.equal(answer.provider, provider);
        assert.equal(answer.model, changes.requestedModel);
      }
      for (const unavailable of ['red', 'unknown']) {
        const answer = choose(changes, provider === 'claude' ? unavailable : 'green', provider === 'codex' ? unavailable : 'green');
        assert.equal(answer.code, 'REQUESTED_MODEL_UNAVAILABLE');
        if (unavailable === 'unknown') assert.match(answer.next, new RegExp(`--${provider}`));
      }
    }
  }
  assert.equal(choose({ requestedModel: M.claudeTop }).code, 'TOP_TIER_NOT_JUSTIFIED');
  assert.equal(choose({ requestedModel: M.claudeMain, tier: 'top' }).code, 'CARD_INVALID');
  assert.equal(choose({ requestedModel: M.codexMain, risk: 'high' }).provider, 'codex');
});

test('顶档仅两个入口，冻结检查须布尔通过与 64 位十六进制', () => {
  for (const changes of [{ tier: 'top' }, { ...failure, failureEvidence: '' }, { ...failure, failureEvidence: ' ' },
    { ...frozen, checksPassed: false }, { ...frozen, candidateSha256: '' }, { ...frozen, candidateSha256: 'a'.repeat(63) },
    { ...frozen, candidateSha256: 'g'.repeat(64) }, { ...frozen, candidateSha256: 'a'.repeat(65) }]) {
    assert.equal(choose(changes).code, 'TOP_TIER_NOT_JUSTIFIED');
  }
  for (const changes of [failure, frozen, { ...frozen, candidateSha256: 'ABCDEF01'.repeat(8) }]) {
    assert.equal(choose(changes).model, M.claudeTop);
    assert.equal(choose({ ...changes, manager: undefined }).model, M.claudeTop);
    assert.equal(choose({ ...changes, manager: 'codex' }).model, M.codexTop);
    assert.equal(choose({ ...changes, risk: 'high' }, 'yellow', 'red').status, 'READY');
    for (const level of ['red', 'unknown']) {
      const answer = choose(changes, level, 'green');
      assert.equal(answer.code, 'TOP_TIER_UNAVAILABLE');
      if (level === 'unknown') assert.match(answer.next, /--claude/);
    }
  }
  // Explicit model selects its own provider even when manager names the other.
  assert.equal(choose({ ...frozen, manager: 'claude', requestedModel: M.codexTop }).provider, 'codex');
});

test('顶档 green 放行全部风险，yellow 仅高风险；指定顶档遵守相同限制', () => {
  for (const provider of ['claude', 'codex']) for (const entry of [failure, frozen]) {
    for (const explicit of [false, true]) for (const level of ['green', 'yellow']) {
      for (const risk of ['low', 'medium', 'high']) {
        const changes = { ...entry, risk, manager: provider };
        if (explicit) {
          delete changes.tier;
          changes.manager = provider === 'claude' ? 'codex' : 'claude';
          changes.requestedModel = config.providers[provider].top;
        }
        const answer = choose(changes, provider === 'claude' ? level : 'green', provider === 'codex' ? level : 'green');
        const context = [provider, entry.topTrigger, explicit, level, risk].join(' ');
        if (level === 'green' || risk === 'high') {
          assert.equal(answer.status, 'READY', context);
          assert.equal(answer.code, 'READY', context);
          assert.equal(answer.provider, provider, context);
          assert.equal(answer.model, config.providers[provider].top, context);
          assert.match(answer.reason, new RegExp(level), context);
          if (level === 'yellow') assert.match(answer.reason, /高风险/, context);
          else assert.doesNotMatch(answer.reason, /yellow/, context);
        } else {
          assert.equal(answer.status, 'HOLD', context);
          assert.equal(answer.code, 'TOP_TIER_UNAVAILABLE', context);
          assert.equal(answer.provider, null, context);
          assert.equal(answer.model, null, context);
          assert.match(answer.reason, /yellow.*顶档只留给高风险任务/, context);
          assert.match(answer.next, /green.*任务边界重跑.*或改用主力/, context);
        }
      }
    }
  }
});

test('高风险使用配置指定主力，yellow 放行，red/unknown 等待', () => {
  for (const level of ['green', 'yellow']) assert.equal(choose({ risk: 'high' }, level, 'green').model, M.claudeMain);
  for (const level of ['red', 'unknown']) {
    const answer = choose({ risk: 'high' }, level, 'green');
    assert.equal(answer.code, 'HIGH_RISK_WAIT');
    if (level === 'unknown') assert.match(answer.next, /--claude/);
  }
  const cfg = clone(config);
  cfg.highRiskWorker = 'codex';
  assert.equal(choose({ risk: 'high' }, 'red', 'yellow', cfg).model, M.codexMain);
});

test('低/中风险两家全部额度组合与反向首选', () => {
  const all = ['green', 'yellow', 'red', 'unknown'];
  for (const risk of ['low', 'medium']) for (const preferred of ['claude', 'codex']) {
    const cfg = clone(config);
    cfg.workerPreference = preferred;
    const other = preferred === 'claude' ? 'codex' : 'claude';
    for (const first of all) for (const second of all) {
      const usage = { [preferred]: first, [other]: second };
      const answer = decide(card({ risk }), cfg, {}, usage);
      let expected;
      if (first === 'green') expected = preferred;
      else if (first === 'yellow') expected = second === 'green' ? other : preferred;
      else if (['green', 'yellow'].includes(second)) expected = other;
      else expected = null;
      assert.equal(answer.provider, expected, `${risk} ${preferred} ${first}/${second}`);
      assert.equal(answer.code, expected ? 'READY' : 'NO_WORKER_AVAILABLE');
      if (!expected && (first === 'unknown' || second === 'unknown')) assert.match(answer.next, /查看.*额度后加 --/);
    }
  }
});

test('额度进入阈值：59/60、85、70、90 与百分数边界', () => {
  for (const [h5, d7, expected] of [[0, 0, 'green'], [59, 69, 'green'], [60, 0, 'yellow'],
    [84, 89, 'yellow'], [85, 0, 'red'], [0, 70, 'yellow'], [0, 90, 'red'], [100, 100, 'red']]) {
    assert.equal(levelFor({ h5, d7 }), expected, `${h5}/${d7}`);
  }
  for (const sample of [undefined, {}, null, [], { h5: 1 }, { d7: 1 }, { h5: '35', d7: 20 },
    { h5: -1, d7: 20 }, { h5: 101, d7: 20 }, { h5: NaN, d7: 20 }, { h5: 1, d7: Infinity },
    { h5: 1, d7: -1 }, { h5: 1, d7: 101 }, { h5: 1, d7: 1, previous: 'unknown' }]) {
    assert.equal(levelFor(sample), 'unknown');
  }
});

test('滞回：回落须两窗口都严格低于阈值；red 先回 yellow', () => {
  for (const [h5, d7, expected] of [[49, 59, 'green'], [50, 59, 'yellow'], [49, 60, 'yellow'],
    [59, 69, 'yellow'], [85, 0, 'red'], [0, 90, 'red']]) {
    assert.equal(levelFor({ h5, d7, previous: 'yellow' }), expected);
  }
  for (const [h5, d7, expected] of [[74, 79, 'yellow'], [75, 79, 'red'], [74, 80, 'red'],
    [0, 0, 'yellow'], [85, 0, 'red'], [0, 90, 'red']]) {
    assert.equal(levelFor({ h5, d7, previous: 'red' }), expected);
  }
  assert.equal(levelFor({ h5: 49.99, d7: 59.99, previous: 'yellow' }), 'green');
  assert.equal(levelFor({ h5: 74.99, d7: 79.99, previous: 'red' }), 'yellow');
});

test('使用配置阈值和模型，不修改输入；直接档位优先', () => {
  const cfg = clone(config);
  cfg.thresholds.yellow.h5 = 65;
  cfg.providers.codex.main = 'custom-main';
  const usage = { claude: { h5: 0, d7: 0 }, codex: { h5: 60, d7: 0 } };
  const before = JSON.stringify({ cfg, usage, example });
  assert.equal(decide(example, cfg, usage).model, 'custom-main');
  assert.equal(decide(example, config, usage).provider, 'claude');
  const override = decide(example, config, usage, { codex: 'green' });
  assert.equal(override.provider, 'codex');
  assert.deepEqual(override.usage, { claude: 'green', codex: 'green' });
  assert.equal(decide(example, config).code, 'NO_WORKER_AVAILABLE');
  assert.equal(JSON.stringify({ cfg, usage, example }), before);
  for (const field of ['status', 'code', 'provider', 'model', 'reason', 'next', 'usage']) assert.ok(Object.hasOwn(override, field));
});

const root = path.join(__dirname, '..');
// The CLI runs from a copy next to a constructed config.json, so the shipped `use` never matters.
const installs = [];
process.on('exit', () => { for (const dir of installs) fs.rmSync(dir, { recursive: true, force: true }); });
function install(cfg) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'route-cli-'));
  installs.push(dir);
  fs.mkdirSync(path.join(dir, 'scripts'));
  fs.copyFileSync(path.join(__dirname, 'route.cjs'), path.join(dir, 'scripts', 'route.cjs'));
  fs.writeFileSync(path.join(dir, 'config.json'), JSON.stringify(cfg));
  return path.join(dir, 'scripts', 'route.cjs');
}
const cliFor = cfg => {
  const script = install(cfg);
  return (args, input) => {
    const child = spawnSync(process.execPath, [script, ...args], { cwd: root, encoding: 'utf8', input });
    assert.ifError(child.error); // Never skip or weaken subprocess checks when the sandbox denies them.
    assert.doesNotMatch(child.stderr, /\n\s+at /);
    return child;
  };
};
const cli = cliFor(config);

test('CLI：READY=0、HOLD=2、JSON 一行及 README 示例真实输出', () => {
  const ready = cli(['examples/card.json', '--codex', 'green']);
  assert.equal(ready.status, 0);
  assert.equal(ready.stdout, `READY codex ${M.codexMain} | 低/中风险使用首选主力。\n`);
  assert.equal(ready.stderr, '');
  const hold = cli(['examples/card.json']);
  assert.equal(hold.status, 2);
  assert.match(hold.stdout, /^HOLD NO_WORKER_AVAILABLE: .* Next: .*--claude.*--codex.*\n$/);
  const invalid = cli(['config.json', '--json']);
  assert.equal(invalid.status, 2);
  assert.equal(JSON.parse(invalid.stdout).code, 'CARD_INVALID');
  const json = cli(['examples/card.json', '--claude', 'green', '--codex', 'red', '--json']);
  assert.equal(json.status, 0);
  const answer = JSON.parse(json.stdout);
  assert.equal(answer.provider, 'claude');
  assert.equal(json.stdout.trim().split('\n').length, 1);
});

test('CLI：用法、缺文件与非法 JSON=1，无堆栈', () => {
  for (const args of [[], ['examples/card.json', '--bad'], ['examples/card.json', '--codex'],
    ['examples/card.json', '--claude', 'unknown'], ['examples/card.json', '--usage'],
    ['examples/card.json', 'config.json'], ['examples/card.json', '--json', '--json'],
    ['missing-card.json'], ['examples/card.json', '--usage', 'missing-usage.json'], ['README.md']]) {
    const answer = cli(args);
    assert.equal(answer.status, 1, args.join(' '));
    assert.match(answer.stderr, /错误：.*\n用法：/);
    assert.equal(answer.stdout, '');
  }
});

test('CLI：读取真实额度 JSON 文件及命令行覆盖', t => {
  const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'route-test-'));
  t.after(() => fs.rmSync(temp, { recursive: true, force: true }));
  const usageFile = path.join(temp, 'usage.json');
  for (const [usage, options, provider] of [
    [{ claude: { h5: 35, d7: 20, previous: 'green' }, codex: { h5: 85, d7: 20 } }, [], 'claude'],
    [{ claude: { h5: 35, d7: 20 }, codex: { h5: 60, d7: 20, previous: 'yellow' } }, ['--codex', 'green'], 'codex'],
    [{ claude: { h5: 'bad', d7: 20 }, codex: { h5: 1 } }, [], null]
  ]) {
    fs.writeFileSync(usageFile, JSON.stringify(usage));
    const child = cli(['examples/card.json', '--usage', usageFile, '--json', ...options]);
    assert.equal(child.status, provider ? 0 : 2, child.stderr);
    assert.equal(JSON.parse(child.stdout).provider, provider);
  }
});

test('CLI：缺字段配置 HOLD，配置读取或 JSON 语法错误为 1，无堆栈', t => {
  const temp = fs.mkdtempSync(path.join(os.tmpdir(), 'route-test-'));
  t.after(() => fs.rmSync(temp, { recursive: true, force: true }));
  for (const [index, [source, mode, expected]] of [
    ['{}', 'config', 2], ['broken', 'config', 1], ['', 'missing-config', 1], ['broken', 'usage', 1]
  ].entries()) {
    const fixture = path.join(temp, String(index));
    fs.mkdirSync(path.join(fixture, 'scripts'), { recursive: true });
    const script = path.join(fixture, 'scripts', 'route.cjs');
    fs.copyFileSync(path.join(__dirname, 'route.cjs'), script);
    if (mode !== 'missing-config') {
      fs.writeFileSync(path.join(fixture, 'config.json'), mode === 'config' ? source : JSON.stringify(config));
    }
    const options = [];
    if (mode === 'usage') {
      const usageFile = path.join(fixture, 'usage.json');
      fs.writeFileSync(usageFile, source);
      options.push('--usage', usageFile);
    }
    const child = spawnSync(process.execPath, [script, path.resolve(root, 'examples/card.json'), '--json', ...options],
      { cwd: root, encoding: 'utf8' });
    assert.ifError(child.error);
    assert.equal(child.status, expected, child.stderr);
    assert.doesNotMatch(child.stderr, /\n\s+at /);
    if (expected === 2) assert.equal(JSON.parse(child.stdout).code, 'CONFIG_INVALID');
    else {
      assert.match(child.stderr, /错误：/);
      assert.equal(child.stdout, '');
    }
  }
});

// ---- use=claude / use=codex (single provider) and light tier ----
const all = ['green', 'yellow', 'red', 'unknown'];
const lightName = provider => `${provider}-light-model`;
const withLight = cfg => {
  const copy = clone(cfg);
  for (const provider of ['claude', 'codex']) copy.providers[provider].light = lightName(provider);
  return copy;
};
const only = (use, cfg = config) => ({ ...withLight(cfg), use });
const otherOf = use => (use === 'claude' ? 'codex' : 'claude');
const usageOf = (use, level, other = 'unknown') => ({ [use]: level, [otherOf(use)]: other });

test('旧配置（无 use、无 light）可用，结果与 use=both 相同', () => {
  const old = clone(config);
  delete old.use;
  for (const provider of ['claude', 'codex']) delete old.providers[provider].light;
  for (const risk of ['low', 'medium', 'high']) for (const kind of ['implementation', 'planning', 'review', 'mechanical']) {
    for (const first of all) for (const second of all) {
      const changes = { risk, kind, outputs: ['out.md'] };
      assert.deepEqual(decide(card(changes), old, {}, { claude: first, codex: second }),
        decide(card(changes), config, {}, { claude: first, codex: second }));
    }
  }
});

test('use=both：加了 light 不改变任何选择，light 只能由 requestedModel 指定', () => {
  const lit = withLight({ ...config, use: 'both' });
  for (const preferred of ['claude', 'codex']) for (const risk of ['low', 'medium', 'high']) {
    for (const kind of ['implementation', 'planning', 'review', 'mechanical']) for (const first of all) for (const second of all) {
      const base = clone(config);
      base.workerPreference = preferred;
      const withLights = clone(lit);
      withLights.workerPreference = preferred;
      const changes = { risk, kind, outputs: ['out.md'] };
      assert.deepEqual(decide(card(changes), withLights, {}, { claude: first, codex: second }),
        decide(card(changes), base, {}, { claude: first, codex: second }));
    }
  }
  for (const provider of ['claude', 'codex']) {
    const answer = decide(card({ requestedModel: lightName(provider) }), lit, {}, { claude: 'green', codex: 'green' });
    assert.equal(answer.provider, provider);
    assert.equal(answer.model, lightName(provider));
    const down = decide(card({ requestedModel: lightName(provider) }), lit, {}, usageOf(provider, 'red', 'green'));
    assert.equal(down.code, 'REQUESTED_MODEL_UNAVAILABLE');
    assert.equal(decide(card({ requestedModel: lightName(provider), tier: 'top' }), lit, {}, { claude: 'green', codex: 'green' }).code, 'CARD_INVALID');
  }
  assert.equal(decide(card({ requestedModel: lightName('codex') }), config, {}, { claude: 'green', codex: 'green' }).code, 'MODEL_UNSUPPORTED');
});

test('use 只接受 both / claude / codex', () => {
  for (const value of ['', 'Codex', 'all', 1, null, ['codex']]) {
    const cfg = clone(config);
    cfg.use = value;
    const answer = decide(card(), cfg, {}, { claude: 'green', codex: 'green' });
    assert.equal(answer.code, 'CONFIG_INVALID', String(value));
    assert.match(answer.reason, /use/);
  }
});

test('light 校验：非空、无空白、与其他名称不重复；没填视为没有', () => {
  for (const value of ['', ' ', 'bad name', 5, null]) {
    const cfg = withLight(config);
    cfg.providers.codex.light = value;
    assert.equal(decide(card(), cfg, {}, { claude: 'green', codex: 'green' }).code, 'CONFIG_INVALID', String(value));
  }
  for (const [provider, other, tier] of [['codex', 'codex', 'main'], ['codex', 'claude', 'main'], ['claude', 'claude', 'top'], ['claude', 'codex', 'top']]) {
    const cfg = withLight(config);
    cfg.providers[provider].light = cfg.providers[other][tier];
    assert.equal(decide(card(), cfg, {}, { claude: 'green', codex: 'green' }).code, 'CONFIG_INVALID', `${provider} light = ${other} ${tier}`);
  }
  const twin = withLight(config);
  twin.providers.claude.light = twin.providers.codex.light;
  assert.equal(decide(card(), twin, {}, { claude: 'green', codex: 'green' }).code, 'CONFIG_INVALID');
  const reason = decide(card(), twin, {}, {}).reason;
  assert.doesNotMatch(reason, /四个/);
});

for (const use of ['claude', 'codex']) {
  const model = tier => config.providers[use][tier];
  const run = (changes, level, cfg = only(use), other = 'unknown') =>
    decide(card(changes), cfg, {}, usageOf(use, level, other));

  test(`use=${use}：风险 x 类型 x 额度全组合`, () => {
    const kinds = ['implementation', 'planning', 'review', 'mechanical'];
    for (const risk of ['low', 'medium', 'high']) for (const kind of kinds) for (const level of all) for (const other of all) {
      const answer = run({ risk, kind, outputs: ['out.md'] }, level, only(use), other);
      const context = `${use} ${risk} ${kind} ${level} other=${other}`;
      let expected;
      if (risk === 'high') expected = model('top');
      else if (risk === 'medium' || ['planning', 'review'].includes(kind)) expected = model('main');
      else expected = lightName(use);
      if (['green', 'yellow'].includes(level)) {
        assert.equal(answer.status, 'READY', context);
        assert.equal(answer.provider, use, context);
        assert.equal(answer.model, expected, context);
        if (risk === 'high') assert.match(answer.reason, /高风险/, context);
      } else {
        assert.equal(answer.status, 'HOLD', context);
        assert.equal(answer.code, risk === 'high' ? 'HIGH_RISK_WAIT' : 'NO_WORKER_AVAILABLE', context);
        assert.equal(answer.provider, null, context);
        assert.doesNotMatch(answer.reason + answer.next, new RegExp(otherOf(use) + '|另一家'), context);
        if (level === 'unknown') assert.match(answer.next, new RegExp('--' + use), context);
      }
      assert.deepEqual(Object.keys(answer.usage).sort(), ['claude', 'codex'], context);
    }
  });

  test(`use=${use}：没有 light 就用主力；high 不需要 topTrigger`, () => {
    const noLight = clone(only(use));
    delete noLight.providers[use].light;
    assert.equal(run({ risk: 'low', kind: 'implementation' }, 'green', noLight).model, model('main'));
    assert.equal(run({ risk: 'low', kind: 'mechanical' }, 'green', noLight).model, model('main'));
    const answer = run({ risk: 'high' }, 'yellow');
    assert.equal(answer.model, model('top'));
    assert.equal(run({ risk: 'high', tier: 'top' }, 'green').model, model('top'));
  });

  test(`use=${use}：另一家模型名没填、非法或重复都不报错；workerPreference / highRiskWorker 被忽略`, () => {
    const other = otherOf(use);
    for (const mutate of [
      cfg => { delete cfg.providers[other]; },
      cfg => { cfg.providers[other] = {}; },
      cfg => { cfg.providers[other] = { main: 'bad name', top: '', light: 7 }; },
      cfg => { cfg.providers[other].main = cfg.providers[use].main; },
      cfg => { delete cfg.workerPreference; delete cfg.highRiskWorker; },
      cfg => { cfg.workerPreference = 'nobody'; cfg.highRiskWorker = 'nobody'; }
    ]) {
      const cfg = only(use);
      mutate(cfg);
      for (const risk of ['low', 'medium', 'high']) {
        const answer = run({ risk }, 'green', cfg);
        assert.equal(answer.status, 'READY', JSON.stringify(answer));
        assert.equal(answer.provider, use);
      }
      assert.equal(run({}, 'green', cfg, 'red').status, 'READY');
    }
    // The same breakage still fails for use=both and for the used provider.
    const broken = { ...only(use), use: 'both' };
    delete broken.providers[other];
    assert.equal(decide(card(), broken, {}, { claude: 'green', codex: 'green' }).code, 'CONFIG_INVALID');
    const own = only(use);
    delete own.providers[use].top;
    assert.equal(run({}, 'green', own).code, 'CONFIG_INVALID');
    const ownLight = only(use);
    ownLight.providers[use].light = 'bad name';
    assert.equal(run({}, 'green', ownLight).code, 'CONFIG_INVALID');
  });

  test(`use=${use}：指定本家模型照旧；指定另一家模型 HOLD MODEL_UNSUPPORTED 并提示改 use`, () => {
    const cfg = only(use);
    for (const tier of ['main', 'light']) {
      const name = cfg.providers[use][tier];
      assert.equal(run({ requestedModel: name, risk: 'high' }, 'green', cfg).model, name);
      assert.equal(run({ requestedModel: name }, 'red', cfg).code, 'REQUESTED_MODEL_UNAVAILABLE');
    }
    for (const tier of ['main', 'top', 'light']) {
      const name = cfg.providers[otherOf(use)][tier];
      const answer = run({ requestedModel: name, ...failure }, 'green', cfg, 'green');
      assert.equal(answer.code, 'MODEL_UNSUPPORTED', tier);
      assert.match(answer.reason, new RegExp(`只启用.*${use}`));
      assert.match(answer.reason + answer.next, /use/);
    }
    assert.equal(run({ requestedModel: 'nobody' }, 'green', cfg).code, 'MODEL_UNSUPPORTED');
    // Names of a half-configured other provider are still recognised.
    const half = only(use);
    half.providers[otherOf(use)] = { main: 'bad name', top: 'valid-top' };
    assert.match(run({ requestedModel: 'valid-top' }, 'green', half).reason, /只启用/);
  });

  test(`use=${use}：manager 写另一家 CARD_INVALID；省略或写本家都可`, () => {
    const cfg = only(use);
    const bad = run({ manager: otherOf(use) }, 'green', cfg, 'green');
    assert.equal(bad.code, 'CARD_INVALID');
    assert.match(bad.reason, new RegExp(use));
    assert.equal(run({ manager: use }, 'green', cfg).status, 'READY');
    const noManager = clone(example);
    delete noManager.manager;
    assert.equal(decide(noManager, cfg, {}, usageOf(use, 'green')).status, 'READY');
    assert.equal(run({ manager: otherOf(use), existingScript: 'x.cjs' }, 'green', cfg).code, 'CARD_INVALID');
    // Top tier defaults to the enabled provider when manager is omitted, and honours it when written.
    for (const entry of [failure, frozen]) {
      const topCard = { ...clone(example), ...entry };
      delete topCard.manager;
      assert.equal(decide(topCard, cfg, {}, usageOf(use, 'green')).model, model('top'));
      assert.equal(decide({ ...topCard, manager: use }, cfg, {}, usageOf(use, 'green')).model, model('top'));
    }
  });

  test(`use=${use}：tier=top 低/中风险仍须两个入口和额度限制；高风险直接顶档`, () => {
    const cfg = only(use);
    for (const risk of ['low', 'medium']) {
      assert.equal(run({ risk, tier: 'top' }, 'green', cfg).code, 'TOP_TIER_NOT_JUSTIFIED');
      for (const entry of [failure, frozen]) {
        assert.equal(run({ risk, ...entry }, 'green', cfg).model, model('top'));
        assert.equal(run({ risk, ...entry }, 'yellow', cfg).code, 'TOP_TIER_UNAVAILABLE');
        for (const level of ['red', 'unknown']) assert.equal(run({ risk, ...entry }, level, cfg).code, 'TOP_TIER_UNAVAILABLE');
      }
    }
    assert.equal(run({ risk: 'high', ...failure }, 'yellow', cfg).model, model('top'));
    assert.equal(run({ requestedModel: model('top') }, 'green', cfg).code, 'TOP_TIER_NOT_JUSTIFIED');
    assert.equal(run({ requestedModel: model('top'), ...failure }, 'green', cfg).model, model('top'));
    assert.equal(run({ requestedModel: lightName(use), tier: 'top' }, 'green', cfg).code, 'CARD_INVALID');
  });

  test(`use=${use}：existingScript 优先；另一家额度和 usage 文件内容不影响结果`, () => {
    const cfg = only(use);
    assert.equal(run({ existingScript: 'tools/x.cjs', risk: 'high' }, 'red', cfg).executor, 'script');
    for (const other of all) assert.equal(run({}, 'green', cfg, other).model, lightName(use));
    // Real usage samples: the other provider's sample may be missing or malformed.
    const sample = { [use]: { h5: 10, d7: 10 }, [otherOf(use)]: { h5: 'bad' } };
    const answer = decide(card(), cfg, sample);
    assert.equal(answer.status, 'READY');
    assert.equal(answer.usage[use], 'green');
    assert.equal(answer.usage[otherOf(use)], 'unknown');
    assert.equal(decide(card(), cfg, { [use]: { h5: 90, d7: 10 } }).code, 'NO_WORKER_AVAILABLE');
  });

  test(`use=${use}：CLI 输出不提另一家，退出码 READY=0 / HOLD=2`, () => {
    const run2 = cliFor(only(use));
    const ready = run2(['examples/card.json', `--${use}`, 'green']);
    assert.equal(ready.status, 0, ready.stderr);
    assert.match(ready.stdout, new RegExp(`^READY ${use} ${lightName(use)} \\|`));
    const hold = run2(['examples/card.json']);
    assert.equal(hold.status, 2);
    assert.match(hold.stdout, new RegExp(`--${use}`));
    assert.doesNotMatch(hold.stdout, new RegExp('--' + otherOf(use)));
    const json = run2(['examples/card.json', `--${otherOf(use)}`, 'green', '--json']);
    assert.equal(json.status, 2);
    assert.equal(JSON.parse(json.stdout).code, 'NO_WORKER_AVAILABLE');
    const bad = cliFor({ ...only(use), use: 'both' });
    assert.equal(bad(['examples/card.json', '--claude', 'green', '--codex', 'green']).status, 0);
  });
}

test('start：缺省、ask、auto、manual 合法，其他值 CONFIG_INVALID；不影响路由结果', () => {
  const baseline = decide(card(), config, {}, { claude: 'green', codex: 'green' });
  for (const value of [undefined, 'ask', 'auto', 'manual']) {
    const cfg = clone(config);
    if (value !== undefined) cfg.start = value;
    for (const use of ['both', 'claude', 'codex']) {
      const answer = decide(card(use === 'both' ? {} : { manager: undefined }), withLight({ ...cfg, use }), {}, { claude: 'green', codex: 'green' });
      assert.equal(answer.status, 'READY', `${value} ${use}`);
    }
    assert.deepEqual(decide(card(), cfg, {}, { claude: 'green', codex: 'green' }), baseline);
  }
  for (const value of ['', 'Ask', 'always', 'never', 1, null, true, ['ask']]) {
    const cfg = clone(config);
    cfg.start = value;
    const answer = decide(card(), cfg, {}, { claude: 'green', codex: 'green' });
    assert.equal(answer.code, 'CONFIG_INVALID', String(value));
    assert.match(answer.reason, /start/);
    const single = decide(card({ manager: undefined }), { ...cfg, use: 'codex' }, {}, { codex: 'green' });
    assert.equal(single.code, 'CONFIG_INVALID', String(value));
  }
  assert.ok(['ask', 'auto', 'manual'].includes(shipped.start), '发布的 config.json 应写明 start');
});

test('SKILL.md：先读 start，三种取值都有说明，不规定回答风格', () => {
  const skill = fs.readFileSync(path.join(root, 'SKILL.md'), 'utf8');
  const description = skill.match(/^description: (.*)$/m)[1];
  assert.match(description, /start/);
  for (const word of ['`ask`', '`auto`', '`manual`', '直接做', '按分工做', '用户自己的规则优先']) assert.ok(skill.includes(word), word);
  assert.ok(skill.indexOf('## 0.') < skill.indexOf('## 1.'));
  assert.match(skill, /没有 `use` 这一行/);
  assert.match(skill, /包括 both/);
  assert.doesNotMatch(skill, /首次使用|已答过/);
  assert.doesNotMatch(skill, /先说明正在使用此 skill/);
  const policy = fs.readFileSync(path.join(root, 'references', 'policy.md'), 'utf8');
  assert.match(policy, /默认不写/);
});

test('没有 use 与 "use": "both" 的路由结果相同', () => {
  const without = clone(config);
  delete without.use;
  for (const risk of ['low', 'medium', 'high']) for (const kind of ['implementation', 'planning', 'review', 'mechanical']) {
    for (const first of all) for (const second of all) {
      const changes = { risk, kind, outputs: ['out.md'] };
      assert.deepEqual(decide(card(changes), without, {}, { claude: first, codex: second }),
        decide(card(changes), config, {}, { claude: first, codex: second }));
    }
  }
});
