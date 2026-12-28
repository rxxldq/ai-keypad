import assert from "node:assert/strict";
import { readFile, access } from "node:fs/promises";
import test from "node:test";
import {
  advance, answerApproval, approvalChoices, apps, chatSteps, chooseApp, closeApprovalChat, closeWork, draftForApp,
  explanationAfterViewChange, initialState, noticeTime, openApprovalChat, openWork, peopleOf, refreshLimit,
  refreshTime, refreshUsage, resetDemo, sendMessage, stepTime, suggestionTarget, switchWork,
  toggleCollapsed, toggleDetails, toggleMinimized, toggleTask, visibleChats, workChats
} from "../app.js";
import { strings } from "../strings.js";

for (const choice of approvalChoices) {
  test("approval: " + choice, () => {
    const state = toggleDetails(initialState(), "pricing");
    assert.strictEqual(answerApproval(state, choice, 90), state);
    const open = openApprovalChat(state);
    assert.equal(open.expanded, "pricing");
    const next = answerApproval(open, choice, 100);
    const chat = next.chats.find(chat => chat.id === "pricing");
    assert.equal(chat.status, choice === "reject" ? "idle" : "running");
    assert.equal(chat.response, choice);
    assert.equal(state.chats[0].status, "waiting");
    assert.equal(next.expanded, "pricing");
    assert.equal(next.approvalChatOpen, false);
    assert.equal(next.tried.approval, true);
    assert.deepEqual(next.notice, { key: "result.clicked", args: ["action." + choice], until: 100 + noticeTime });
    assert.strictEqual(answerApproval(next, choice, 110), next);
  });
}

test("opening the pending Codex chat enables approval until another app opens", () => {
  const state = initialState();
  const open = openApprovalChat(state);
  assert.equal(open.approvalChatOpen, true);
  assert.equal(open.expanded, null);
  const switched = chooseApp(open, "Claude", 100);
  assert.equal(switched.approvalChatOpen, false);
  assert.strictEqual(answerApproval(switched, "approve", 200), switched);
});

test("opening another chat's row locks Codex approval again", () => {
  const opened = openApprovalChat(toggleDetails(initialState(), "pricing"));
  const switched = closeApprovalChat(opened);
  const ready = { key: "page.approvalChatReady", args: [] };
  assert.equal(explanationAfterViewChange(opened, switched, ready), null);
  assert.equal(switched.approvalChatOpen, false);
  assert.equal(switched.chats[0].status, "waiting");
  const reopened = switched;
  assert.deepEqual(suggestionTarget(reopened, "approval"), { id: "open-pricing" });
  assert.strictEqual(answerApproval(reopened, "approve", 200), reopened);
});

test("hint explanations clear when the panel view changes", () => {
  const state = initialState();
  const hint = { key: "page.hintCollapsed", args: [] };
  const other = { key: "page.openChat", args: ["Claude"] };
  for (const next of [toggleMinimized(state), toggleCollapsed(state), toggleDetails(state, "report")]) {
    assert.equal(explanationAfterViewChange(state, next, hint), null);
    assert.strictEqual(explanationAfterViewChange(state, next, other), other);
  }
  assert.strictEqual(explanationAfterViewChange(state, { ...state, language: "zh" }, hint), hint);
});
test("the panel puts idle chats below running chats", () => {
  const state = initialState();
  assert.deepEqual(visibleChats(state).map(chat => chat.id), ["pricing", "meeting", "report", "budget", "event"]);
  const next = sendMessage(chooseApp(state, "Codex", 100), "New task");
  assert.deepEqual(visibleChats(next).map(chat => chat.id), ["pricing", "meeting", "new-1", "report", "budget"]);
});

test("suggestions preserve open details and explain when the target is hidden", () => {
  const state = initialState();
  const plan = toggleDetails(state, "report");
  assert.deepEqual(suggestionTarget(plan, "plan"), { id: "chat-report" });
  assert.deepEqual(suggestionTarget(plan, "approval"), { reason: "page.hintExpanded" });
  const approval = toggleDetails(state, "pricing");
  assert.deepEqual(suggestionTarget(state, "approval"), { id: "chat-pricing" });
  assert.deepEqual(suggestionTarget(approval, "approval"), { id: "open-pricing" });
  assert.deepEqual(suggestionTarget(openApprovalChat(approval), "approval"), { id: "choice-approve" });
  assert.deepEqual(suggestionTarget(state, "work"), { id: "roles" });
  assert.deepEqual(suggestionTarget(toggleCollapsed(state), "plan"), { reason: "page.hintCollapsed" });
  assert.deepEqual(suggestionTarget(toggleMinimized(state), "chat"), { reason: "page.hintMinimized" });
  let full = state;
  for (let index = 0; index < 4; index++) {
    full = sendMessage(chooseApp(full, "Claude", 100), "Task " + index);
  }
  assert.deepEqual(suggestionTarget(full, "plan"), { reason: "page.hintRecent" });
});

test("an app change preserves a typed draft and replaces only blank or example text", () => {
  const typed = "  My own task\nwith a second line  ";
  assert.equal(draftForApp(typed, "zh"), typed);
  assert.equal(draftForApp("  \n ", "zh"), strings.zh["page.example"]);
  assert.equal(draftForApp(strings.en["page.example"], "zh"), strings.zh["page.example"]);
});
test("the weekly report advances step by step, finishes, and stays expanded", () => {
  const report = state => state.chats.find(chat => chat.id === "report");
  const total = chatSteps.report.length;
  let state = toggleDetails(initialState(500), "report");
  assert.equal(report(state).done, 1);
  assert.strictEqual(advance(state, 500 + stepTime - 1), state);
  for (let i = 1; i < total; i++) {
    state = advance(state, 500 + i * stepTime);
    assert.equal(report(state).done, i + 1);
    assert.equal(report(state).status, i + 1 === total ? "done" : "running");
    assert.equal(state.expanded, "report");
  }
  assert.deepEqual(report(advance(initialState(500), 500 + 10 * stepTime)).done, total);
  assert.equal(state.chats.find(chat => chat.id === "budget").status, "running");
  assert.equal(state.chats.find(chat => chat.id === "pricing").status, "waiting");
});

test("an approved chat goes on with its steps; a denied one does not", () => {
  const open = openApprovalChat(toggleDetails(initialState(), "pricing"));
  const pricing = state => state.chats.find(chat => chat.id === "pricing");
  assert.equal(pricing(advance(answerApproval(open, "approve", 100), 100 + stepTime)).done, 2);
  assert.equal(pricing(advance(answerApproval(open, "reject", 100), 100 + stepTime)).done, 1);
});

test("any chat expands, and only a second click closes it", () => {
  for (const { id } of initialState().chats) {
    const open = toggleDetails(initialState(), id);
    assert.equal(open.expanded, id);
    assert.equal(advance(open, 300_000).expanded, id);
    assert.equal(toggleDetails(open, id).expanded, null);
  }
});

test("the task window opens brief from the button and detailed from a chat", () => {
  const brief = openWork(initialState());
  assert.equal(brief.work.detail, false);
  assert.deepEqual(switchWork(brief, true).work.open, { pricing: true, report: true, budget: true });
  assert.equal(switchWork(brief, true, "meeting").work.open.meeting, true);
  const detailed = openWork(initialState(), "report");
  assert.deepEqual(detailed.work.open, { report: true });
  const both = toggleTask(detailed, "pricing");
  assert.deepEqual(both.work.open, { report: true, pricing: true });
  assert.deepEqual(advance(both, 300_000).work.open, both.work.open);
  assert.equal(toggleTask(both, "report").work.open.report, false);
  assert.equal(closeWork(both).work, null);
  assert.ok(!workChats(detailed).some(chat => chat.id === "event"));
});

test("the check starts only after the summary is written", () => {
  const people = state => peopleOf(state.chats.find(chat => chat.id === "report")).others;
  assert.deepEqual(people(initialState()).map(person => person.status), ["running", "done"]);
  assert.deepEqual(people(advance(initialState(), stepTime)).map(person => person.status), ["running", "done", "done"]);
});

for (const app of apps) {
  test("choosing " + app + " adds no chat until Send", () => {
    const before = { ...initialState(), menu: true };
    const chosen = chooseApp(before, app, 100);
    assert.equal(chosen.composer, app);
    assert.equal(chosen.menu, false);
    assert.strictEqual(chosen.chats, before.chats);
    assert.equal(chosen.tried.chat, false);
    assert.strictEqual(sendMessage(chosen, " \n "), chosen);
    const sent = sendMessage(chosen, "  Draft an\nupdate ");
    assert.equal(sent.chats.length, before.chats.length + 1);
    assert.deepEqual(sent.chats[0], {
      id: "new-1", app, status: "running", title: "Draft an update", titleKey: null, begun: 0
    });
    assert.equal(sent.composer, null);
    assert.equal(sent.tried.chat, true);
    assert.strictEqual(sendMessage(sent, "Again"), sent);
  });
}

test("refresh updates usage, rereads the same records within 30 seconds, then updates again", () => {
  const initial = initialState();
  const waiting = refreshUsage(initial, 100);
  assert.equal(waiting.notice, null);
  assert.strictEqual(waiting.quotas, initial.quotas);
  assert.strictEqual(refreshUsage(waiting, 200), waiting);

  const updated = advance(waiting, 100 + refreshTime);
  assert.equal(updated.notice.key, "quota.updated");
  assert.notDeepEqual(updated.quotas, initial.quotas);
  assert.equal(advance(updated, 100 + refreshTime + noticeTime - 1).notice.key, "quota.updated");
  assert.equal(advance(updated, 100 + refreshTime + noticeTime).notice, null);

  const recent = refreshUsage(updated, 100 + refreshLimit - 1);
  assert.equal(recent.notice.key, "quota.justUpdated");
  assert.strictEqual(recent.quotas, updated.quotas);
  assert.equal(recent.lastRefresh, 100);

  const second = refreshUsage(recent, 100 + refreshLimit + 1);
  assert.deepEqual(second.notice, recent.notice);
  const updatedAgain = advance(second, 100 + refreshLimit + 1 + refreshTime);
  assert.equal(updatedAgain.notice.key, "quota.updated");
  assert.notDeepEqual(updatedAgain.quotas, updated.quotas);
});

test("minimizing and restoring keeps the state", () => {
  const opened = toggleDetails(refreshUsage(initialState(), 300), "report");
  const state = { ...opened, menu: true };
  const minimized = toggleMinimized(state);
  assert.deepEqual(minimized, { ...state, minimized: true });
  assert.deepEqual(toggleMinimized(minimized), state);
});

test("collapsing the chat list and minimizing are independent", () => {
  const opened = toggleDetails(initialState(), "report");
  const collapsed = toggleCollapsed(opened);
  assert.equal(collapsed.expanded, null);
  assert.equal(collapsed.collapsed, true);
  assert.equal(collapsed.minimized, false);
  const minimized = toggleMinimized(collapsed);
  assert.equal(minimized.minimized, true);
  assert.equal(minimized.collapsed, true);
  assert.equal(toggleMinimized(minimized).collapsed, true);
  assert.equal(toggleCollapsed(minimized).minimized, true);
});

test("start over keeps Chinese selected and resets the simulated session and clock", () => {
  const opened = openApprovalChat({ ...initialState(), language: "zh" });
  let state = answerApproval(toggleDetails(opened, "pricing"), "approveAlways", 400);
  state = sendMessage(chooseApp(state, "Claude", 500), "Sample");
  state = advance(refreshUsage(state, 1_000), 50_000);
  state = toggleMinimized(toggleCollapsed(state));
  const reset = resetDemo(state, 50_000);
  assert.notDeepEqual(state, reset);
  assert.deepEqual(reset, { ...initialState(50_000), language: "zh" });
  assert.strictEqual(advance(reset, 50_000 + stepTime - 1), reset);
  assert.equal(refreshUsage(reset, 50_000).refreshAt, 50_000 + refreshTime);
});

test("both languages have the same keys and the same substitution fields", () => {
  const keys = Object.keys(strings.en).sort();
  assert.deepEqual(Object.keys(strings.zh).sort(), keys);
  for (const key of keys) {
    assert.ok(strings.en[key] && strings.zh[key], key);
    const fields = value => (value.match(/\{\d+\}/g) ?? []).sort();
    assert.deepEqual(fields(strings.en[key]), fields(strings.zh[key]), key);
  }
});

test("panel wording matches the native app strings", async () => {
  for (const language of ["en", "zh"]) {
    const source = JSON.parse(await readFile(new URL(
      "../../src/AiKeypad/strings-" + language + ".json", import.meta.url
    ), "utf8"));
    for (const [key, text] of Object.entries(strings[language])) {
      if (!/^(page|chat|step|task)\./.test(key)) assert.equal(text, source[key], key);
    }
  }
});

test("the page uses relative assets, one inline favicon, and the two GitHub links", async () => {
  const base = new URL("../", import.meta.url);
  const html = await readFile(new URL("index.html", base), "utf8");
  const css = await readFile(new URL("style.css", base), "utf8");
  const links = [
    "https://github.com/rxxldq/ai-keypad/releases/latest",
    "https://github.com/rxxldq/ai-keypad"
  ];
  const external = [];
  const icons = [];
  const references = [...html.matchAll(
    /<(\w+)\b[^>]*?\b(?:src|href|poster|srcset|action)\s*=\s*["']([^"']+)["'][^>]*>/gi
  )].map(([markup, tag, url]) => [tag, url, markup]);
  references.push(...[...css.matchAll(/url\(\s*["']?([^\s"')]+)/gi)].map(([, url]) => ["css", url]));
  for (const [tag, url, markup] of references) {
    if (tag === "link" && /\brel="icon"/i.test(markup) && url.startsWith("data:image/svg+xml,")) {
      icons.push(decodeURIComponent(url.slice("data:image/svg+xml,".length)));
      continue;
    }
    if (/^(?:[a-z][a-z\d+.-]*:|[\/\\])/i.test(url)) {
      assert.equal(tag, "a");
      external.push(url);
    } else {
      assert.match(url, /^\.\/(?!\.\.)/);
      await access(new URL(url, base));
    }
  }
  for (const language of ["en", "zh"]) await access(new URL("images/work-" + language + ".png", base));
  assert.deepEqual(external, links);
  assert.equal(icons.length, 1);
  assert.match(icons[0], /^<svg\b/);
  assert.ok(references.some(([tag, url]) => tag === "script" && url === "./app.js"));
  assert.ok(references.some(([tag, url]) => tag === "link" && url === "./style.css"));
});
