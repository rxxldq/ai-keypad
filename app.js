import { strings, translate } from "./strings.js";

export const apps = ["Claude", "Codex", "Nimbalyst"];
export const approvalChoices = ["approve", "approveSession", "approveAlways", "reject"];
export const planSteps = ["step.figures", "step.summary", "step.check", "step.review"];
export const stepTime = 14_000;
export const refreshTime = 650;
export const refreshLimit = 30_000;
export const noticeTime = 4_000;

export function initialState(now = 0) {
  return {
    language: "en",
    startedAt: now,
    chats: [
      { id: "pricing", app: "Codex", status: "waiting" },
      { id: "meeting", app: "Codex", status: "done" },
      { id: "report", app: "Claude", status: "running" },
      { id: "event", app: "Nimbalyst", status: "idle" },
      { id: "budget", app: "Claude", status: "running" }
    ],
    planDone: 1,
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
    nextChat: 1,
    tried: { approval: false, plan: false, chat: false }
  };
}

function withNotice(state, now, key, ...args) {
  return { ...state, notice: { key, args, until: now + noticeTime } };
}

export function advance(state, now) {
  let next = state;
  const planDone = Math.min(planSteps.length, 1 + Math.floor((now - state.startedAt) / stepTime));
  if (planDone > state.planDone) {
    next = { ...next, planDone };
    if (planDone === planSteps.length) {
      next.chats = next.chats.map(chat => chat.id === "report" ? { ...chat, status: "done" } : chat);
    }
  }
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
  return { ...state, approvalChatOpen: true, expanded: null, composer: null, menu: false };
}

export function closeApprovalChat(state) {
  return state.approvalChatOpen ? { ...state, approvalChatOpen: false } : state;
}

export function answerApproval(state, choice, now) {
  if (!state.approvalChatOpen || state.expanded !== "pricing" || !approvalChoices.includes(choice) ||
      !state.chats.some(chat => chat.id === "pricing" && chat.status === "waiting")) {
    return state;
  }
  const chats = state.chats.map(chat => chat.id === "pricing"
    ? { ...chat, status: choice === "reject" ? "idle" : "running", response: choice }
    : chat);
  return withNotice({
    ...state, chats, expanded: null, approvalChatOpen: false, tried: { ...state.tried, approval: true }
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
    id: "new-" + state.nextChat, app: state.composer, status: "running", title, titleKey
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
  const isApproval = kind === "approval";
  const chatId = isApproval ? "pricing" : "report";
  if (state.expanded === chatId) {
    if (!isApproval) return { id: "details-report" };
    return { id: state.approvalChatOpen ? "choice-approve" : "open-approval-chat" };
  }
  if (state.expanded) return { reason: "page.hintExpanded" };
  if (state.collapsed && (!isApproval || state.tried.approval)) return { reason: "page.hintCollapsed" };
  if (!visibleChats(state).some(chat => chat.id === chatId)) return { reason: "page.hintRecent" };
  return { id: state.tried.approval && isApproval ? "chat-pricing" : "details-" + chatId };
}

export function explanationAfterViewChange(previous, next, explanation) {
  if (explanation?.key === "page.approvalChatReady" && !next.approvalChatOpen) return null;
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
  const panel = byId("panel");
  const stage = panel.parentElement;
  const composer = byId("composer");
  const approvalChat = byId("approval-chat");
  const draft = byId("message");
  const taskbar = byId("taskbar");
  const t = (key, ...args) => translate(state.language, key, ...args);
  const titleOf = chat => chat.titleKey ? t(chat.titleKey) : chat.title ?? t("chat." + chat.id);
  const noticeText = notice => t(notice.key, ...notice.args.map(key => t(key)));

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
    if (state.planDone > previous.planDone) {
      notices.push(state.planDone === planSteps.length ? t("page.reportDone")
        : t("page.planStep", t("chat.report"), state.planDone, planSteps.length));
    }
    if (message) notices.push(message);
    if (notices.length) announce(notices.join(" "));
  }

  function explain(key, ...args) {
    explanation = { key, args };
    const text = t(key, ...args);
    byId("explanation").textContent = text;
    byId("explanation").hidden = false;
    announce(text);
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
    hint = "approval";
    explanation = { key: "page.approvalChatReady", args: [] };
    update(next, { focusId: "details-pricing", reveal: true,
      message: t("page.approvalChatReady") + " " + t("page.approvalRequest") });
  }

  function drawSuggestions() {
    const suggestions = [
      ["approval", "page.tryApproval"],
      ["plan", "page.tryPlan"],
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

  function drawRow(chat, focused = false) {
    const glyphs = { idle: "idle", waiting: "hand", running: "run", done: "ok" };
    const labels = { waiting: "answer.needsApproval", running: "conv.running", done: "conv.completed" };
    const title = titleOf(chat);
    const baseStatus = labels[chat.status] ? t(labels[chat.status]) : "";
    const status = chat.id === "report" && chat.status === "running"
      ? baseStatus + " " + state.planDone + "/" + planSteps.length : baseStatus;
    const row = element("li", "row " + chat.status + (chat.status === "waiting" ? "" : " ordinary") + (focused ? " focused" : ""));
    const openChat = chat.id === "pricing" && chat.status === "waiting" ? showApprovalChat : () => {
      const next = closeApprovalChat(state);
      if (next !== state) update(next, { focusId: "chat-" + chat.id });
      if (chat.app === "Nimbalyst") explain("page.openNim");
      else explain("page.openChat", chat.app);
    };
    const main = button("chat-" + chat.id, [title, chat.app, status].filter(Boolean).join(", "), "chat",
      openChat, glyphs[chat.status], false);
    main.append(element("span", "chat-title", title), element("span", "chat-app", chat.app), element("span", "state", status));
    if (hint === "approval" && chat.id === "pricing" && chat.status !== "waiting") main.dataset.highlight = "";
    row.append(main);
    if (chat.status === "waiting" || (chat.id === "report" && !state.collapsed)) {
      const key = chat.status === "waiting" ? "approval.respond" : "division.showRecords";
      const arrow = button("details-" + chat.id, t(key, title), "row-arrow", () => update(toggleDetails(state, chat.id)),
        focused ? "fold" : "open");
      arrow.setAttribute("aria-expanded", String(focused));
      if (focused) arrow.setAttribute("aria-controls", "chat-details");
      if ((hint === "approval" && chat.id === "pricing" && !focused) ||
          (hint === "plan" && chat.id === "report")) arrow.dataset.highlight = "";
      row.append(arrow);
    }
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
        const focusId = !next.collapsed && visibleChats(next).some(row => row.id === "pricing") ? "chat-pricing" : "collapse";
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
      const open = button("open-approval-chat", t("approval.openChat"), "approval-open", showApprovalChat);
      if (hint === "approval") open.dataset.highlight = "";
      help.append(element("span", "", t("approval.openFirst")), open);
      body.append(help);
    }
    return body;
  }

  function drawPlan(body) {
    const steps = element("ol", "plan-steps");
    steps.id = "chat-details";
    planSteps.forEach((key, index) => {
      const done = index < state.planDone;
      const doing = index === state.planDone;
      const step = element("li", doing ? "doing" : "");
      const status = t(done ? "conv.completed" : doing ? "conv.running" : "page.stepPending");
      step.append(icon(done ? "ok" : doing ? "run" : "wait"), element("span", "", t(key)),
        element("span", "visually-hidden", status));
      steps.append(step);
    });
    const footer = element("div", "plan-foot");
    const active = planSteps[state.planDone];
    footer.append(element("span", "", t("plan.progress", state.planDone, planSteps.length, active ? t(active) : "")),
      button("see-all", t("division.seeAll"), "", () => explain("page.planHelp"), "more", true));
    body.append(steps, footer);
  }

  function drawScreen() {
    const screen = element("div", state.collapsed ? "screen collapsed" : "screen");
    if (!state.collapsed) screen.append(drawQuota());
    const expanded = state.chats.find(chat => chat.id === state.expanded);
    const waiting = state.chats.find(chat => chat.status === "waiting");
    const body = element("div", expanded?.id === "report" ? "plan" : "");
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
    if (expanded?.id === "report") drawPlan(body);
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
      ["roles", "round.work", "tree", "page.rolesHelp"]
    ]) {
      controls.append(button(id, t(label), "round keycap", () => explain(help), glyph));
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
    panel.replaceChildren(drawTitle(), drawScreen(), drawControls());
    const details = byId("explanation");
    details.hidden = !explanation;
    details.textContent = explanation ? t(explanation.key, ...explanation.args) : "";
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
    const row = state.expanded === "pricing" ? "open-approval-chat" : state.expanded ? "details-report" : "chat-pricing";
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
      update({ ...state, expanded: null }, { focusId: "details-" + id });
    }
  });
  setLanguage(state.language);
  setInterval(() => {
    const next = advance(state, now());
    if (next !== state) update(next);
  }, 100);
}

if (typeof document !== "undefined") mount();
