import { strings, translate } from "./strings.js";

export const apps = ["Claude", "Codex", "Nimbalyst"];
export const approvalChoices = ["approve", "approveSession", "approveAlways", "reject"];
export const chatSteps = {
  pricing: ["step.prices", "step.page", "step.preview"],
  meeting: ["step.notes", "step.points", "step.todos"],
  report: ["step.figures", "step.summary", "step.check", "step.review"]
};
export const stepTime = 14_000;
export const refreshTime = 650;
export const refreshLimit = 30_000;
export const noticeTime = 4_000;

// Minutes count from the start of the demo; anything before it is negative.
export function initialState(now = 0) {
  return {
    language: "en",
    startedAt: now,
    minute: 0,
    chats: [
      { id: "pricing", app: "Codex", status: "waiting", done: 1, begun: -9, stopped: 0 },
      { id: "meeting", app: "Codex", status: "done", done: 3, begun: -17, stopped: -5 },
      { id: "report", app: "Claude", status: "running", done: 1, stepAt: now, begun: -18, marks: {} },
      { id: "event", app: "Nimbalyst", status: "idle", begun: -150, stopped: -120 },
      { id: "budget", app: "Claude", status: "running", begun: -3 }
    ],
    quotas: [[62, 38], [86, 54]],
    lastRefresh: null,
    refreshAt: null,
    notice: null,
    expanded: null,
    collapsed: false,
    minimized: false,
    menu: false,
    composer: null,
    approvalChatOpen: false,
    work: null,
    nextChat: 1,
    tried: { approval: false, plan: false, work: false, chat: false }
  };
}

function withNotice(state, now, key, ...args) {
  return { ...state, notice: { key, args, until: now + noticeTime } };
}

function advanceSteps(chat, now, minute) {
  const total = chatSteps[chat.id]?.length ?? 0;
  if (chat.status !== "running" || chat.done >= total) return chat;
  const passed = Math.floor((now - chat.stepAt) / stepTime);
  if (passed < 1 || !total) return chat;
  const done = Math.min(total, chat.done + passed);
  const marks = { ...chat.marks };
  for (let step = chat.done + 1; step <= done; step++) marks[step] = minute;
  const next = { ...chat, done, marks, stepAt: chat.stepAt + passed * stepTime };
  return done === total ? { ...next, status: "done", stopped: minute } : next;
}

export function advance(state, now) {
  let next = state;
  const minute = Math.floor((now - state.startedAt) / 60_000);
  if (minute > state.minute) next = { ...next, minute };
  const chats = next.chats.map(chat => advanceSteps(chat, now, minute));
  if (chats.some((chat, index) => chat !== next.chats[index])) next = { ...next, chats };
  if (next.notice?.until <= now) next = { ...next, notice: null };
  if (next.refreshAt !== null && now >= next.refreshAt) {
    const quotas = next.quotas.map(([fiveHour, week], index) => [
      Math.max(25, fiveHour - index - 1), Math.max(22, week - 1)
    ]);
    next = withNotice({ ...next, quotas, refreshAt: null }, next.refreshAt, "quota.updated");
    if (next.notice.until <= now) next.notice = null;
  }
  return next;
}

export function refreshUsage(state, now) {
  state = advance(state, now);
  if (state.refreshAt !== null) return state;
  if (state.lastRefresh !== null && now - state.lastRefresh < refreshLimit) {
    return withNotice(state, now, "quota.justUpdated");
  }
  return { ...state, lastRefresh: now, refreshAt: now + refreshTime };
}

export function openApprovalChat(state) {
  if (!state.chats.some(chat => chat.id === "pricing" && chat.status === "waiting")) return state;
  return { ...state, approvalChatOpen: true, composer: null, menu: false };
}

export function closeApprovalChat(state) {
  return state.approvalChatOpen ? { ...state, approvalChatOpen: false } : state;
}

export function answerApproval(state, choice, now) {
  if (!state.approvalChatOpen || state.expanded !== "pricing" || !approvalChoices.includes(choice) ||
      !state.chats.some(chat => chat.id === "pricing" && chat.status === "waiting")) {
    return state;
  }
  const chats = state.chats.map(chat => chat.id !== "pricing" ? chat : choice === "reject"
    ? { ...chat, status: "idle", response: choice, stopped: state.minute }
    : { ...chat, status: "running", response: choice, stepAt: now });
  // Once answered, the same chat stays open and goes on with its steps.
  return withNotice({
    ...state, chats, expanded: state.collapsed ? null : "pricing", approvalChatOpen: false,
    tried: { ...state.tried, approval: true }
  }, now, "result.clicked", "action." + choice);
}

export function chooseApp(state, app, now) {
  if (!apps.includes(app)) return state;
  const next = { ...state, composer: app, approvalChatOpen: false, menu: false };
  return app === "Nimbalyst"
    ? withNotice(next, now, "result.clicked", "action.newsession")
    : withNotice(next, now, "open.newOpened");
}

export function draftForApp(message, language) {
  const trimmed = message.trim();
  const isExample = Object.values(strings).some(locale => locale["page.example"] === trimmed);
  return !trimmed || isExample ? strings[language]["page.example"] : message;
}

export function sendMessage(state, message, titleKey = null) {
  const title = message.trim().replace(/\s+/g, " ");
  if (!state.composer || !title) return state;
  const chat = {
    id: "new-" + state.nextChat, app: state.composer, status: "running", title, titleKey, begun: state.minute
  };
  return {
    ...state, chats: [chat, ...state.chats], nextChat: state.nextChat + 1, composer: null,
    tried: { ...state.tried, chat: true }
  };
}

export function toggleMinimized(state) {
  return { ...state, minimized: !state.minimized };
}

export function toggleCollapsed(state) {
  return { ...state, collapsed: !state.collapsed, expanded: null, menu: false };
}

export function toggleDetails(state, id) {
  if (state.expanded === id) return { ...state, expanded: null };
  return {
    ...state, expanded: id,
    tried: id === "report" ? { ...state.tried, plan: true } : state.tried
  };
}

// The task window. Only chats with work to show are listed there.
export function workChats(state) {
  const rank = { waiting: 0, running: 0, done: 1, idle: 1 };
  return state.chats.filter(chat => chat.status !== "idle" || chat.response)
    .sort((a, b) => rank[a.status] - rank[b.status]);
}

const isLive = chat => chat.status === "waiting" || chat.status === "running";

// Decides once per opening which tasks start open; after that only the user changes it.
function settle(state, work) {
  if (!work.detail || work.settled) return work;
  const open = { ...work.open };
  const chats = workChats(state);
  for (const chat of chats) {
    if (!(chat.id in open) && (work.selected === null ? isLive(chat) : chat.id === work.selected)) open[chat.id] = true;
  }
  if (!Object.keys(open).length && chats.length) open[chats[0].id] = true;
  return { ...work, open, settled: true };
}

export function openWork(state, selected = null) {
  const work = settle(state, { detail: selected !== null, selected, open: {}, settled: false });
  return { ...state, work, menu: false, tried: { ...state.tried, work: true } };
}

export function switchWork(state, detail, selected = null) {
  const work = { ...state.work, detail };
  if (selected) Object.assign(work, { selected, open: { ...work.open, [selected]: true } });
  return { ...state, work: settle(state, work) };
}

export function toggleTask(state, id) {
  const { work } = state;
  return { ...state, work: { ...work, open: { ...work.open, [id]: !work.open[id] } } };
}

export function closeWork(state) {
  return { ...state, work: null };
}

// Who is doing what. Newest first, as in the app.
export function peopleOf(chat) {
  const managers = { Claude: ["Opus 5.5", "high"], Codex: ["GPT-6.1 Sol", "medium"], Nimbalyst: ["Opus 5.5", "high"] };
  const [who, effort] = managers[chat.app];
  const manager = { who, effort, role: "manager", status: chat.status, from: chat.begun, to: chat.stopped };
  if (chat.id !== "report") return { manager, others: [] };
  const others = [
    { who: "Sonnet 5.5", effort: "medium", what: "step.summary", role: "implementation",
      status: chat.done > 1 ? "done" : "running", from: -12, to: chat.marks[2] },
    { who: "GPT-6.1 Sol", effort: "medium", what: "task.collect", role: "implementation",
      status: "done", from: -18, to: -12 }
  ];
  if (chat.done > 1) others.unshift({ who: "GPT-6.1 Sol", effort: "high", what: "task.checkDraft", role: "review",
    status: chat.done > 2 ? "done" : "running", from: chat.marks[2], to: chat.marks[3] });
  return { manager: { ...manager, what: "task.plan" }, others };
}

export function resetDemo(state, now) {
  return { ...initialState(now), language: state.language };
}

export function visibleChats(state) {
  const rank = { waiting: 0, done: 1, running: 2, idle: 3 };
  return [...state.chats].sort((a, b) => rank[a.status] - rank[b.status]).slice(0, 5);
}

export function suggestionTarget(state, kind) {
  if (state.minimized) return { reason: "page.hintMinimized" };
  if (kind === "chat") return { id: "new-chat" };
  if (kind === "work") return { id: "roles" };
  const isApproval = kind === "approval";
  const chatId = isApproval ? "pricing" : "report";
  if (state.expanded === chatId) {
    if (!isApproval || state.tried.approval) return { id: "chat-" + chatId };
    return { id: state.approvalChatOpen ? "choice-approve" : "open-pricing" };
  }
  if (state.expanded) return { reason: "page.hintExpanded" };
  if (state.collapsed && (!isApproval || state.tried.approval)) return { reason: "page.hintCollapsed" };
  if (!visibleChats(state).some(chat => chat.id === chatId)) return { reason: "page.hintRecent" };
  return { id: "chat-" + chatId };
}

export function explanationAfterViewChange(previous, next, explanation) {
  if (explanation?.key.startsWith("page.approval") && !next.approvalChatOpen) return null;
  const viewChanged = previous.minimized !== next.minimized || previous.collapsed !== next.collapsed ||
    previous.expanded !== next.expanded;
  return viewChanged && explanation?.key.startsWith("page.hint") ? null : explanation;
}

// Outline geometry from SoftUi.cs and KeycapIcon.cs, on the original 24-unit canvas.
const paths = {
  ok: "M4.5,12.8 L9.5,17.8 L19.5,7",
  plus: "M12,5 L12,19 M5,12 L19,12",
  find: "M16.5,10.5 A6,6 0 1 1 4.5,10.5 A6,6 0 1 1 16.5,10.5 M15,15 L20,20",
  tree: "M8.5,6 A2.5,2.5 0 1 1 3.5,6 A2.5,2.5 0 1 1 8.5,6 M20.5,12 A2.5,2.5 0 1 1 15.5,12 A2.5,2.5 0 1 1 20.5,12 M20.5,19 A2.5,2.5 0 1 1 15.5,19 A2.5,2.5 0 1 1 20.5,19 M6,8.5 L6,16 Q6,19 9,19 L15.5,19 M6,12 L15.5,12",
  fold: "M6,15 L12,9 L18,15",
  open: "M6,9 L12,15 L18,9",
  hand: "M12,4 L12,13 M12,18.5 L12,19",
  err: "M12,4 L2.8,20 L21.2,20 Z M12,10.5 L12,14.5 M12,17.2 L12,17.3",
  run: "M12,3.5 A8.5,8.5 0 1 0 20.5,12",
  idle: "M7,12 L17,12",
  more: "M9,6 L15,12 L9,18",
  wait: "M19.5,12 A7.5,7.5 0 1 1 4.5,12 A7.5,7.5 0 1 1 19.5,12",
  dir: "M5.5,5 L9.5,5 L11.5,7.5 L18.5,7.5 Q20.5,7.5 20.5,9.5 L20.5,17 Q20.5,19 18.5,19 L5.5,19 Q3.5,19 3.5,17 L3.5,7 Q3.5,5 5.5,5 Z",
  gear: "M15.2,12 A3.2,3.2 0 1 1 8.8,12 A3.2,3.2 0 1 1 15.2,12 M18.4,12 A6.4,6.4 0 1 1 5.6,12 A6.4,6.4 0 1 1 18.4,12 M12,3 L12,5.6 M18.4,5.6 L16.5,7.5 M21,12 L18.4,12 M18.4,18.4 L16.5,16.5 M12,21 L12,18.4 M5.6,18.4 L7.5,16.5 M3,12 L5.6,12 M5.6,5.6 L7.5,7.5",
  refresh: "M19,10 A7.2,7.2 0 1 0 19,15 M19.5,5.5 L19.5,10.5 L14.5,10.5",
  minimize: "M3,12 L21,12",
  close: "M3,3 L21,21 M21,3 L3,21"
};

function icon(kind) {
  const namespace = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(namespace, "svg");
  svg.setAttribute("class", "icon");
  svg.setAttribute("viewBox", "0 0 24 24");
  svg.setAttribute("aria-hidden", "true");
  svg.setAttribute("focusable", "false");
  const path = document.createElementNS(namespace, "path");
  path.setAttribute("d", paths[kind]);
  path.setAttribute("fill", "none");
  path.setAttribute("stroke", "currentColor");
  path.setAttribute("stroke-width", kind === "hand" ? "3" : "1.8");
  path.setAttribute("stroke-linecap", "round");
  path.setAttribute("stroke-linejoin", "round");
  svg.append(path);
  return svg;
}

function element(tag, className = "", text = "") {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text) node.textContent = text;
  return node;
}

function button(id, label, className, onClick, glyph, visibleLabel = !glyph) {
  const control = element("button", className);
  control.type = "button";
  control.id = id;
  control.setAttribute("aria-label", label);
  control.title = label;
  if (glyph) control.append(icon(glyph));
  if (visibleLabel) control.append(element("span", "", label));
  control.addEventListener("click", onClick);
  return control;
}

function mount() {
  const byId = id => document.getElementById(id);
  const now = () => performance.now();
  let state = initialState(now());
  let hint = null;
  let explanation = null;
  let announcementTimer;
  let workOpener = "roles";
  let drawnChat = null;
  const panel = byId("panel");
  const stage = panel.parentElement;
  const composer = byId("composer");
  const workWindow = byId("work");
  const approvalChat = byId("approval-chat");
  const draft = byId("message");
  const taskbar = byId("taskbar");
  const t = (key, ...args) => translate(state.language, key, ...args);
  const titleOf = chat => chat.titleKey ? t(chat.titleKey) : chat.title ?? t("chat." + chat.id);
  const plural = (key, count, ...rest) => t(key + (count === 1 ? ".one" : ".other"), count, ...rest);
  const duration = minutes => minutes < 60 ? plural("time.minutes", minutes)
    : t("time.hoursMinutes.other", Math.floor(minutes / 60), minutes % 60);
  const stepsOf = chat => chatSteps[chat.id] ?? [];
  const currentStep = chat => chat.done < stepsOf(chat).length ? t(stepsOf(chat)[chat.done]) : "";
  const noticeText = notice => t(notice.key, ...notice.args.map(key => t(key)));

  function ago(minute) {
    const minutes = state.minute - minute;
    if (minutes < 1) return t("time.justNow");
    return minutes < 60 ? plural("time.minutesAgo", minutes) : plural("time.hoursAgo", Math.floor(minutes / 60));
  }

  function clock(minute) {
    const date = new Date(Date.now() - (state.minute - minute) * 60_000);
    return [date.getHours(), date.getMinutes()].map(part => String(part).padStart(2, "0")).join(":");
  }

  function announce(message) {
    const node = byId("announcer");
    clearTimeout(announcementTimer);
    node.textContent = "";
    announcementTimer = setTimeout(() => { node.textContent = message; }, 25);
  }

  function focus(id, bringIntoView = false) {
    const target = byId(id);
    target?.focus({ preventScroll: true });
    if (bringIntoView) target?.scrollIntoView({ block: "nearest", inline: "nearest" });
  }

  function update(next, { focusId, reveal = false, message } = {}) {
    const previous = state;
    state = next;
    explanation = explanationAfterViewChange(previous, next, explanation);
    render(focusId, reveal);
    const notices = [];
    if (state.refreshAt !== null && previous.lastRefresh !== state.lastRefresh) notices.push(t("quota.refreshing"));
    if (state.notice && state.notice !== previous.notice) notices.push(noticeText(state.notice));
    for (const chat of state.chats) {
      const before = previous.chats.find(old => old.id === chat.id);
      if (!before || !(chat.done > before.done)) continue;
      notices.push(chat.status === "done" ? t("page.stepsDone", titleOf(chat))
        : t("page.planStep", titleOf(chat), chat.done, stepsOf(chat).length));
    }
    if (message) notices.push(message);
    if (notices.length) announce(notices.join(" "));
  }

  // The note appears next to the window that was clicked.
  function explain(key, args = [], place = "explanation") {
    explanation = { key, args, place };
    drawExplanation();
    announce(t(key, ...args));
  }

  function drawExplanation() {
    for (const id of ["explanation", "work-explanation"]) {
      const shown = explanation && (explanation.place ?? "explanation") === id;
      byId(id).hidden = !shown;
      byId(id).textContent = shown ? t(explanation.key, ...explanation.args) : "";
    }
  }

  function showHint(kind) {
    hint = kind;
    const target = suggestionTarget(state, kind);
    if (target.reason) {
      update({ ...state, menu: false }, { focusId: "try-" + kind });
      explain(target.reason);
      return;
    }
    if (explanation?.key.startsWith("page.hint")) explanation = null;
    update({ ...state, menu: false }, { focusId: target.id, reveal: true });
  }

  function showApprovalChat() {
    const next = openApprovalChat(state);
    if (next === state) return;
    if (!state.tried.approval) hint = "approval";
    const ready = state.expanded === "pricing" ? "page.approvalReady" : "page.approvalChatReady";
    explanation = { key: ready, args: [] };
    update(next, { focusId: state.expanded === "pricing" ? "open-pricing" : "chat-pricing", reveal: true,
      message: t(ready) + " " + t("page.approvalRequest") });
  }

  // Leaving for the AI app is the Open button's job; the row itself only opens and closes.
  function openChat(chat, place) {
    if (chat.id === "pricing" && chat.status === "waiting") return showApprovalChat();
    const next = closeApprovalChat(state);
    if (next !== state) update(next);
    explain(chat.app === "Nimbalyst" ? "page.openNim" : "page.openChat", [chat.app], place);
  }

  function openButton(id, chat, place) {
    const control = button(id, t("conv.open"), "open-chat keycap", () => openChat(chat, place));
    const name = t("conv.openNamed", chat.app, titleOf(chat));
    control.setAttribute("aria-label", name);
    control.title = name;
    return control;
  }

  function showWork(id = null) {
    if (hint === "work") hint = null;
    if (explanation?.place === "work-explanation") explanation = null;
    workOpener = id ? "see-all" : "roles";
    update(openWork(state, id));
    byId("work-title").focus({ preventScroll: true });
    workWindow.scrollIntoView({ block: "nearest" });
  }

  function hideWork() {
    if (explanation?.place === "work-explanation") explanation = null;
    const opener = state.minimized ? "taskbar" : byId(workOpener) ? workOpener : "roles";
    update(closeWork(state), { focusId: opener, reveal: true });
  }

  function drawSuggestions() {
    const suggestions = [
      ["approval", "page.tryApproval"],
      ["plan", "page.tryPlan"],
      ["work", "page.tryWork"],
      ["chat", "page.tryChat"]
    ];
    byId("suggestions").replaceChildren(...suggestions.map(([kind, label]) => {
      const item = element("li");
      const control = button("try-" + kind, t(label), "suggestion", () => showHint(kind),
        state.tried[kind] ? "ok" : "wait", true);
      control.setAttribute("aria-pressed", String(hint === kind));
      if (state.tried[kind]) {
        control.removeAttribute("aria-label");
        control.append(element("small", "", t("conv.completed")));
      }
      item.append(control);
      return item;
    }));
  }

  function requestRefresh() {
    const next = refreshUsage(state, now());
    if (next !== state) update(next);
  }

  function drawTitle() {
    const bar = element("div", "titlebar");
    const caption = element("span", "caption", state.notice ? noticeText(state.notice) : t("app.name"));
    caption.title = caption.textContent;
    const refresh = button("refresh", t("quota.refresh"), "title-button", requestRefresh, "refresh");
    refresh.setAttribute("aria-disabled", String(state.refreshAt !== null));
    if (state.refreshAt !== null) refresh.dataset.busy = "";
    bar.append(caption, refresh,
      button("settings", t("settings.title"), "title-button", () => explain("page.settingsHelp"), "gear"),
      button("minimize", t("titlebar.minimize"), "title-button",
        () => {
          stage.style.setProperty("--stage-height", panel.offsetHeight + "px");
          update(toggleMinimized(state), { focusId: "taskbar", message: t("page.minimized") });
        }, "minimize"),
      button("close-panel", t("titlebar.close"), "title-button", () => explain("page.closeHelp"), "close"));
    return bar;
  }

  function drawQuota() {
    const quota = element("div", "quota");
    const resets = [["5/12 15:30", "5/17 09:00"], ["5/12 16:20", "5/18 12:00"]];
    state.quotas.forEach(([fiveHour, week], index) => {
      const app = apps[index];
      const readings = t("quota.details", fiveHour, week, ...resets[index]);
      const card = button("quota-" + app, app + " · " + t("quota.refresh") + " · " + readings.replace("\n", " · "),
        "quota-card", requestRefresh, null, false);
      card.title = readings;
      card.setAttribute("aria-disabled", String(state.refreshAt !== null));
      const header = element("span", "quota-head");
      const value = element("span", "quota-value", String(fiveHour));
      value.append(element("small", "", "%"));
      header.append(element("span", "quota-app", app), value);
      const gauge = element("progress", "quota-bar");
      gauge.max = 100;
      gauge.value = fiveHour;
      gauge.setAttribute("aria-hidden", "true");
      card.append(header, gauge, element("span", "week", t("quota.week", week)));
      quota.append(card);
    });
    return quota;
  }

  function drawFacts(...facts) {
    const line = element("span", "facts");
    line.append(...facts.filter(([, text]) => text).map(([className, text]) => element("span", className, text)));
    return line;
  }

  function drawRow(chat, focused = false) {
    const glyphs = { idle: "idle", running: "run", done: "ok" };
    const labels = { waiting: "answer.needsApproval", running: "conv.running", done: "conv.completed" };
    const title = titleOf(chat);
    const running = chat.status === "running";
    const steps = stepsOf(chat).length;
    const status = (labels[chat.status] ? t(labels[chat.status]) : "") + (running && steps ? ` ${chat.done}/${steps}` : "");
    // What it is doing now, or how long ago it stopped.
    const detail = running ? focused ? "" : currentStep(chat) : ago(chat.stopped);
    const row = element("li", "row " + chat.status + (chat.status === "waiting" ? "" : " ordinary") + (focused ? " focused" : ""));
    const main = button("chat-" + chat.id, [title, chat.app, status, detail].filter(Boolean).join(", "), "chat",
      () => update(toggleDetails(state, chat.id)), null, false);
    main.setAttribute("aria-expanded", String(focused));
    if (focused) main.setAttribute("aria-controls", "chat-details");
    const texts = element("span", "chat-text");
    texts.append(element("span", "chat-title", title), drawFacts(["app", chat.app], ["state", status], ["detail", detail]));
    main.append(chat.status === "waiting" ? element("span", "badge", "!") : icon(glyphs[chat.status]), texts,
      icon(focused ? "fold" : "open"));
    const open = openButton("open-" + chat.id, chat, "explanation");
    if (hint === "approval" && chat.id === "pricing") {
      if (!focused) main.dataset.highlight = "";
      else if (chat.status === "waiting" && !state.approvalChatOpen) open.dataset.highlight = "";
    }
    if (hint === "plan" && chat.id === "report" && !focused) main.dataset.highlight = "";
    row.append(main, open);
    return row;
  }

  function drawApproval() {
    const body = element("div", "approval");
    body.id = "chat-details";
    body.append(element("h3", "", t("approval.allow")));
    approvalChoices.forEach((choice, index) => {
      const label = t("action." + choice);
      const control = button("choice-" + choice, label, "keycap", () => {
        hint = null;
        const next = answerApproval(state, choice, now());
        if (next === state) return;
        const chat = next.chats.find(chat => chat.id === "pricing");
        const status = t(chat.status === "running" ? "conv.running" : "page.idle");
        const focusId = next.collapsed ? "collapse" : "chat-pricing";
        update(next, { focusId, message: t("page.approvalChanged", titleOf(chat), status) });
      }, null, false);
      const number = element("span", "option-number", String(index + 1));
      number.setAttribute("aria-hidden", "true");
      control.disabled = !state.approvalChatOpen;
      if (hint === "approval" && state.approvalChatOpen && index === 0) control.dataset.highlight = "";
      control.append(number, element("span", "", label));
      body.append(control);
    });
    if (!state.approvalChatOpen) {
      const help = element("div", "approval-help");
      help.append(element("span", "", t("approval.openFirst")),
        button("open-approval-chat", t("approval.openChat"), "approval-open", showApprovalChat));
      body.append(help);
    }
    return body;
  }

  function drawSteps(chat) {
    const list = element("ol", "plan-steps");
    stepsOf(chat).forEach((key, index) => {
      const done = index < chat.done;
      const doing = index === chat.done && isLive(chat);
      const step = element("li", doing ? "doing" : "");
      const status = t(done ? "conv.completed" : doing ? "conv.running" : "page.stepPending");
      step.append(icon(done ? "ok" : doing ? "run" : "wait"), element("span", "", t(key)),
        element("span", "visually-hidden", status));
      list.append(step);
    });
    return list;
  }

  function drawDetails(chat) {
    const body = element("div", "chat-details");
    body.id = "chat-details";
    const { manager, others } = peopleOf(chat);
    const steps = stepsOf(chat).length;
    if (steps) body.append(drawSteps(chat));
    else body.append(element("p", "no-steps", t("conv.noSteps")));
    if (others.length) {
      const people = element("ul", "people");
      for (const person of [manager, ...others]) {
        const row = element("li", person.role === "manager" ? "manager" : "");
        const texts = element("span", "person-text");
        texts.append(element("strong", "", person.who), element("span", "", t(person.what)));
        row.append(element("span", "dot"), texts, icon(person.status === "done" ? "ok" : "run"),
          element("span", "visually-hidden", t(person.status === "done" ? "state.done" : "state.active")));
        people.append(row);
      }
      body.append(people);
    }
    if (steps) body.append(button("see-all", t("division.seeAll"), "see-all", () => showWork(chat.id), "more", true));
    return body;
  }

  const groupStatus = chat => ({ waiting: "waiting", running: "active", done: "done", idle: "aborted" })[chat.status];
  const groupGlyph = chat => ({ waiting: "hand", running: "run", done: "ok", idle: "err" })[chat.status];
  const groupTime = chat => chat.status === "running" ? duration(state.minute - chat.begun)
    : chat.status === "waiting" ? "" : t("time.took", duration(chat.stopped - chat.begun));

  function groupState(chat) {
    const step = currentStep(chat);
    if (chat.status === "waiting") return t("work.needsApprovalWith", step);
    if (chat.status !== "running") return t("state." + groupStatus(chat));
    const ongoing = peopleOf(chat).others.filter(person => person.status === "running").length;
    if (ongoing) return step ? t("work.ongoingNow", ongoing, step) : t("work.ongoing", ongoing);
    return step ? t("work.nowDoing", step) : t("state.active");
  }

  function drawBar(chat) {
    const bar = element("progress", "bar");
    bar.max = stepsOf(chat).length;
    bar.value = chat.done;
    bar.setAttribute("aria-hidden", "true");
    return bar;
  }

  function drawBrief(chat) {
    const item = element("li", "brief " + chat.status + (state.work.selected === chat.id ? " selected" : ""));
    const row = button("brief-" + chat.id, titleOf(chat), "", () => {
      update(switchWork(state, true, chat.id), { focusId: "task-" + chat.id, reveal: true });
    }, null, false);
    row.removeAttribute("aria-label");
    const head = element("span", "brief-head");
    head.append(element("strong", "", titleOf(chat)), element("span", "app", chat.app),
      chat.status === "waiting" ? element("span", "pill", t("state.waiting")) : element("span", "time", groupTime(chat)));
    const foot = element("span", "brief-foot");
    foot.append(element("span", "", groupState(chat)));
    const body = element("span", "brief-body");
    body.append(head, foot);
    if (stepsOf(chat).length) {
      foot.append(element("span", "", `${chat.done}/${stepsOf(chat).length}`));
      body.append(drawBar(chat));
    }
    row.append(icon(groupGlyph(chat)), body);
    item.append(row);
    return item;
  }

  function drawPerson(person) {
    const row = element("li", person.role === "manager" ? "manager" : "");
    const role = t("role." + person.role);
    const who = element("span", "who");
    who.append(element("strong", "", person.who), element("small", "", t("effort." + person.effort)));
    const what = element("span", "what");
    what.append(element("span", "", person.what ? t(person.what) : role));
    if (person.what) what.append(element("small", "", role));
    const when = element("span", "when");
    const status = { waiting: "waiting", running: "active", done: "done", idle: "aborted" }[person.status];
    const ended = person.status === "done" || person.status === "idle";
    when.append(element("small", status, t("state." + status)), element("small", "", ended
      ? t("time.took", duration(person.to - person.from))
      : t("time.startedDuration", clock(person.from), duration(state.minute - person.from))));
    row.append(element("span", "dot"), who, what, when);
    return row;
  }

  function drawTask(chat) {
    const opened = Boolean(state.work.open[chat.id]);
    const steps = stepsOf(chat).length;
    const item = element("li", "task " + chat.status);
    const status = opened ? t("state." + groupStatus(chat)) : groupState(chat);
    const head = element("div", "task-head");
    const row = button("task-" + chat.id, [titleOf(chat), chat.app, status].join(", "), "task-row",
      () => update(toggleTask(state, chat.id)), null, false);
    row.setAttribute("aria-expanded", String(opened));
    if (opened) row.setAttribute("aria-controls", "task-body-" + chat.id);
    const texts = element("span", "chat-text");
    texts.append(element("strong", "chat-title", titleOf(chat)), drawFacts(["app", chat.app], ["state", status]));
    const numbers = element("span", "numbers");
    if (steps && !opened) numbers.append(element("span", "", `${chat.done}/${steps}`)); // Open, the plan itself says it.
    if (groupTime(chat)) numbers.append(element("small", "", groupTime(chat)));
    row.append(icon(groupGlyph(chat)), texts, numbers, icon(opened ? "fold" : "open"));
    head.append(row, openButton("work-open-" + chat.id, chat, "work-explanation"));
    item.append(head);
    if (opened) {
      const body = element("div", steps ? "task-body has-plan" : "task-body");
      body.id = "task-body-" + chat.id;
      const { manager, others } = peopleOf(chat);
      const people = element("ul", "crew");
      people.append(...[manager, ...others].map(drawPerson));
      body.append(people);
      if (steps) {
        const plan = element("div", "task-plan");
        const title = element("div", "plan-head");
        title.append(element("strong", "", t("work.plan")), element("small", "", `${chat.done} / ${steps}`));
        plan.append(title, drawBar(chat), drawSteps(chat));
        body.append(plan);
      }
      item.append(body);
    }
    return item;
  }

  function drawWork() {
    const { work } = state;
    workWindow.hidden = !work;
    if (!work) return byId("work-window").replaceChildren();
    const chats = workChats(state);
    const frame = byId("work-window");
    frame.className = "panel work-window" + (work.detail ? " detailed" : "");
    const bar = element("div", "work-bar");
    const title = element("h2", "", t("work.title"));
    title.id = "work-title";
    title.tabIndex = -1;
    const modes = element("div", "modes");
    modes.setAttribute("role", "group");
    modes.setAttribute("aria-label", t("work.title"));
    for (const [id, key, detail] of [["work-brief", "work.brief", false], ["work-detailed", "work.detailed", true]]) {
      const mode = button(id, t(key), "", () => update(switchWork(state, detail)));
      mode.setAttribute("aria-pressed", String(work.detail === detail));
      modes.append(mode);
    }
    bar.append(title, element("span", "work-count", t("work.count", chats.filter(isLive).length)), modes,
      button("work-close", t("round.close"), "round keycap", hideWork, "close"));
    const order = work.detail ? chat => chat.id === work.selected ? 0 : 1 : chat => chat.status === "waiting" ? 0 : 1;
    const list = element("ul", "work-list");
    list.append(...[...chats].sort((a, b) => order(a) - order(b)).map(work.detail ? drawTask : drawBrief));
    frame.replaceChildren(bar, list);
  }

  function drawScreen() {
    const screen = element("div", state.collapsed ? "screen collapsed" : "screen");
    if (!state.collapsed) screen.append(drawQuota());
    const expanded = state.chats.find(chat => chat.id === state.expanded);
    const waiting = state.chats.find(chat => chat.status === "waiting");
    const body = element("div", expanded ? "focus" + (expanded.status === "waiting" ? "" : " selected") : "");
    const rows = element("ul", "chat-list");
    if (state.collapsed && !waiting) {
      const count = state.chats.filter(chat => chat.status === "running").length;
      const summary = element("p", "running-count");
      const key = count === 0 ? "panel.noneRunning" : count === 1 ? "panel.runningCount.one" : "panel.runningCount.other";
      summary.append(icon(count ? "run" : "idle"), element("span", "", t(key, count)));
      body.append(summary);
    } else {
      const chats = expanded ? [expanded] : state.collapsed ? [waiting] : visibleChats(state);
      rows.append(...chats.map(chat => drawRow(chat, Boolean(expanded))));
      body.append(rows);
    }
    if (expanded?.status === "waiting") body.append(drawApproval());
    else if (expanded) body.append(drawDetails(expanded));
    screen.append(body);
    return screen;
  }

  function isMenuControl(element) {
    return Boolean(element?.closest?.("#new-chat, #new-chat-apps"));
  }

  function closeMenu(restoreFocus = false) {
    state = { ...state, menu: false };
    byId("new-chat-apps")?.remove();
    const trigger = byId("new-chat");
    trigger.setAttribute("aria-expanded", "false");
    trigger.removeAttribute("aria-controls");
    if (restoreFocus) focus("new-chat");
  }

  function drawControls() {
    const controls = element("div", "controls");
    for (const [id, label, glyph, help] of [
      ["launcher", "round.launcher", "find", "page.searchHelp"],
      ["projects", "round.projects", "dir", "page.projectsHelp"],
      ["roles", "round.work", "tree"]
    ]) {
      const control = button(id, t(label), "round keycap", () => help ? explain(help) : showWork(), glyph);
      if (hint === "work" && id === "roles") control.dataset.highlight = "";
      controls.append(control);
    }
    const collapse = button("collapse", t(state.collapsed ? "round.expand" : "round.collapse"), "round keycap",
      () => update(toggleCollapsed(state), { message: t(state.collapsed ? "page.expanded" : "page.collapsed") }),
      state.collapsed ? "open" : "fold");
    collapse.setAttribute("aria-expanded", String(!state.collapsed));
    const newChat = button("new-chat", t("button.newChat"), "new-chat keycap",
      () => state.menu ? closeMenu(true) : update({ ...state, menu: true }, { focusId: "choose-Claude" }), "plus", true);
    newChat.setAttribute("aria-label", t("button.newChatChooseApp"));
    newChat.setAttribute("aria-expanded", String(state.menu));
    if (hint === "chat") newChat.dataset.highlight = "";
    controls.append(collapse, newChat);
    if (state.menu) {
      const menu = element("div", "new-menu");
      menu.id = "new-chat-apps";
      menu.setAttribute("role", "group");
      menu.setAttribute("aria-label", t("button.newChatChooseApp"));
      newChat.setAttribute("aria-controls", menu.id);
      for (const app of apps) {
        menu.append(button("choose-" + app, app, "keycap", () => {
          explanation = null;
          draft.value = draftForApp(draft.value, state.language);
          update(chooseApp(state, app, now()), { focusId: "message", reveal: true });
        }));
      }
      controls.append(menu);
    }
    return controls;
  }

  function render(focusId = document.activeElement?.id, reveal = false) {
    drawSuggestions();
    panel.hidden = state.minimized;
    taskbar.hidden = !state.minimized;
    composer.hidden = !state.composer;
    approvalChat.hidden = !state.approvalChatOpen;
    byId("approval-chat-title").textContent = "Codex · " + t("chat.pricing");
    // A redraw keeps the place the user has scrolled to in an open chat.
    const offset = drawnChat === state.expanded ? byId("chat-details")?.scrollTop ?? 0 : 0;
    drawnChat = state.expanded;
    panel.replaceChildren(drawTitle(), drawScreen(), drawControls());
    if (offset) byId("chat-details").scrollTop = offset;
    drawWork();
    drawExplanation();
    if (state.composer) {
      const heading = t(state.composer === "Nimbalyst" ? "action.newsession" : "button.newChat");
      byId("composer-title").textContent = state.composer + " · " + heading;
    }
    if (focusId) focus(focusId, reveal);
  }

  function setLanguage(next) {
    const example = draft.value === t("page.example");
    state = { ...state, language: next };
    document.documentElement.lang = next === "en" ? "en" : "zh-CN";
    document.title = t("page.title");
    document.querySelectorAll("[data-copy]").forEach(node => { node.textContent = t(node.dataset.copy); });
    document.querySelectorAll("[data-label]").forEach(node => { node.setAttribute("aria-label", t(node.dataset.label)); });
    const shot = "./images/work-" + next + ".png";
    byId("shot").src = shot;
    byId("shot").alt = t("page.shotAlt");
    byId("shot-link").href = shot;
    byId("lang-en").setAttribute("aria-pressed", String(next === "en"));
    byId("lang-zh").setAttribute("aria-pressed", String(next === "zh"));
    if (example) draft.value = t("page.example");
    render();
  }

  byId("lang-en").addEventListener("click", () => setLanguage("en"));
  byId("lang-zh").addEventListener("click", () => setLanguage("zh"));
  taskbar.addEventListener("click", () => update(toggleMinimized(state),
    { focusId: "minimize", message: t("page.restored") }));
  byId("reset").addEventListener("click", () => {
    hint = null;
    explanation = null;
    stage.style.removeProperty("--stage-height");
    draft.value = "";
    update(resetDemo(state, now()), { message: t("page.resetDone") });
  });
  byId("close-composer").addEventListener("click", () => update({ ...state, composer: null },
    { focusId: state.minimized ? "taskbar" : "new-chat" }));
  byId("close-approval-chat").addEventListener("click", () => {
    const row = "chat-" + (state.expanded ?? "pricing");
    update(closeApprovalChat(state), { focusId: state.minimized ? "taskbar" : row });
  });
  composer.noValidate = true;
  composer.addEventListener("submit", event => {
    event.preventDefault();
    const isExample = Object.values(strings).some(locale => locale["page.example"] === draft.value.trim());
    const next = sendMessage(state, draft.value, isExample ? "page.example" : null);
    if (next === state) {
      announce(t("page.emptyMessage"));
      focus("message");
      return;
    }
    const chat = next.chats[0];
    draft.value = "";
    hint = null;
    const rowVisible = !next.collapsed && !next.expanded && visibleChats(next).includes(chat);
    const focusId = next.minimized ? "taskbar" : rowVisible ? "chat-" + chat.id : "new-chat";
    update(next, { focusId,
      message: t("page.chatStarted", titleOf(chat), chat.app) });
  });

  document.addEventListener("click", event => {
    if (state.menu && !isMenuControl(event.target)) closeMenu();
  });
  document.addEventListener("focusout", event => {
    // Safari can blur the menu button on a mouse press without focusing the app button.
    if (!event.relatedTarget || !state.menu || !isMenuControl(event.target) ||
        isMenuControl(event.relatedTarget)) return;
    // Updates can replace the focused menu button and restore focus during the same render.
    queueMicrotask(() => {
      if (state.menu && !isMenuControl(document.activeElement)) closeMenu();
    });
  });
  window.addEventListener("blur", () => {
    if (state.menu) closeMenu();
  });
  document.addEventListener("keydown", event => {
    const inMenu = isMenuControl(event.target);
    if (event.key === "Escape" && state.menu) {
      event.preventDefault();
      closeMenu(inMenu && !state.minimized);
      return;
    }
    if (state.menu && event.key === "Tab" && event.shiftKey && event.target.id === "choose-Claude") {
      event.preventDefault();
      closeMenu(true);
      return;
    }
    if (state.menu && inMenu && (event.key === "ArrowDown" || event.key === "ArrowUp")) {
      event.preventDefault();
      const direction = event.key === "ArrowDown" ? 1 : -1;
      const index = apps.indexOf(event.target.id.replace("choose-", ""));
      const next = index < 0 ? (direction === 1 ? 0 : apps.length - 1) : (index + direction + apps.length) % apps.length;
      focus("choose-" + apps[next]);
    } else if (event.key === "Escape" && state.expanded && panel.contains(event.target)) {
      event.preventDefault();
      const id = state.expanded;
      update({ ...state, expanded: null }, { focusId: "chat-" + id });
    } else if (event.key === "Escape" && state.work && workWindow.contains(event.target)) {
      event.preventDefault();
      hideWork();
    }
  });
  setLanguage(state.language);
  setInterval(() => {
    const next = advance(state, now());
    if (next !== state) update(next);
  }, 100);
}

if (typeof document !== "undefined") mount();
