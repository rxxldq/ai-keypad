#!/usr/bin/env node
'use strict';
// Checks README.md and README.en.md for banned phrasing and broken relative links.
// Usage: node scripts/check-readme.cjs [file ...]
// Fenced code blocks are skipped. Inline code and link targets are blanked before phrase checks.
// Exit 0 when clean, 1 when any problem is found, 2 on usage errors.

const fs = require('fs');
const path = require('path');

const ROOT = path.resolve(__dirname, '..');
const DEFAULT_FILES = ['README.md', 'README.en.md'];

const ZH = [
  [/不是[^。！？\n]{0,40}而是/, '改成直接说结论，例如“这是 B”'],
  [/而不是/, '删掉对比，只写做了什么'],
  [/(不仅|不只|不光)[^。！？\n]{0,40}还/, '拆成两句，各写一个事实'],
  [/并非[^。！？\n]{0,40}而是/, '改成直接说结论'],
  [/真正的/, '删掉“真正的”'],
  [/赋能/, '写具体做了什么'],
  [/助力/, '写具体做了什么'],
  [/打造/, '改成“做”“写”“提供”'],
  [/一站式/, '写具体包含什么'],
  [/轻松/, '删掉，或写具体步骤数'],
  [/无缝/, '写具体怎么衔接'],
  [/值得注意的是/, '直接写这件事'],
  [/总之/, '删掉总结句'],
  [/——/, '改用句号或逗号'],
];

const EN = [
  [/\bnot\s+(just|only)\b/i, 'State the point directly'],
  [/\bnot\b[^.!?\n]{1,60}\bbut\b/i, 'Say what it is, drop the contrast'],
  [/\bisn't\b[^.!?\n]{1,60}\bit's\b/i, 'Say what it is, drop the contrast'],
  [/\bis not\b[^.!?\n]{1,60}\bit is\b/i, 'Say what it is, drop the contrast'],
  [/\brather than\b/i, 'Drop the comparison, say what it does'],
  [/\binstead of\b/i, 'Drop the comparison, say what it does'],
  [/[\u2014\u2013]/, 'Use a period or a comma'],
  [/,\s+(helping|ensuring|allowing|enabling|making|giving|letting|providing|keeping|offering|saving)\b/i, 'Cut the trailing -ing clause or make it its own sentence'],
  [/\b(seamless|seamlessly|leverage|leverages|leveraging|robust|empower|empowers|delve|crucial|comprehensive)\b/i, 'Use a plain word or a number'],
  [/\bwhether you(?:'re| are)\b/i, 'Name the actual reader'],
  [/\bsay goodbye to\b/i, 'Delete the slogan'],
  [/\b(she|her|hers|he|his|him)\b/i, 'Use the name or a neutral wording'],
];

const EMOJI = /\p{Extended_Pictographic}/u;
const HEADING_OK = new Set(['Claude', 'Code', 'Codex', 'GitHub', 'Node', 'ZIP', 'README', 'SKILL.md', 'MIT', 'READY', 'HOLD', 'JSON', 'PowerShell', 'macOS', 'Linux', 'Windows', 'Cursor', 'Lauren', 'Tan', 'Download', 'pstack', 'Nimbalyst']);

function stripInline(line) {
  return line
    .replace(/`[^`]*`/g, (m) => ' '.repeat(m.length))
    .replace(/\]\([^)]*\)/g, (m) => '] ' + ' '.repeat(Math.max(0, m.length - 2)))
    .replace(/https?:\/\/\S+/g, (m) => ' '.repeat(m.length));
}

function slug(h) {
  return h.toLowerCase().replace(/`/g, '').replace(/[^\p{L}\p{N}\s-]/gu, '').trim().replace(/\s+/g, '-');
}

function checkFile(file) {
  const abs = path.resolve(process.cwd(), file);
  const rel = path.relative(process.cwd(), abs) || file;
  const problems = [];
  const add = (n, hit, fix) => problems.push(`${rel}:${n} ${hit} -> ${fix}`);
  if (!fs.existsSync(abs)) { problems.push(`${rel}:0 file not found -> create it or fix the path`); return problems; }
  const lines = fs.readFileSync(abs, 'utf8').replace(/^\uFEFF/, '').split(/\r?\n/);
  const isEn = /\.en\.md$/i.test(abs);
  const dir = path.dirname(abs);
  const heads = new Set();
  let fenced = false;
  const body = []; // [lineNo, rawLine]

  lines.forEach((raw, i) => {
    if (/^\s*(```|~~~)/.test(raw)) { fenced = !fenced; return; }
    if (fenced) return;
    body.push([i + 1, raw]);
    const h = /^#{1,6}\s+(.*)$/.exec(raw);
    if (h) heads.add(slug(h[1]));
  });

  for (const [n, raw] of body) {
    const text = stripInline(raw);
    const rules = isEn ? EN : ZH;
    for (const [re, fix] of rules) {
      const m = re.exec(text);
      if (m) add(n, JSON.stringify(m[0]), fix);
    }
    const em = EMOJI.exec(text);
    if (em) add(n, JSON.stringify(em[0]), 'remove emoji');
    if (/^\s*[-*+]\s+\*\*[^*]+\*\*\s*[:：]/.test(raw)) add(n, 'bold label with colon', 'write a plain sentence, no bold label');
    if (!isEn && /^\s*(?:[-*+]\s+)?[^。！？\n|]{1,40}[？?]/.test(text) && !/^\s*\|/.test(text)) {
      const q = /^\s*(?:[-*+]\s+)?[^。！？\n|]{1,40}[？?]/.exec(text)[0];
      add(n, JSON.stringify(q.trim()), '不用反问开头，直接陈述');
    }
    const hh = /^(#{1,6})\s+(.*)$/.exec(raw);
    if (hh && isEn) {
      const words = stripInline(hh[2]).split(/\s+/).filter(Boolean).slice(1);
      const bad = words.find((w) => /^[A-Z][a-z]+$/.test(w) && !HEADING_OK.has(w));
      if (bad) add(n, JSON.stringify(hh[2]), `use sentence case (lowercase "${bad}")`);
    }
    // relative links
    const re = /\[[^\]]*\]\(([^)\s]+)(?:\s+"[^"]*")?\)/g;
    let m;
    const noInline = raw.replace(/`[^`]*`/g, (x) => ' '.repeat(x.length));
    while ((m = re.exec(noInline))) {
      const target = m[1];
      if (/^(https?:|mailto:)/i.test(target)) continue;
      if (target.startsWith('#')) {
        if (!heads.has(target.slice(1).toLowerCase())) add(n, target, 'anchor not found, fix the heading or the link');
        continue;
      }
      const p = decodeURIComponent(target.split('#')[0]);
      if (!fs.existsSync(path.resolve(dir, p))) add(n, target, 'file does not exist, fix the path or create the file');
    }
  }

  // each README links to its sibling on the first non-empty line after the title
  const titleIdx = body.findIndex(([, l]) => /^#\s/.test(l));
  const after = body.slice(titleIdx + 1).find(([, l]) => l.trim());
  const sibling = isEn ? 'README.md' : 'README.en.md';
  if (titleIdx < 0 || !after || !after[1].includes(`](${sibling})`)) {
    add(after ? after[0] : 1, 'missing language link', `put a link to ${sibling} on the first line under the title`);
  }
  return problems;
}

const files = process.argv.length > 2 ? process.argv.slice(2) : DEFAULT_FILES.map((f) => path.join(ROOT, f));
const all = files.flatMap(checkFile);
if (all.length) {
  console.log(all.join('\n'));
  console.log(`\n${all.length} problem(s) found.`);
  process.exit(1);
}
console.log(`OK: ${files.length} file(s) checked.`);
