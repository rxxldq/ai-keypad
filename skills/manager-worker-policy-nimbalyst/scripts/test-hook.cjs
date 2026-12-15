'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { spawnSync, spawn } = require('node:child_process');
const skill = path.resolve(__dirname, '..');
// Tests run against a private copy whose config.json says use=both, so editing the shipped `use` does not matter.
const installs = [];
process.on('exit', () => { for (const dir of installs) fs.rmSync(dir, { recursive: true, force: true }); });
function makeInstall(use) {
  const dir = fs.mkdtempSync(path.join(skill, '.hook-install-'));
  installs.push(dir);
  fs.mkdirSync(path.join(dir, 'scripts'));
  for (const file of ['hook.cjs', 'route.cjs', 'setup.cjs']) fs.copyFileSync(path.join(__dirname, file), path.join(dir, 'scripts', file));
  const shipped = JSON.parse(fs.readFileSync(path.join(skill, 'config.json'), 'utf8'));
  fs.writeFileSync(path.join(dir, 'config.json'), JSON.stringify({ ...shipped, use }));
  return dir;
}
const installDir = makeInstall('both');
const S = path.join(installDir, 'scripts');
const { evaluate, briefProblems, cardProblems, decisionProblems } = require(path.join(S, 'hook.cjs'));
const { decide } = require(path.join(S, 'route.cjs'));
const config = JSON.parse(fs.readFileSync(path.join(installDir, 'config.json'), 'utf8'));
const route = path.join(S, 'route.cjs');
const fixtureBase = path.join(skill, '.hook-tests');
const digest = value => crypto.createHash('sha256').update(value).digest('hex');
const why = '本阶段范围清楚且交付物可以独立核对';
const brief = () => ({ schemaVersion: 1, status: 'confirmed', answersSource: 'user', goal: '生成文档索引', requirementsSummary: '读取给定文档并生成相对链接索引', acceptanceCriteria: ['所有链接可核对'], importance: 'normal', priority: 'balanced', urgency: 'normal', agentTier: 'manager-decides' });
const card = () => ({ id: 'index', goal: '生成文档索引', risk: 'low', kind: 'implementation', inputs: [], outputs: ['index.md'], acceptance: ['链接正确'], stopConditions: ['缺输入就停止'], workflowVersion: 1, phaseId: 'index-1', executionPlan: { mode: 'worker', reason: why, deliverable: 'index.md' }, solution: { method: 'existing-project', reason: why, sources: [] } });
function fixture(t, enabled = true, projectName = 'project') {
  fs.mkdirSync(fixtureBase, { recursive: true });
  const base = fs.mkdtempSync(path.join(fixtureBase, 'case-'));
  const root = path.join(base, projectName), stateDir = path.join(base, 'state');
  const local = path.join(root, 'nimbalyst-local');
  fs.mkdirSync(local, { recursive: true });
  const put = (file, value) => { fs.mkdirSync(path.dirname(file), { recursive: true }); fs.writeFileSync(file, typeof value === 'string' ? value : JSON.stringify(value)); };
  if (enabled !== null) put(path.join(local, 'manager-policy.json'), { schemaVersion: 1, enabled });
  t.after(() => {
    const resolved = path.resolve(base);
    assert.equal(path.dirname(resolved), path.resolve(fixtureBase));
    fs.rmSync(resolved, { recursive: true, force: true });
    if (fs.existsSync(fixtureBase) && !fs.readdirSync(fixtureBase).length) fs.rmdirSync(fixtureBase);
  });
  const f = { base, root, local, stateDir, put, session: 'session-1' };
  f.evaluate = evaluate;
  f.route = route;
  f.event = (event, extra = {}) => f.evaluate({ cwd: root, session_id: f.session, hook_event_name: event, ...extra }, { stateDir: f.stateDir });
  f.pre = (tool_name, tool_input = {}, extra = {}) => f.event('PreToolUse', { tool_name, tool_input, ...extra });
  f.post = (tool_name, tool_response, tool_input = {}) => f.event('PostToolUse', { tool_name, tool_response, tool_input });
  f.turn = (prompt = '用户原始提问-private') => {
    const result = f.event('UserPromptSubmit', { prompt }).hookSpecificOutput.additionalContext;
    f.turnId = result.match(/turnId=([^\n]+)/)[1];
    f.promptHash = result.match(/promptHash=([^\n]+)/)[1];
    f.priorTurnId = result.match(/priorTurnId=([^\n]*)/)[1];
    return result;
  };
  f.write = (file, value) => f.pre('Write', { file_path: file, content: JSON.stringify(value) });
  f.save = (file, value) => { assert.deepEqual(f.write(file, value), {}); put(file, value); };
  f.answer = () => f.post('AskUserQuestion', { answers: { preference: '用户私密答案-private' } });
  f.prepare = () => { f.turn(); f.answer(); f.save(path.join(local, 'project-brief.json'), brief()); f.card = path.join(local, 'task-cards', 'index.json'); f.save(f.card, card()); };
  f.command = (suffix = '--codex green --json') => `node "${f.route}" "${f.card}" ${suffix}`.trim();
  f.ready = () => { f.prepare(); f.post('Bash', { output: '不可信输出' }, { command: f.command() }); assert.deepEqual(f.pre('Agent'), {}); };
  f.decision = (updates = {}) => ({ schemaVersion: 1, turnId: f.turnId, promptHash: f.promptHash, kind: 'continuation', reason: why, priorTurnId: f.priorTurnId, taskId: 'index', phaseId: 'index-1', ...Object.fromEntries(['scopeUnchanged', 'riskUnchanged', 'acceptanceUnchanged', 'executorUnchanged', 'toolsUnchanged'].map(k => [k, true])), ...updates });
  f.saveDecision = (d = f.decision()) => f.save(path.join(local, 'input-decisions', f.turnId + '.json'), d);
  return f;
}
function denied(value, pattern) {
  assert.equal(value.hookSpecificOutput?.permissionDecision, 'deny');
  assert.equal(value.hookSpecificOutput.hookEventName, 'PreToolUse');
  if (pattern) assert.match(value.hookSpecificOutput.permissionDecisionReason, pattern);
  assert.equal('updatedInput' in value, false);
}
function files(dir) {
  if (!fs.existsSync(dir)) return [];
  return fs.readdirSync(dir, { withFileTypes: true }).flatMap(entry => entry.isDirectory() ? files(path.join(dir, entry.name)) : [path.join(dir, entry.name)]);
}
function cli(f, event, tool_name, tool_input = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [path.join(S, 'hook.cjs')], { env: { ...process.env, USERPROFILE: f.base, HOME: f.base }, stdio: ['pipe', 'pipe', 'pipe'] });
    let stdout = '', stderr = '';
    child.stdout.on('data', value => { stdout += value; }); child.stderr.on('data', value => { stderr += value; });
    child.on('error', reject); child.on('close', status => resolve({ status, stdout, stderr }));
    child.stdin.end(JSON.stringify({ cwd: f.root, session_id: f.session, hook_event_name: event, tool_name, tool_input }));
  });
}

test('未启用、关闭、项目外的所有事件均放行；最近项目独立', t => {
  for (const enabled of [null, false]) {
    const f = fixture(t, enabled);
    for (const event of ['SessionStart', 'UserPromptSubmit', 'PreToolUse', 'PostToolUse']) assert.deepEqual(f.event(event, { tool_name: 'Bash', prompt: 'x' }), {});
    assert.equal(fs.existsSync(f.stateDir), false);
  }
  const f = fixture(t);
  assert.deepEqual(f.pre('Bash', {}, { cwd: f.base }), {});
  const nested = path.join(f.root, 'nested');
  f.put(path.join(nested, 'nimbalyst-local', 'manager-policy.json'), { schemaVersion: 1, enabled: false });
  assert.deepEqual(f.pre('Bash', {}, { cwd: nested }), {});
});
test('损坏启用配置只允许只读及流程工具', t => {
  const f = fixture(t);
  for (const bad of ['{', { schemaVersion: 1, enabled: 'true' }, { enabled: true }]) {
    f.put(path.join(f.local, 'manager-policy.json'), bad);
    denied(f.pre('Bash'), /用户本人修好/);
    for (const tool of ['Read', 'Glob', 'Grep', 'Skill', 'ToolSearch', 'TodoWrite', 'EnterPlanMode', 'ExitPlanMode', 'AskUserQuestion', 'mcp__nimbalyst__PromptForUserInput']) assert.deepEqual(f.pre(tool), {});
  }
});
test('开场提示、未提问不能写 brief、合法答案后逐字段校验', t => {
  const f = fixture(t);
  assert.match(f.event('SessionStart').hookSpecificOutput.additionalContext, /一次问清/);
  denied(f.write(path.join(f.local, 'project-brief.json'), brief()), /先用/);
  f.answer();
  denied(f.write(path.join(f.local, 'project-brief.json'), {}), /requirementsSummary/);
  for (const [field, value] of Object.entries({ goal: '', requirementsSummary: '', acceptanceCriteria: [], importance: 'x', priority: 'x', urgency: 'x', agentTier: 'x', deadline: '', agentAssignments: [] })) assert.ok(briefProblems({ ...brief(), [field]: value }).some(error => error.includes(field)));
  f.save(path.join(f.local, 'project-brief.json'), brief());
  assert.match(f.event('SessionStart').hookSpecificOutput.additionalContext, /沿用已确认/);
});
test('取消、错误、空答案和相似工具不记回答', t => {
  const f = fixture(t);
  const bad = [{ answers: {} }, { answers: { x: '' } }, { answers: { x: [] } }, { answers: { x: { type: 'singleSelect', selectedId: '__other__', otherText: '' } } }, { cancelled: true, answers: { x: 'yes' } }, { canceled: true, answers: { x: 'yes' } }, { isError: true, answers: { x: 'yes' } }, { error: 'bad', answers: { x: 'yes' } }, { status: 'error', answers: { x: 'yes' } }, { respondedBy: 'assistant', answers: { x: 'yes' } }, 'not JSON', { answers: { x: { type: 'editText', text: '' } } }];
  for (const response of bad) { f.post('AskUserQuestion', response); denied(f.write(path.join(f.local, 'project-brief.json'), brief())); }
  for (const tool of ['FakeAskUserQuestion', 'AskUserQuestionExtra', 'mcp__nimbalyst__PromptForUserInput_extra', 'server__AskUserQuestion']) {
    f.post(tool, { answers: { x: 'yes' } });
    denied(f.write(path.join(f.local, 'project-brief.json'), brief()));
    denied(f.pre(tool));
  }
});
test('原生及 MCP 问答支持 answers、content JSON 与 JSON 字符串', t => {
  for (const [tool, response] of [
    ['AskUserQuestion', { answers: { x: 'quality' } }],
    ['mcp__nimbalyst__PromptForUserInput', { content: [{ type: 'text', text: JSON.stringify({ answers: { x: { type: 'singleSelect', selectedId: 'quality' } } }) }] }],
    ['PromptForUserInput', JSON.stringify({ answers: { x: { type: 'confirm', value: false } } })],
    ['mcp__another_server__AskUserQuestion', { answers: { x: { type: 'editText', text: 'balanced' } } }]
  ]) {
    const f = fixture(t);
    assert.deepEqual(f.post(tool, response), {});
    assert.deepEqual(f.write(path.join(f.local, 'project-brief.json'), brief()), {});
  }
});
test('正常闭环、子目录识别、worker 写入范围、状态隐私', t => {
  const f = fixture(t);
  f.ready();
  const sub = path.join(f.root, 'sub'); fs.mkdirSync(sub);
  assert.deepEqual(f.pre('Agent', {}, { cwd: sub }), {});
  for (const tool of ['Edit', 'Write', 'MultiEdit', 'NotebookEdit']) {
    const key = tool === 'NotebookEdit' ? 'notebook_path' : 'file_path';
    denied(f.pre(tool, { [key]: path.join(f.root, 'src', 'new.js') }), /worker/);
    assert.deepEqual(f.pre(tool, { [key]: path.join(f.local, 'handoff', 'index-1.md') }), {});
  }
  denied(f.pre('MultiEdit', { edits: [{ file_path: path.join(f.local, 'ok.md') }, { file_path: path.join(f.root, 'bad.js') }] }));
  const stateText = files(f.stateDir).map(file => fs.readFileSync(file, 'utf8')).join('');
  assert.ok(!stateText.includes('用户原始提问-private'));
  assert.ok(!stateText.includes('用户私密答案-private'));
  assert.ok(!stateText.includes('session-1'));
  const receipts = files(f.stateDir).map(file => JSON.parse(fs.readFileSync(file, 'utf8'))).filter(value => value.cardHash);
  assert.equal(receipts.length, 1);
  assert.equal(receipts[0].model, config.providers.codex.main);
  assert.equal(receipts[0].sessionId, digest('session-1'));
  assert.equal(receipts[0].executionPlan.mode, 'worker');
  assert.ok(files(f.stateDir).every(file => file.endsWith('.json')));
});
test('HOLD 清除本轮旧回执，伪造 READY 无效', t => {
  const f = fixture(t); f.ready();
  const result = f.post('PowerShell', { output: `READY codex ${config.providers.codex.main}` }, { command: f.command('--codex red --claude red') });
  assert.match(result.hookSpecificOutput.additionalContext, /HOLD/);
  denied(f.pre('Agent'));
  f.post('Bash', { output: `READY codex ${config.providers.codex.main}` }, { command: 'echo READY' });
  denied(f.pre('Agent'));
  assert.equal(files(f.stateDir).filter(file => JSON.parse(fs.readFileSync(file, 'utf8')).cardHash).length, 0);
});
test('本轮 HOLD 后不能通过补充声明恢复上轮 READY', t => {
  const f = fixture(t); f.ready(); f.turn(); f.saveDecision();
  f.post('Bash', 'READY fake', { command: f.command('--codex red --claude red') });
  denied(f.pre('Agent'));
  f.post('Bash', null, { command: f.command() }); assert.deepEqual(f.pre('Agent'), {});
  f.turn(); f.saveDecision(); assert.deepEqual(f.pre('Agent'), {});
});
test('严格命令可放行且保留权限确认，shell 组合不产生回执', t => {
  const f = fixture(t); f.prepare();
  assert.deepEqual(f.pre('Bash', { command: f.command() }), {});
  assert.deepEqual(f.pre('PowerShell', { command: `node '${route}' '${f.card}' --claude yellow --codex green --json` }), {});
  for (const suffix of [' && echo ok', '; echo ok', ' | cat', ' $(whoami)', ' > output', ' $variable', ' --json', ' --unknown green']) {
    const command = f.command() + suffix;
    denied(f.pre('Bash', { command }), /命令单独执行/);
    f.post('Bash', { output: 'READY' }, { command });
    denied(f.pre('Agent'));
  }
  f.post('SomeBash', { output: 'READY' }, { command: f.command() }); denied(f.pre('Agent'));
});
test('路由重新计算 usage，忽略输出文本', t => {
  const f = fixture(t); f.prepare();
  const usage = path.join(f.base, 'usage.json');
  f.put(usage, { codex: { h5: 10, d7: 10 } });
  f.post('Bash', 'HOLD fake', { command: f.command(`--usage "${usage}"`) });
  assert.deepEqual(f.pre('Agent'), {});
});
test('换轮默认失效，合法补充、纠正、继续继承，链式继承', t => {
  const f = fixture(t); f.ready();
  const original = f.turnId;
  for (const kind of ['supplement', 'correction', 'continuation']) {
    f.turn(); denied(f.pre('Agent'));
    assert.ok(f.priorTurnId);
    f.saveDecision(f.decision({ kind }));
    assert.deepEqual(f.pre('Agent'), {});
  }
  assert.notEqual(f.turnId, original);
});
test('继承的每个绑定与五个不变声明均须吻合', t => {
  for (const field of ['priorTurnId', 'taskId', 'phaseId', 'turnId', 'promptHash', 'scopeUnchanged', 'riskUnchanged', 'acceptanceUnchanged', 'executorUnchanged', 'toolsUnchanged', 'kind']) {
    const f = fixture(t); f.ready(); f.turn();
    const value = field.endsWith('Unchanged') ? false : field === 'kind' ? 'question' : 'different';
    f.put(path.join(f.local, 'input-decisions', f.turnId + '.json'), f.decision({ [field]: value }));
    denied(f.pre('Agent'));
  }
});
test('改 brief、卡、状态或执行方式均使当前回执及继承失效', t => {
  for (const change of ['brief', 'card', 'completed', 'cancelled', 'paused', 'failed', 'blocked', 'mode']) {
    const f = fixture(t); f.ready();
    if (change === 'brief') f.put(path.join(f.local, 'project-brief.json'), { ...brief(), goal: '新目标' });
    else { const c = card(); if (change === 'card') c.goal = '新卡目标'; else if (change === 'mode') c.executionPlan.mode = 'manager-direct'; else c.status = change; f.put(f.card, c); }
    denied(f.pre('Agent'));
    f.turn(); f.put(path.join(f.local, 'input-decisions', f.turnId + '.json'), f.decision()); denied(f.pre('Agent'));
  }
});
test('另一会话不能使用回执，子代理放行，agent_type 单独存在仍拦截', t => {
  const f = fixture(t); f.ready(); f.session = 'session-2';
  denied(f.pre('Agent')); f.turn(); denied(f.pre('Agent'));
  assert.deepEqual(f.pre('Bash', {}, { agent_id: 'worker-1' }), {});
  denied(f.pre('Bash', {}, { agent_type: 'manager' }));
});
test('manager-policy 的所有写工具均拒绝，别名与 .. 不可逃逸', t => {
  const f = fixture(t); f.ready();
  for (const tool of ['Write', 'Edit', 'MultiEdit', 'NotebookEdit']) denied(f.pre(tool, { file_path: path.join(f.local, 'manager-policy.json') }), /用户本人/);
  denied(f.pre('MultiEdit', { edits: [{ file_path: path.join(f.local, 'manager-policy.json') }] }));
  denied(f.pre('Write', { file_path: path.join(f.local, '..', 'src', 'bad.js'), content: 'x' }));
  const c = f.decision({ turnId: '../escape' });
  denied(f.write(path.join(f.local, 'input-decisions', f.turnId + '.json'), c), /turnId/);
  assert.equal(fs.existsSync(path.join(f.base, 'escape.json')), false);
});
test('目录联接及链接内不存在的文件按真实路径检查', t => {
  const f = fixture(t); f.ready();
  const outside = path.join(f.base, 'outside'); fs.mkdirSync(outside);
  const link = path.join(f.local, 'escape');
  fs.symlinkSync(outside, link, process.platform === 'win32' ? 'junction' : 'dir');
  denied(f.pre('Write', { file_path: path.join(link, 'new.js'), content: 'x' }));
  const cardLink = path.join(f.local, 'task-cards', 'escape.json');
  // Directory junctions are available without Windows file-link privileges.
  const cardDirLink = path.join(f.local, 'task-cards', 'out');
  fs.symlinkSync(outside, cardDirLink, process.platform === 'win32' ? 'junction' : 'dir');
  f.put(path.join(outside, 'escape.json'), card());
  f.turn();
  const command = `node "${route}" "${path.join(cardDirLink, 'escape.json')}" --codex green`;
  denied(f.pre('Bash', { command }));
  f.post('Bash', 'READY', { command }); denied(f.pre('Agent'));
  assert.equal(fs.existsSync(cardLink), false);
});
test('Windows 大小写路径按同一文件判断', { skip: process.platform !== 'win32' }, t => {
  const f = fixture(t); f.ready();
  denied(f.pre('Write', { file_path: path.join(f.local, 'MANAGER-POLICY.JSON').toUpperCase(), content: '{}' }), /用户本人/);
  assert.deepEqual(f.pre('Write', { file_path: path.join(f.local, 'handoff', 'note.md').toUpperCase(), content: 'x' }), {});
});
test('扩展任务字段校验逐项给出修法，existing-script 与 manager-direct 可执行', t => {
  const f = fixture(t); f.prepare();
  for (const change of [c => { c.workflowVersion = 2; }, c => { delete c.phaseId; }, c => { delete c.executionPlan; }, c => { c.executionPlan.reason = '短'; }, c => { delete c.executionPlan.deliverable; }, c => { delete c.solution; }, c => { c.solution.method = 'reuse'; }, c => { c.solution.reason = '短'; }, c => { c.existingScript = 'build.cjs'; }, c => { c.executionPlan.mode = 'existing-script'; }, c => { c.executionPlan.mode = 'manager-direct'; }, c => { c.status = 'unknown'; }, c => { c.acceptance = []; }]) {
    const c = card(); change(c); denied(f.write(f.card, c)); assert.ok(cardProblems(c).length);
  }
  let c = card(); c.executionPlan.mode = 'existing-script'; c.existingScript = 'scripts/build.cjs'; f.save(f.card, c);
  f.post('Bash', null, { command: f.command('') }); assert.deepEqual(f.pre('Write', { file_path: path.join(f.root, 'out.md'), content: 'x' }), {});
  c = card(); c.executionPlan.mode = 'manager-direct'; c.kind = 'planning'; f.save(f.card, c);
  f.post('Bash', null, { command: f.command() }); assert.deepEqual(f.pre('Edit', { file_path: path.join(f.root, 'plan.md') }), {});
  c = card(); c.executionPlan.mode = 'manager-direct'; c.userRequestedManagerDirect = true; c.userInstructionEvidence = '用户明确要求经理亲自完成这个有界修改'; assert.deepEqual(cardProblems(c), []);
});
test('输入分类 Write 必须绑定本轮，问题与告知不会解锁执行', t => {
  const f = fixture(t); f.prepare();
  for (const d of [{}, f.decision({ turnId: '../bad' }), f.decision({ promptHash: '0'.repeat(64) }), f.decision({ reason: '短' })]) denied(f.write(path.join(f.local, 'input-decisions', f.turnId + '.json'), d));
  for (const kind of ['new-requirement', 'question', 'status', 'notification', 'cancel']) { f.saveDecision(f.decision({ kind })); denied(f.pre('Agent')); }
});
test('setup 只打印两段可解析 JSON，绝对命令四事件，不写文件', t => {
  const f = fixture(t, null);
  const before = files(f.base);
  const result = spawnSync(process.execPath, [path.join(S, 'setup.cjs'), f.root], { encoding: 'utf8' });
  assert.equal(result.status, 0, result.stderr);
  const pieces = result.stdout.trim().split(/\r?\n\r?\n/).map(JSON.parse);
  assert.equal(pieces.length, 2);
  assert.deepEqual(pieces[0], { file: path.join(f.local, 'manager-policy.json'), content: { schemaVersion: 1, enabled: true } });
  assert.deepEqual(Object.keys(pieces[1].hooks), ['SessionStart', 'UserPromptSubmit', 'PreToolUse', 'PostToolUse']);
  for (const entries of Object.values(pieces[1].hooks)) assert.deepEqual(entries[0].hooks, [{ type: 'command', command: 'node', args: [path.join(S, 'hook.cjs')], timeout: 10 }]);
  assert.deepEqual(files(f.base), before);
});
test('CLI JSON 协议及各事件内部错误退出码', t => {
  const f = fixture(t);
  const cli = path.join(S, 'hook.cjs');
  const run = input => spawnSync(process.execPath, [cli], { input: typeof input === 'string' ? input : JSON.stringify(input), encoding: 'utf8', env: { ...process.env, USERPROFILE: f.base, HOME: f.base } });
  let result = run('{'); assert.equal(result.status, 1); assert.equal(result.stdout, '');
  result = run('null'); assert.equal(result.status, 1); assert.equal(result.stdout, '');
  result = run({ cwd: f.base, hook_event_name: 'PreToolUse', tool_name: 'Bash' }); assert.equal(result.status, 0); assert.deepEqual(JSON.parse(result.stdout), {});
  result = run({ cwd: f.root, hook_event_name: 'PreToolUse', tool_name: 'Bash' }); assert.equal(result.status, 0); denied(JSON.parse(result.stdout));
  const projectKey = digest(process.platform === 'win32' ? fs.realpathSync(f.root).toLowerCase() : fs.realpathSync(f.root));
  f.put(path.join(f.base, '.manager-worker-policy', 'state', projectKey, digest('s') + '.json'), '{');
  for (const event of ['PreToolUse', 'PostToolUse', 'UserPromptSubmit', 'SessionStart']) {
    result = run({ cwd: f.root, session_id: 's', hook_event_name: event, tool_name: 'Bash' });
    assert.equal(result.status, event === 'PreToolUse' ? 2 : 1, result.stderr);
    assert.equal(result.stdout, ''); assert.match(result.stderr, /内部错误/);
  }
});
test('examples/nimbalyst 的全部示例通过结构及路由校验', () => {
  const dir = path.join(skill, 'examples', 'nimbalyst');
  const load = name => JSON.parse(fs.readFileSync(path.join(dir, name + '.json'), 'utf8'));
  assert.deepEqual(load('manager-policy'), { schemaVersion: 1, enabled: true });
  assert.deepEqual(briefProblems(load('project-brief')), []);
  const c = load('task-card'); assert.deepEqual(cardProblems(c), []); assert.equal(decide(c, undefined, {}, { codex: 'green' }).status, 'READY');
  const d = load('input-decision'); assert.deepEqual(decisionProblems(d, d), []);
});

test('引号内的项目与安装路径可完整路由，拒绝提示命令可直接执行', t => {
  for (const name of ['proj (1)', 'a&b', '100%done', 'wow!', "it's", '带 空格', 'cash$(dir)', 'tick`dir']) {
    const f = fixture(t, true, name);
    const install = path.join(f.base, 'skill ' + name);
    for (const file of ['scripts/hook.cjs', 'scripts/route.cjs', 'config.json']) {
      f.put(path.join(install, file), fs.readFileSync(path.join(installDir, file), 'utf8'));
    }
    f.evaluate = require(path.join(install, 'scripts/hook.cjs')).evaluate;
    f.route = path.join(install, 'scripts/route.cjs');
    f.prepare();
    if (/[$`]/.test(name)) {
      denied(f.pre('Bash', { command: f.command() }));
      f.post('Bash', 'READY', { command: f.command() });
      denied(f.pre('Agent'));
    }
    const message = f.pre('Agent').hookSpecificOutput.permissionDecisionReason;
    const command = message.match(/运行：(node [^\n]+?)(?:\n|。命令)/)?.[1]?.replace('<名>', 'index');
    assert.ok(command, message);
    assert.deepEqual(f.pre('Bash', { command }), {}, name);
    const result = process.platform === 'win32'
      ? spawnSync('powershell.exe', ['-NoProfile', '-Command', command], { encoding: 'utf8' })
      : spawnSync(command, { shell: true, encoding: 'utf8' });
    assert.equal(result.status, 0, result.stderr);
    assert.equal(JSON.parse(result.stdout).status, 'READY');
    assert.match(f.post('Bash', result.stdout, { command }).hookSpecificOutput.additionalContext, /READY/);
    assert.deepEqual(f.pre('Agent'), {}, name);
  }
  for (const name of ["it's$dir", "it's`dir"]) {
    const f = fixture(t, true, name); f.prepare();
    denied(f.pre('Agent'), /换路径/);
  }
});

test('引号状态拒绝连接符、双引号展开及所有换行，不生成回执', t => {
  const f = fixture(t); f.prepare();
  for (const suffix of [' & echo x', ' ; echo x', ' | cat', ' $x', ' `whoami`', ' < in', ' > out', ' %X%', ' !X!', ' (x)', '\n', '\r', ' "$(whoami)"', ' "`whoami`"', " 'line\nbreak'"]) {
    const command = f.command() + suffix;
    denied(f.pre('Bash', { command }));
    f.post('Bash', 'READY', { command });
    denied(f.pre('Agent'));
  }
});

test('反斜杠结尾双引号与弯引号构造在两种工具均拒绝且不写回执', async t => {
  for (const tool of ['Bash', 'PowerShell']) for (const attack of ['backslash', 'curly']) {
    await t.test(`${tool}: ${attack}`, t => {
      const f = fixture(t); f.prepare();
      const curly = path.join(f.local, 'task-cards', 'x”; Write-Output hi; “.json');
      f.put(curly, card());
      const command = attack === 'backslash'
        ? `node "${route}" "${f.card}\\" --usage "; touch X; echo \\" --json`
        : `node "${route}" "${curly}" --codex green --json`;
      denied(f.pre(tool, { command }));
      assert.deepEqual(f.post(tool, 'READY', { command }), {});
      denied(f.pre('Agent'));
      assert.equal(files(f.stateDir).some(file => JSON.parse(fs.readFileSync(file, 'utf8')).cardHash), false);
    });
  }
});

test('真实 bash 执行反斜杠引号构造会创建标记文件', t => {
  const probe = spawnSync('bash', ['--version'], { encoding: 'utf8' });
  if (probe.error?.code === 'ENOENT') { t.skip('找不到 bash，未验证真实 shell 构造'); return; }
  assert.equal(probe.status, 0, probe.stderr || String(probe.error));
  const f = fixture(t); f.prepare();
  const command = `node "${route.replace(/\\/g, '/')}" "${f.card.replace(/\\/g, '/')}\\" --usage "; touch hook-bypass; echo \\" --json`;
  const result = spawnSync('bash', ['-c', command], { cwd: f.base, encoding: 'utf8' });
  assert.equal(result.status, 0, result.stderr);
  assert.equal(fs.statSync(path.join(f.base, 'hook-bypass')).isFile(), true, JSON.stringify(result));
});

test('路由卡与 usage 必须是已有普通文件，路径解析错误按非路由处理', async t => {
  for (const tool of ['Bash', 'PowerShell']) for (const target of ['missing-card', 'directory-card', 'missing-usage', 'directory-usage', 'nul', ...(process.platform === 'win32' ? ['drive-card', 'drive-usage', 'drive-route'] : [])]) {
    await t.test(`${tool}: ${target}`, t => {
      const f = fixture(t); f.prepare();
      let routeFile = route, cardFile = f.card, suffix = '--codex green --json';
      const missing = path.join(f.base, 'missing.json'), directory = path.join(f.local, 'task-cards', 'directory.json');
      fs.mkdirSync(directory);
      const drive = process.platform === 'win32' ? 'ZYXWVUTSRQPONMLKJIHGFED'.split('').find(letter => !fs.existsSync(letter + ':\\')) + ':\\missing.json' : '';
      if (target === 'missing-card') cardFile = path.join(f.local, 'task-cards', 'missing.json');
      if (target === 'directory-card') cardFile = directory;
      if (target === 'missing-usage') suffix += ` --usage "${missing}"`;
      if (target === 'directory-usage') suffix += ` --usage "${directory}"`;
      if (target === 'nul') cardFile += '\0';
      if (target === 'drive-card') cardFile = drive;
      if (target === 'drive-usage') suffix += ` --usage "${drive}"`;
      if (target === 'drive-route') routeFile = drive;
      const command = `node "${routeFile}" "${cardFile}" ${suffix}`;
      denied(f.pre(tool, { command }));
      assert.deepEqual(f.post(tool, 'READY', { command }), {});
      denied(f.pre('Agent'));
    });
  }
});

test('Bash 不接受未加引号的反斜杠，PowerShell 保留合法反斜杠路径', t => {
  const f = fixture(t); f.prepare();
  if (process.platform !== 'win32') { f.card = path.join(f.local, 'task-cards', 'back\\slash.json'); f.put(f.card, card()); }
  const command = `node "${route}" ${f.card} --codex green --json`;
  denied(f.pre('Bash', { command }));
  assert.deepEqual(f.post('Bash', 'READY', { command }), {});
  denied(f.pre('Agent'));
  assert.deepEqual(f.pre('PowerShell', { command }), {});
  f.post('PowerShell', 'READY', { command }); assert.deepEqual(f.pre('Agent'), {});
});

test('U+2018 至 U+201F 在命令任意位置都拒绝，路径提示换路径', t => {
  for (let code = 0x2018; code <= 0x201f; code++) {
    const f = fixture(t, true, 'curly' + String.fromCharCode(code)); f.prepare();
    denied(f.pre('Agent'), /换路径/);
    for (const tool of ['Bash', 'PowerShell']) {
      denied(f.pre(tool, { command: f.command() }));
      assert.deepEqual(f.post(tool, 'READY', { command: f.command() }), {});
      denied(f.pre(tool, { command: f.command(`--usage 'a${String.fromCharCode(code)}b'`) }));
    }
  }
});

test('HOLD 后迟到的继承回执与旧 state 不能恢复权限或传入下一轮', t => {
  const f = fixture(t); f.ready(); f.turn(); f.saveDecision();
  const turn = f.turnId, rename = fs.renameSync;
  let interrupted = false;
  fs.renameSync = (source, destination) => {
    if (!interrupted && String(destination).endsWith('.' + turn + '.json')) {
      interrupted = true;
      assert.match(f.post('Bash', null, { command: f.command('--codex red --claude red') }).hookSpecificOutput.additionalContext, /HOLD/);
    }
    return rename(source, destination);
  };
  try { denied(f.pre('Agent')); } finally { fs.renameSync = rename; }
  assert.equal(interrupted, true);
  denied(f.pre('Agent'));
  const marker = files(f.stateDir).find(file => file.endsWith('.' + turn + '.revoked.json'));
  assert.ok(marker);
  const revoked = JSON.parse(fs.readFileSync(marker, 'utf8'));
  assert.deepEqual(Object.keys(revoked).sort(), ['time', 'turnId']); assert.equal(revoked.turnId, turn);
  f.turn(); f.saveDecision(); denied(f.pre('Agent'));
  f.post('Bash', null, { command: f.command() }); assert.deepEqual(f.pre('Agent'), {});
  f.turn(); f.saveDecision(); assert.deepEqual(f.pre('Agent'), {});
});

test('12 轮真实 CLI 并发继承与 HOLD 结束后均拒绝，READY 恢复继承', async t => {
  for (let round = 0; round < 12; round++) {
    const f = fixture(t); f.stateDir = path.join(f.base, '.manager-worker-policy', 'state');
    f.ready(); f.turn(); f.saveDecision();
    const first = Array.from({ length: 3 }, () => cli(f, 'PreToolUse', 'Agent'));
    const hold = cli(f, 'PostToolUse', 'Bash', { command: f.command('--codex red --claude red') });
    const last = Array.from({ length: 3 }, () => cli(f, 'PreToolUse', 'Agent'));
    const results = await Promise.all([...first, hold, ...last]);
    for (const result of results) { assert.equal(result.status, 0, JSON.stringify(result)); assert.equal(result.stderr, ''); JSON.parse(result.stdout); }
    assert.match(JSON.parse(results[3].stdout).hookSpecificOutput.additionalContext, /HOLD/);
    denied(JSON.parse((await cli(f, 'PreToolUse', 'Agent')).stdout));
    denied(f.pre('Agent'));
    const heldTurn = f.turnId;
    f.turn(); f.put(path.join(f.local, 'input-decisions', f.turnId + '.json'), f.decision({ priorTurnId: heldTurn })); denied(f.pre('Agent'));
    f.post('Bash', null, { command: f.command() }); assert.deepEqual(f.pre('Agent'), {});
    f.turn(); f.saveDecision(); assert.deepEqual(f.pre('Agent'), {});
  }
});

test('瞬时文件锁在 rename、状态读取及回执读取时重试，永久锁仍失败', t => {
  const f = fixture(t); f.ready(); f.turn(); f.saveDecision();
  const rename = fs.renameSync, readFile = fs.readFileSync;
  let renames = 0, stateReads = 0, receiptReads = 0;
  fs.renameSync = (...args) => {
    if (renames++ < 3) throw Object.assign(new Error('短暂锁定'), { code: ['EPERM', 'EBUSY', 'EACCES'][renames - 1] });
    return rename(...args);
  };
  fs.readFileSync = (file, ...args) => {
    if (String(file).endsWith(digest(f.session) + '.json') && stateReads++ < 3) throw Object.assign(new Error('状态锁定'), { code: ['EPERM', 'EBUSY', 'EACCES'][stateReads - 1] });
    if (String(file).endsWith('.' + f.priorTurnId + '.json') && receiptReads++ < 3) throw Object.assign(new Error('回执锁定'), { code: ['EPERM', 'EBUSY', 'EACCES'][receiptReads - 1] });
    return readFile(file, ...args);
  };
  try { assert.deepEqual(f.pre('Agent'), {}); }
  finally { fs.renameSync = rename; fs.readFileSync = readFile; }
  assert.ok(renames >= 4 && stateReads >= 4 && receiptReads >= 4);
  fs.renameSync = () => { throw Object.assign(new Error('持久锁定'), { code: 'EPERM' }); };
  const start = Date.now();
  try { assert.throws(() => f.turn(), { code: 'EPERM' }); }
  finally { fs.renameSync = rename; }
  assert.ok(Date.now() - start < 1500, '重试须在约一秒内结束');
  assert.ok(files(f.stateDir).every(file => file.endsWith('.json')));
});

test('16 个并发 CLI 首次继承同一轮次全部放行', async t => {
  const f = fixture(t);
  f.stateDir = path.join(f.base, '.manager-worker-policy', 'state');
  f.ready(); f.turn(); f.saveDecision();
  const input = JSON.stringify({ cwd: f.root, session_id: f.session, hook_event_name: 'PreToolUse', tool_name: 'Agent' });
  const results = await Promise.all(Array.from({ length: 16 }, () => new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [path.join(S, 'hook.cjs')], { env: { ...process.env, USERPROFILE: f.base, HOME: f.base }, stdio: ['pipe', 'pipe', 'pipe'] });
    let stdout = '', stderr = '';
    child.stdout.on('data', value => { stdout += value; }); child.stderr.on('data', value => { stderr += value; });
    child.on('error', reject); child.on('close', status => resolve({ status, stdout, stderr }));
    child.stdin.end(input);
  })));
  for (const result of results) { assert.equal(result.status, 0, JSON.stringify(result)); assert.deepEqual(JSON.parse(result.stdout), {}); assert.equal(result.stderr, ''); }
  assert.deepEqual(f.pre('Agent'), {});
});

test('无回执及结束后可写直接交接文件，仍检查真实路径并可新建阶段', t => {
  for (const status of [undefined, 'completed', 'cancelled']) {
    const f = fixture(t); f.prepare();
    if (status) { f.post('Bash', null, { command: f.command() }); f.save(f.card, { ...card(), status }); }
    const file = path.join(f.local, 'handoff', 'index.md');
    for (const tool of ['Write', 'Edit', 'MultiEdit']) assert.deepEqual(f.pre(tool, tool === 'MultiEdit' ? { edits: [{ file_path: file }] } : { file_path: file, content: '交接' }), {});
    for (const bad of [path.join(f.local, 'handoff', 'nested', 'x.md'), path.join(f.local, 'handoff', '..', 'bad.md'), path.join(f.local, 'handoff', 'bad.json')]) denied(f.pre('Write', { file_path: bad, content: 'x' }));
    const outside = path.join(f.base, 'outside'); fs.mkdirSync(outside);
    fs.symlinkSync(outside, path.join(f.local, 'handoff'), process.platform === 'win32' ? 'junction' : 'dir');
    denied(f.pre('Write', { file_path: file, content: 'x' }));
    fs.unlinkSync(path.join(f.local, 'handoff'));
    f.card = path.join(f.local, 'task-cards', 'next.json');
    f.save(f.card, { ...card(), id: 'next', phaseId: 'next-1' });
    f.post('Bash', null, { command: f.command() }); assert.deepEqual(f.pre('Agent'), {});
  }
  const f = fixture(t); denied(f.pre('Write', { file_path: path.join(f.local, 'handoff', 'x.md'), content: 'x' }));
});

test('HOLD 与无效 brief 或卡撤销跨轮活动回执，恢复后仍须重新路由', t => {
  for (const failure of ['hold', 'brief', 'card', 'broken-card', 'missing-card', 'inactive-card']) {
    const f = fixture(t); f.ready(); const old = f.turnId; f.turn();
    if (failure === 'brief') f.put(path.join(f.local, 'project-brief.json'), {});
    if (failure === 'card') f.put(f.card, { ...card(), workflowVersion: 2 });
    if (failure === 'broken-card') f.put(f.card, '{');
    if (failure === 'inactive-card') f.put(f.card, { ...card(), status: 'completed' });
    // The card may disappear after parseRoute confirms an existing regular file.
    const readFile = fs.readFileSync;
    if (failure === 'missing-card') fs.readFileSync = (file, ...args) => {
      if (file === f.card && fs.existsSync(file)) fs.unlinkSync(file);
      return readFile(file, ...args);
    };
    try { f.post('Bash', null, { command: f.command(failure === 'hold' ? '--codex red --claude red' : undefined) }); }
    finally { fs.readFileSync = readFile; }
    f.put(path.join(f.local, 'project-brief.json'), brief()); f.put(f.card, card());
    assert.equal(files(f.stateDir).some(file => file.endsWith('.' + old + '.json')), false);
    f.turn(); assert.equal(f.priorTurnId, '');
    f.put(path.join(f.local, 'input-decisions', f.turnId + '.json'), f.decision({ priorTurnId: old }));
    denied(f.pre('Agent'));
    f.post('Bash', null, { command: f.command() }); assert.deepEqual(f.pre('Agent'), {});
  }
});

test('主目录或其上级启用时 CLI 给提示且只读放行', t => {
  for (const parent of [false, true]) {
    const f = fixture(t), home = parent ? path.join(f.root, 'home') : f.root;
    fs.mkdirSync(home, { recursive: true });
    const run = (event, tool_name) => spawnSync(process.execPath, [path.join(S, 'hook.cjs')], { encoding: 'utf8', env: { ...process.env, USERPROFILE: home, HOME: home }, input: JSON.stringify({ cwd: f.root, session_id: 's', hook_event_name: event, tool_name }) });
    for (const event of ['PreToolUse', 'SessionStart', 'UserPromptSubmit']) {
      const result = run(event, 'Agent'); assert.equal(result.status, 0, result.stderr); assert.equal(result.stderr, '');
      const value = JSON.parse(result.stdout);
      assert.match(value.hookSpecificOutput.permissionDecisionReason || value.hookSpecificOutput.additionalContext, /请在具体项目目录启用，不要在用户主目录启用/);
    }
    const result = run('PreToolUse', 'Read'); assert.equal(result.status, 0); assert.deepEqual(JSON.parse(result.stdout), {});
  }
});

test('写入路径无效时拒绝，其他工具的 path 字段不参与文件解析', t => {
  const f = fixture(t); f.ready();
  const invalid = ['bad\0file'];
  if (process.platform === 'win32') {
    const drive = 'ZYXWVUTSRQPONMLKJIHGFED'.split('').find(letter => !fs.existsSync(letter + ':\\'));
    assert.ok(drive); invalid.push(drive + ':\\missing\\file');
  }
  for (const value of invalid) {
    for (const tool of ['Write', 'Edit', 'MultiEdit', 'NotebookEdit']) denied(f.pre(tool, { file_path: value }), /路径无效/);
    for (const tool of ['Agent', 'Bash', 'CustomTool', 'Read']) assert.deepEqual(f.pre(tool, { path: value }), {});
  }
});

test('文档明确 sources、交接、重试、路径和可写测试目录', () => {
  const reference = fs.readFileSync(path.join(skill, 'references/nimbalyst.md'), 'utf8');
  const guide = fs.readFileSync(path.join(skill, 'SKILL.md'), 'utf8');
  assert.ok(!reference.includes('非空字符串数组，可为空'));
  for (const word of ['单引号', '双引号', 'EPERM', '可写', '空字节', '活动回执']) assert.ok(reference.includes(word), word);
  assert.ok(guide.includes('只有“高”会挡住交付'));
});

for (const use of ['claude', 'codex']) {
  const other = use === 'claude' ? 'codex' : 'claude';
  const single = t => {
    const dir = makeInstall(use);
    const f = fixture(t);
    f.evaluate = require(path.join(dir, 'scripts', 'hook.cjs')).evaluate;
    f.route = path.join(dir, 'scripts', 'route.cjs');
    return f;
  };
  test(`use=${use}：只给这一家的额度即可记录 READY，不因缺另一家拦截`, t => {
    const f = single(t);
    f.prepare();
    const message = f.post('Bash', { output: '不可信输出' }, { command: f.command(`--${use} green --json`) });
    assert.match(message.hookSpecificOutput.additionalContext, new RegExp(`READY 已记录.*供应商 ${use}`));
    assert.deepEqual(f.pre('Agent'), {});
    // The other provider's level is irrelevant, so a red value for it changes nothing.
    f.prepare();
    f.post('Bash', { output: 'x' }, { command: f.command(`--${use} yellow --${other} red --json`) });
    assert.deepEqual(f.pre('Agent'), {});
    // This provider unusable: HOLD revokes the receipt, and the hold text does not send the user to the other provider.
    const hold = f.post('Bash', { output: 'x' }, { command: f.command(`--${use} red --json`) });
    assert.match(hold.hookSpecificOutput.additionalContext, /HOLD/);
    assert.doesNotMatch(hold.hookSpecificOutput.additionalContext, new RegExp(`--${other}|另一家`));
    denied(f.pre('Agent'));
  });
  test(`use=${use}：缺 READY 的提示用这一家的示例命令`, t => {
    const f = single(t);
    f.prepare();
    const reason = f.pre('Agent').hookSpecificOutput.permissionDecisionReason;
    assert.match(reason, new RegExp(`--${use} green --json`));
    assert.doesNotMatch(reason, new RegExp(`--${other}`));
  });
  test(`use=${use}：卡里 manager 写另一家拒绝写入，写这一家或省略可以`, t => {
    const f = single(t);
    f.prepare();
    const file = path.join(f.local, 'task-cards', 'second.json');
    denied(f.write(file, { ...card(), manager: other }), /manager/);
    assert.deepEqual(f.write(file, { ...card(), manager: use }), {});
    assert.deepEqual(f.write(file, card()), {});
  });
}
