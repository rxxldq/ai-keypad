'use strict';

// Node 18+, CommonJS, zero dependencies.
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const crypto = require('node:crypto');
const { decide } = require('./route.cjs');
const hash = value => crypto.createHash('sha256').update(value).digest('hex');
const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const text = value => typeof value === 'string' && value.trim().length > 0;
const reason = value => text(value) && value.trim().length >= 12;
const strings = value => Array.isArray(value) && value.every(text);
const pause = new Int32Array(new SharedArrayBuffer(4));
function retry(operation) {
  for (let attempt = 0; ; attempt++) {
    try { return operation(); }
    catch (error) {
      if (!['EPERM', 'EBUSY', 'EACCES'].includes(error.code) || attempt >= 20) throw error;
      Atomics.wait(pause, 0, 0, 40);
    }
  }
}
const read = file => JSON.parse(retry(() => fs.readFileSync(file, 'utf8')).replace(/^\uFEFF/, ''));
const same = (a, b) => process.platform === 'win32' ? a.toLowerCase() === b.toLowerCase() : a === b;
const routePath = fs.realpathSync(path.join(__dirname, 'route.cjs'));
const questionTool = name => /^(?:(?:mcp__[^_\s]+(?:_[^_\s]+)*__)?)?(AskUserQuestion|PromptForUserInput)$/.test(name || '');
const readOnly = name => ['Read', 'Glob', 'Grep', 'Skill', 'ToolSearch', 'TodoWrite', 'EnterPlanMode', 'ExitPlanMode'].includes(name) || questionTool(name);
const writing = name => ['Edit', 'Write', 'MultiEdit', 'NotebookEdit'].includes(name);
const reuseKinds = ['supplement', 'correction', 'continuation'];
const unchanged = ['scopeUnchanged', 'riskUnchanged', 'acceptanceUnchanged', 'executorUnchanged', 'toolsUnchanged'];

// Resolve the existing prefix, including directory links, before appending missing names.
function real(file) {
  let current = path.resolve(file);
  const tail = [];
  while (true) {
    try { return path.join(fs.realpathSync(current), ...tail.reverse()); }
    catch (error) {
      if (error.code !== 'ENOENT') throw error;
      // A dangling link must not become an apparently safe missing file.
      try { if (fs.lstatSync(current).isSymbolicLink()) throw new Error('路径含失效链接，请用户修复。'); }
      catch (failure) { if (failure.code !== 'ENOENT') throw failure; }
      const parent = path.dirname(current);
      if (parent === current) throw error;
      tail.push(path.basename(current));
      current = parent;
    }
  }
}
function inside(root, file) {
  const relative = path.relative(root, file);
  return relative === '' || (relative !== '..' && !relative.startsWith('..' + path.sep) && !path.isAbsolute(relative));
}
function project(cwd) {
  let root = real(cwd);
  while (true) {
    const policy = path.join(root, 'nimbalyst-local', 'manager-policy.json');
    let exists = true;
    try { fs.lstatSync(policy); } catch (error) { if (error.code === 'ENOENT') exists = false; else throw error; }
    if (exists) {
      try {
        if (!inside(root, real(policy))) throw new Error('启用文件越出项目。');
        const config = read(policy);
        if (!object(config) || typeof config.enabled !== 'boolean' || config.schemaVersion !== 1) throw new Error('启用字段无效。');
        return { root, enabled: config.enabled };
      } catch { return { root, enabled: true, invalid: true }; }
    }
    const parent = path.dirname(root);
    if (parent === root) return null;
    root = parent;
  }
}

function briefProblems(b) {
  if (!object(b)) return ['需求记录须为 JSON 对象。'];
  const errors = [];
  for (const [field, expected] of Object.entries({ schemaVersion: 1, status: 'confirmed', answersSource: 'user' })) {
    if (b[field] !== expected) errors.push(`${field} 请填 ${JSON.stringify(expected)}。`);
  }
  for (const field of ['goal', 'requirementsSummary']) if (!text(b[field])) errors.push(`${field} 请填非空字符串。`);
  if (!strings(b.acceptanceCriteria) || !b.acceptanceCriteria.length) errors.push('acceptanceCriteria 请填至少一项非空字符串。');
  for (const [field, choices] of Object.entries({ importance: ['low', 'normal', 'high', 'critical'], priority: ['economy', 'balanced', 'quality'], urgency: ['relaxed', 'normal', 'urgent'], agentTier: ['manager-decides', 'mid', 'high'] })) {
    if (!choices.includes(b[field])) errors.push(`${field} 请填 ${choices.join(' / ')}。`);
  }
  if (b.deadline !== undefined && !text(b.deadline)) errors.push('deadline 请填非空字符串，或省略。');
  if (b.agentAssignments !== undefined && (!object(b.agentAssignments) || !Object.values(b.agentAssignments).every(text))) errors.push('agentAssignments 请填任务名到非空字符串的对象，或省略。');
  return errors;
}
function cardProblems(c) {
  if (!object(c)) return ['任务卡须为 JSON 对象。'];
  const errors = [];
  const base = decide(c);
  if (base.code === 'CARD_INVALID') errors.push(base.reason);
  if (c.workflowVersion !== 1) errors.push('workflowVersion 请填 1。');
  if (!text(c.phaseId)) errors.push('phaseId 请填非空字符串。');
  if (c.status !== undefined && !['active', 'completed', 'cancelled', 'paused', 'failed', 'blocked'].includes(c.status)) errors.push('status 请填 active / completed / cancelled / paused / failed / blocked，或省略。');
  const p = c.executionPlan;
  if (!object(p) || !['worker', 'existing-script', 'manager-direct'].includes(p.mode)) errors.push('executionPlan.mode 请填 worker / existing-script / manager-direct。');
  if (!reason(p?.reason)) errors.push('executionPlan.reason 请填至少 12 字符的理由。');
  if (p?.mode === 'worker' && !text(p.deliverable)) errors.push('executionPlan.deliverable 请填 worker 的具体交付物。');
  if (p?.mode === 'existing-script' && !text(c.existingScript)) errors.push('existingScript 请填非空脚本路径。');
  if (text(c.existingScript) && p?.mode !== 'existing-script') errors.push('existingScript 非空时，executionPlan.mode 请改为 existing-script。');
  if (p?.mode === 'manager-direct' && !['planning', 'review'].includes(c.kind) && !(c.userRequestedManagerDirect === true && reason(c.userInstructionEvidence))) errors.push('经理直接实施须填 userRequestedManagerDirect=true 和至少 12 字符的真实 userInstructionEvidence。');
  if (c.userRequestedManagerDirect !== undefined && typeof c.userRequestedManagerDirect !== 'boolean') errors.push('userRequestedManagerDirect 请填布尔值。');
  if (c.userInstructionEvidence !== undefined && !text(c.userInstructionEvidence)) errors.push('userInstructionEvidence 请填非空字符串。');
  if (c.kind === 'implementation') {
    const s = c.solution;
    if (!object(s) || !['reuse', 'adapt', 'build', 'existing-project'].includes(s.method)) errors.push('solution.method 请填 reuse / adapt / build / existing-project。');
    if (!reason(s?.reason)) errors.push('solution.reason 请填至少 12 字符的具体理由。');
    if (!strings(s?.sources) || (s?.method !== 'existing-project' && s.sources.length === 0)) errors.push('solution.sources 请填字符串数组；reuse / adapt / build 至少填一个来源。');
  }
  return errors;
}
function decisionProblems(d, turn) {
  if (!object(d)) return ['输入分类须为 JSON 对象。'];
  const errors = [];
  if (d.schemaVersion !== 1) errors.push('schemaVersion 请填 1。');
  if (!/^[a-zA-Z0-9_-]+$/.test(d.turnId || '') || d.turnId !== turn?.turnId) errors.push('turnId 请使用本轮提示给出的完整值。');
  if (!/^[a-f0-9]{64}$/.test(d.promptHash || '') || d.promptHash !== turn?.promptHash) errors.push('promptHash 请使用本轮提示给出的哈希。');
  if (!['new-requirement', ...reuseKinds, 'question', 'status', 'notification', 'cancel'].includes(d.kind)) errors.push('kind 请使用文档中的输入分类。');
  if (!reason(d.reason)) errors.push('reason 请填至少 12 字符的分类依据。');
  if (reuseKinds.includes(d.kind)) {
    for (const field of ['priorTurnId', 'taskId', 'phaseId']) if (!text(d[field])) errors.push(`${field} 请引用活动阶段的标识。`);
    for (const field of unchanged) if (d[field] !== true) errors.push(`${field} 仅在确实未变时填 true；有变化请写新需求并重新路由。`);
  }
  return errors;
}

function nonemptyAnswer(value) {
  if (typeof value === 'string') return value.trim().length > 0;
  if (Array.isArray(value)) return value.length > 0 && value.every(nonemptyAnswer);
  if (!object(value) || value.cancelled || value.canceled || value.error || value.isError || value.is_error) return false;
  switch (value.type) {
    case 'singleSelect': return text(value.selectedId) && (value.selectedId !== '__other__' || text(value.otherText));
    case 'multiSelect': return strings(value.selectedIds) && value.selectedIds.length > 0;
    case 'reorder': return strings(value.orderedIds) && value.orderedIds.length > 0;
    case 'editText': return text(value.text);
    case 'confirm': return typeof value.value === 'boolean';
    default: return false;
  }
}
function questionAnswers(response, depth = 0) {
  if (depth > 12) return false;
  if (typeof response === 'string') {
    try { return questionAnswers(JSON.parse(response), depth + 1); } catch { return false; }
  }
  if (!object(response) || response.isError || response.is_error || response.error || response.cancelled || response.canceled || ['cancelled', 'canceled', 'error'].includes(response.status)) return false;
  if (response.respondedBy && !['desktop', 'mobile', 'user'].includes(response.respondedBy)) return false;
  if (object(response.answers) && Object.values(response.answers).some(nonemptyAnswer)) return true;
  return Array.isArray(response.content) && response.content.some(part => part?.type === 'text' && questionAnswers(part.text, depth + 1));
}

function parseRoute(input, root, cwd) {
  if (!['Bash', 'PowerShell'].includes(input.tool_name)) return null;
  const command = input.tool_input?.command;
  if (!text(command) || /[\r\n\u2018-\u201f]/.test(command)) return null;
  const tokens = [];
  const re = /\s*(?:"([^"\r\n]*)"|'([^'\r\n]*)'|([^\s'"\r\n]+))/gy;
  let end = 0;
  while (end < command.length) {
    if (!command.slice(end).trim()) break;
    re.lastIndex = end;
    const match = re.exec(command);
    if (!match) return null;
    if (match[1] !== undefined && (/[$`]/.test(match[1]) || match[1].endsWith('\\'))) return null;
    if (match[3] !== undefined && /[&;|$`<>%!()]/.test(match[3])) return null;
    if (match[3] !== undefined && input.tool_name === 'Bash' && match[3].includes('\\')) return null;
    tokens.push(match[1] ?? match[2] ?? match[3]);
    end = re.lastIndex;
    if (end < command.length && !/\s/.test(command[end])) return null;
  }
  try {
    if (tokens.length < 3 || tokens[0] !== 'node' || !path.isAbsolute(tokens[1]) || !same(real(tokens[1]), routePath)) return null;
    const cardPath = real(path.resolve(cwd, tokens[2]));
    const cards = real(path.join(root, 'nimbalyst-local', 'task-cards'));
    if (!inside(root, cards) || !same(path.dirname(cardPath), cards) || path.extname(cardPath).toLowerCase() !== '.json' || !fs.statSync(cardPath).isFile()) return null;
    const overrides = {}, seen = new Set();
    let usage;
    for (let i = 3; i < tokens.length; i++) {
      const option = tokens[i];
      if (!['--claude', '--codex', '--usage', '--json'].includes(option) || seen.has(option)) return null;
      seen.add(option);
      if (option === '--json') continue;
      const value = tokens[++i];
      if (!text(value) || value.startsWith('--')) return null;
      if (option === '--usage') {
        usage = real(path.resolve(cwd, value));
        if (!fs.statSync(usage).isFile()) return null;
      } else if (['green', 'yellow', 'red'].includes(value)) overrides[option.slice(2)] = value;
      else return null;
    }
    return { cardPath, overrides, usage };
  } catch { return null; }
}
function atomic(file, value) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const temporary = file + '.' + crypto.randomUUID() + '.tmp';
  try { fs.writeFileSync(temporary, JSON.stringify(value) + '\n', { mode: 0o600, flag: 'wx' }); retry(() => fs.renameSync(temporary, file)); }
  finally { if (fs.existsSync(temporary)) fs.unlinkSync(temporary); }
}
function optional(file) {
  try { return read(file); } catch (error) { if (error.code === 'ENOENT') return null; throw error; }
}
const context = (event, message) => ({ hookSpecificOutput: { hookEventName: event, additionalContext: message } });
const deny = message => ({ hookSpecificOutput: { hookEventName: 'PreToolUse', permissionDecision: 'deny', permissionDecisionReason: message } });

function evaluate(input, options = {}) {
  if (!object(input)) throw new Error('输入须为 JSON 对象。');
  if (input.agent_id !== undefined && input.agent_id !== null) return {};
  const cwd = path.resolve(input.cwd || process.cwd());
  const p = project(cwd);
  if (!p || !p.enabled) return {};
  const event = input.hook_event_name;
  const tool = input.tool_name;
  if (event === 'PreToolUse' && readOnly(tool)) return {};
  if (p.invalid) return event === 'PreToolUse' ? deny('manager-policy.json 损坏或字段无效，请用户本人修好 schemaVersion=1、enabled=true/false。') : context(event, '请用户修好 nimbalyst-local/manager-policy.json。');
  const root = p.root;
  const local = path.join(root, 'nimbalyst-local');
  const sessionId = hash(String(input.session_id || ''));
  const stateDir = real(options.stateDir || path.join(os.homedir(), '.manager-worker-policy', 'state'));
  if (inside(root, stateDir)) {
    const message = '请在具体项目目录启用，不要在用户主目录启用。状态目录须在项目外。';
    return event === 'PreToolUse' ? deny(message) : ['SessionStart', 'UserPromptSubmit'].includes(event) ? context(event, message) : {};
  }
  const projectDir = path.join(stateDir, hash(process.platform === 'win32' ? root.toLowerCase() : root));
  const stateFile = path.join(projectDir, sessionId + '.json');
  const answerFile = path.join(projectDir, 'answers.json');
  let state = optional(stateFile) || {};
  const answered = !!optional(answerFile)?.time;
  const receiptFile = turnId => {
    if (!/^[a-zA-Z0-9_-]+$/.test(turnId || '')) throw new Error('轮次标识无效。');
    return path.join(projectDir, sessionId + '.' + turnId + '.json');
  };
  const revokedFile = turnId => receiptFile(turnId).replace(/\.json$/, '.revoked.json');
  const saveState = () => atomic(stateFile, state);
  const briefPath = real(path.join(local, 'project-brief.json'));
  let brief, briefHash;
  if (inside(root, briefPath)) {
    try { const bytes = fs.readFileSync(briefPath); brief = JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/, '')); briefHash = hash(bytes); }
    catch (error) { if (!['ENOENT'].includes(error.code) && !(error instanceof SyntaxError)) throw error; }
  }
  const briefValid = briefProblems(brief).length === 0;
  const ask = '先用 AskUserQuestion 或 Nimbalyst 的 PromptForUserInput 一次问清重要性、成本或质量、时限、模型档位；已答的不重复问。真实回答后用 Write 保存合法 project-brief.json。';
  if (event === 'SessionStart') return context(event, briefValid ? '沿用已确认需求，按消息类型处理；实施先写任务卡并路由，补充可按 input-decision 继承。' : (answered ? '沿用已答偏好，用 Write 修好 project-brief.json。' : ask));
  if (event === 'UserPromptSubmit') {
    if (!text(input.session_id)) throw new Error('缺 session_id，请检查宿主事件。');
    state = { turnId: crypto.randomUUID(), promptHash: hash(String(input.prompt || '')), ...(state.activeTurnId ? { activeTurnId: state.activeTurnId } : {}), time: Date.now() };
    saveState();
    return context(event, `turnId=${state.turnId}\npromptHash=${state.promptHash}\npriorTurnId=${state.activeTurnId || ''}\ninput-decision=${path.join(local, 'input-decisions', state.turnId + '.json')}`);
  }
  if (event === 'PostToolUse' && questionTool(tool) && questionAnswers(input.tool_response)) {
    atomic(answerFile, { sessionId, time: Date.now() });
    return {};
  }
  const route = parseRoute(input, root, cwd);
  function currentReceipt(r, expectedTurn) {
    if (!r || !text(input.session_id) || r.sessionId !== sessionId || r.turnId !== expectedTurn || r.briefHash !== briefHash) return false;
    if (r.inherited && fs.existsSync(revokedFile(expectedTurn))) return false;
    const cardPath = real(r.cardPath);
    const cards = real(path.join(local, 'task-cards'));
    if (!inside(root, cards) || !same(path.dirname(cardPath), cards)) return false;
    try {
      const bytes = fs.readFileSync(cardPath), card = JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/, ''));
      return hash(bytes) === r.cardHash && card.id === r.taskId && card.phaseId === r.phaseId && (card.status === undefined || card.status === 'active') && cardProblems(card).length === 0 && card.executionPlan.mode === r.executionPlan?.mode;
    } catch (error) { if (error.code === 'ENOENT' || error instanceof SyntaxError) return false; throw error; }
  }
  if (event === 'PostToolUse' && route) {
    if (!state.turnId || !text(input.session_id)) return {};
    // Revoke the active phase too, so a later continuation cannot revive it.
    const file = receiptFile(state.turnId);
    atomic(revokedFile(state.turnId), { turnId: state.turnId, time: Date.now() });
    for (const turn of new Set([state.turnId, state.activeTurnId].filter(Boolean))) {
      try { retry(() => fs.unlinkSync(receiptFile(turn))); } catch (error) { if (error.code !== 'ENOENT') throw error; }
    }
    delete state.activeTurnId;
    saveState();
    let bytes, card;
    try { bytes = retry(() => fs.readFileSync(route.cardPath)); card = JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/, '')); }
    catch (error) {
      if (error.code === 'ENOENT' || error instanceof SyntaxError) return context(event, '未记录 READY；先修好活动任务卡，再重新路由。');
      throw error;
    }
    if (!answered || !briefValid || cardProblems(card).length || (card.status !== undefined && card.status !== 'active')) return context(event, '未记录 READY；先修好需求记录和活动任务卡，再重新路由。');
    const result = decide(card, read(path.join(__dirname, '..', 'config.json')), route.usage ? read(route.usage) : {}, route.overrides);
    if (result.status !== 'READY') return context(event, `HOLD，当前轮回执已失效。${result.reason} ${result.next}`);
    atomic(file, { sessionId, turnId: state.turnId, cardPath: route.cardPath, cardHash: hash(bytes), briefHash, taskId: card.id, phaseId: card.phaseId, executionPlan: { mode: card.executionPlan.mode }, provider: result.provider, model: result.model, time: Date.now() });
    state.activeTurnId = state.turnId;
    saveState();
    return context(event, `READY 已记录。执行方式 ${card.executionPlan.mode}，供应商 ${result.provider}，模型 ${result.model || '既有脚本'}；按此结果派发，仍须验收。`);
  }
  if (event !== 'PreToolUse') return {};
  const data = input.tool_input || {};
  const paths = [];
  if (writing(tool)) {
    try {
      for (const value of [data.file_path, data.filePath, data.path, data.notebook_path, ...(Array.isArray(data.edits) ? data.edits.map(edit => edit?.file_path || edit?.filePath || edit?.path || data.file_path) : [])]) {
        if (text(value)) paths.push(real(path.resolve(cwd, value)));
      }
    } catch { return deny('路径无效，请检查文件路径、盘符和目录链接。'); }
  }
  const policy = real(path.join(local, 'manager-policy.json'));
  if (writing(tool) && paths.some(file => same(file, policy))) return deny('manager-policy.json 只由用户本人启用或关闭，请用户修改。');
  const one = paths.length === 1 ? paths[0] : null;
  const content = () => { try { return JSON.parse(data.content); } catch { return null; } };
  if (tool === 'Write' && one && same(one, briefPath) && inside(root, one)) {
    if (!answered) return deny(ask);
    const errors = briefProblems(content());
    return errors.length ? deny(errors.join('\n')) : {};
  }
  if (!briefValid || !answered) return deny(answered ? '用 Write 修好 project-brief.json：' + briefProblems(brief).join('\n') : ask);
  const handoff = real(path.join(local, 'handoff'));
  if (['Write', 'Edit', 'MultiEdit'].includes(tool) && paths.length && inside(root, handoff) && inside(real(local), handoff) && paths.every(file => same(path.dirname(file), handoff) && path.extname(file).toLowerCase() === '.md')) return {};
  const cards = real(path.join(local, 'task-cards'));
  if (tool === 'Write' && one && inside(root, cards) && same(path.dirname(one), cards) && path.extname(one).toLowerCase() === '.json') {
    const errors = cardProblems(content());
    return errors.length ? deny(errors.join('\n')) : {};
  }
  const decisionPath = state.turnId ? real(path.join(local, 'input-decisions', state.turnId + '.json')) : null;
  if (tool === 'Write' && one && decisionPath && inside(root, decisionPath) && same(one, decisionPath)) {
    const errors = decisionProblems(content(), state);
    return errors.length ? deny(errors.join('\n')) : {};
  }
  if (route) return {};
  let receipt = state.turnId ? optional(receiptFile(state.turnId)) : null;
  if (!receipt && state.turnId && !fs.existsSync(revokedFile(state.turnId)) && state.activeTurnId && decisionPath && inside(root, decisionPath)) {
    const d = optional(decisionPath), prior = optional(receiptFile(state.activeTurnId));
    if (!decisionProblems(d, state).length && reuseKinds.includes(d.kind) && d.priorTurnId === state.activeTurnId && d.taskId === prior?.taskId && d.phaseId === prior?.phaseId && currentReceipt(prior, state.activeTurnId)) {
      // A concurrent hook may already have completed this inheritance.
      receipt = optional(receiptFile(state.turnId));
      if (!currentReceipt(receipt, state.turnId)) {
        receipt = { ...prior, turnId: state.turnId, inherited: true, time: Date.now() };
        atomic(receiptFile(state.turnId), receipt);
      }
      state.activeTurnId = state.turnId;
      saveState();
    }
  }
  if (currentReceipt(receipt, state.turnId)) {
    if (receipt.executionPlan.mode === 'worker' && writing(tool) && (!paths.length || paths.some(file => !inside(real(local), file) || !inside(root, file)))) return deny('本卡使用 worker，请把实施文件交给原 worker；经理只写 nimbalyst-local/ 内的流程文件。');
    return {};
  }
  const quote = file => /[\u2018-\u201f]/.test(file) ? null : /[$`]/.test(file) ? (file.includes("'") ? null : `'${file}'`) : `"${file}"`;
  const quotedRoute = quote(routePath), quotedCard = quote(path.join(local, 'task-cards', '<名>.json'));
  if (!quotedRoute || !quotedCard) return deny('当前轮缺有效 READY。路径含弯引号，或同时含单引号和 $ 或反引号，请换路径后重新路由。');
  // With a single enabled provider the example names that provider; otherwise it keeps the original wording.
  let hintUse = 'codex';
  try { const use = read(path.join(__dirname, '..', 'config.json')).use; if (use === 'claude' || use === 'codex') hintUse = use; } catch { /* keep default */ }
  const routeHint = `node ${quotedRoute} ${quotedCard} --${hintUse} green --json`;
  return deny(`当前轮缺有效 READY。先用 Write 保存合法活动任务卡，再按实际额度运行：${routeHint}\n命令单独执行，不加连接符、重定向或变量。`);
}

function main() {
  let input;
  try { input = JSON.parse(fs.readFileSync(0, 'utf8')); }
  catch { process.stderr.write('hook 输入不是有效 JSON。\n'); return 1; }
  try { process.stdout.write(JSON.stringify(evaluate(input)) + '\n'); return 0; }
  catch (error) {
    process.stderr.write(`hook 内部错误：${error.code || '处理失败'}，请检查文件权限、JSON 和状态目录。\n`);
    let enabled = false;
    try { enabled = !!project(input?.cwd || process.cwd())?.enabled; } catch { enabled = true; }
    return input?.hook_event_name === 'PreToolUse' && enabled ? 2 : 1;
  }
}
module.exports = { evaluate, briefProblems, cardProblems, decisionProblems };
if (require.main === module) process.exitCode = main();
