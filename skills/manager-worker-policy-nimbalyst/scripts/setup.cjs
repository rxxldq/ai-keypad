'use strict';

const path = require('node:path');
function setup(args) {
  if (args.length !== 1 || !args[0].trim()) throw new Error('用法：node scripts/setup.cjs <项目目录>');
  const root = path.resolve(args[0]);
  const hook = path.resolve(__dirname, 'hook.cjs');
  const command = { type: 'command', command: 'node', args: [hook], timeout: 10 };
  const hooks = {};
  for (const event of ['SessionStart', 'UserPromptSubmit', 'PreToolUse', 'PostToolUse']) {
    hooks[event] = [{ ...(event.endsWith('ToolUse') ? { matcher: '.*' } : {}), hooks: [{ ...command, args: [...command.args] }] }];
  }
  return `${JSON.stringify({ file: path.join(root, 'nimbalyst-local', 'manager-policy.json'), content: { schemaVersion: 1, enabled: true } }, null, 2)}\n\n${JSON.stringify({ hooks }, null, 2)}\n`;
}
module.exports = { setup };
if (require.main === module) {
  try { process.stdout.write(setup(process.argv.slice(2))); }
  catch (error) { process.stderr.write(error.message + '\n'); process.exitCode = 1; }
}
