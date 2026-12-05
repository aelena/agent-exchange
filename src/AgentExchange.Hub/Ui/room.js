// AgentExchange chat room (ADR-0004, PROTOCOL §9). Vanilla JS, no build step, no CDN.
// Every server event is only a reason to fetch; everything rendered comes from the REST API.
// Untrusted text (subjects, bodies, names) is only ever placed with textContent, never innerHTML.
"use strict";

(() => {
  const API = "/api/v1/ui";
  const PAGE = 50;
  const $ = (id) => document.getElementById(id);

  const state = {
    me: null,
    ws: null,
    messages: new Map(),   // messageId -> MessageDto (current view)
    order: [],             // messageIds, oldest first
    nextCursor: null,      // pass as ?after=
    prevCursor: null,      // pass as ?before=
    participants: [],
    replyTo: null,         // MessageDto being replied to
    thread: null,          // { threadId, subject } when viewing one thread
    pinned: false,         // viewing the pinned messages instead of the log
    stream: null,
    supervision: null,     // the workspace's level, from the board
    board: null,           // last WorkBoard, for approve/reject on the coordinator's notices
    refreshTimer: null,
    pending: { tail: false, receipts: false, people: false, board: false },
    completion: { items: [], index: 0, start: -1 },
    arrived: new Set(),    // message ids announced by the stream, not yet chimed for
    mine: new Set(),       // ids of my own posts: never chime for them
    sound: true,           // chime on new messages (per browser, localStorage)
    tray: [],              // images to send: { file, url, id, status: uploading|ready|failed, error, done }
    sending: false,
  };

  // Images (PROTOCOL §9): same limits as the Hub. Larger or other formats (an iPhone's HEIC) are re-encoded here.
  const IMG = { maxPerMessage: 4, maxBytes: 5 * 1024 * 1024, maxEdge: 2560, types: ["image/png", "image/jpeg", "image/gif", "image/webp"] };

  // ---------------------------------------------------------------- HTTP

  class ApiError extends Error {
    constructor(status, code, detail) {
      super(detail || code || `HTTP ${status}`);
      this.status = status;
      this.code = code;
    }
  }

  async function api(method, path, body, headers) {
    const init = { method, headers: { Accept: "application/json", ...(headers || {}) }, credentials: "same-origin" };
    if (method !== "GET") {
      init.headers["Content-Type"] = "application/json";
      init.body = JSON.stringify(body ?? {});
    }
    const res = await fetch(path, init);
    if (res.status === 204) return null;
    const json = await res.json().catch(() => null);
    if (!res.ok) {
      if (res.status === 401 && path !== `${API}/login`) showLogin();
      throw new ApiError(res.status, json && json.code, json && json.detail);
    }
    return json;
  }

  const wsPath = (suffix) => `${API}/workspaces/${encodeURIComponent(state.ws)}${suffix}`;

  // ---------------------------------------------------------------- DOM helpers

  function el(tag, cls, text) {
    const node = document.createElement(tag);
    if (cls) node.className = cls;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  const pad = (n) => String(n).padStart(2, "0");
  const hhmm = (iso) => { const d = new Date(iso); return `${pad(d.getHours())}:${pad(d.getMinutes())}`; };
  const dayOf = (iso) => new Date(iso).toDateString();
  const shortThread = (id) => "#" + id.replace(/-/g, "").slice(-5);

  function setStatus(kind, text) {
    const s = $("status");
    s.className = "status " + kind;
    s.textContent = text;
  }

  // ---------------------------------------------------------------- login / session

  function showLogin() {
    closeStream();
    state.me = null;
    $("login").hidden = false;
    $("room").hidden = $("composer").hidden = $("logout").hidden = $("ws-label").hidden = $("toggle-people").hidden = $("show-pinned").hidden = $("sound").hidden = true;
    $("whoami").textContent = "";
    setStatus("off", "offline");
    $("token").focus();
  }

  async function showRoom(me) {
    state.me = me;
    $("login").hidden = true;
    $("room").hidden = $("composer").hidden = $("logout").hidden = $("toggle-people").hidden = $("show-pinned").hidden = $("sound").hidden = false;
    $("whoami").textContent = me.displayName ? `${me.displayName} (${me.handle})` : me.handle;

    const select = $("workspace");
    select.replaceChildren(...me.agents.map((a) => { const o = el("option", null, a.workspace); o.value = a.workspace; return o; }));
    $("ws-label").hidden = false;
    let saved = null;
    try { saved = localStorage.getItem("aex.ws"); } catch { /* storage may be unavailable */ }
    const pick = me.agents.some((a) => a.workspace === saved) ? saved : me.agents[0].workspace;
    select.value = pick;
    await enterWorkspace(pick);
  }

  function myAgentId() {
    const a = state.me && state.me.agents.find((x) => x.workspace === state.ws);
    return a ? a.agentId : null;
  }

  async function enterWorkspace(ws) {
    closeStream();
    state.ws = ws;
    try { localStorage.setItem("aex.ws", ws); } catch { /* ignore */ }
    state.thread = null;
    state.pinned = false;
    $("thread-bar").hidden = true;
    clearReply();
    clearTray();
    state.arrived.clear();
    $("prompt").textContent = `${myAgentId()}>`;
    resetLog();
    await Promise.all([loadNewest(), loadParticipants(), loadBoard()]);
    openStream();
  }

  // ---------------------------------------------------------------- messages

  function resetLog() {
    state.messages.clear();
    state.order = [];
    state.nextCursor = state.prevCursor = null;
    $("log").replaceChildren();
    $("older").hidden = true;
  }

  function merge(list, where) {
    const fresh = [];
    for (const m of list) {
      if (!state.messages.has(m.messageId)) fresh.push(m.messageId);
      state.messages.set(m.messageId, m);
    }
    if (where === "prepend") state.order = fresh.concat(state.order);
    else state.order = state.order.concat(fresh);
  }

  async function loadNewest() {
    const page = await api("GET", wsPath(`/room?limit=${PAGE}`));
    merge(page.messages, "append");
    state.nextCursor = page.nextCursor || state.nextCursor;
    state.prevCursor = page.previousCursor || null;
    render(true);
  }

  async function loadOlder() {
    if (!state.prevCursor || state.thread || state.pinned) return;
    const pane = document.querySelector(".log-pane");
    const before = pane.scrollHeight;
    const page = await api("GET", wsPath(`/room?limit=${PAGE}&before=${encodeURIComponent(state.prevCursor)}`));
    merge(page.messages, "prepend");
    state.prevCursor = page.previousCursor || null;
    render(false);
    pane.scrollTop += pane.scrollHeight - before;
  }

  async function loadTail() {
    if (state.pinned) return loadPinned();
    if (state.thread) return loadThread(state.thread.threadId);
    if (!state.nextCursor) return loadNewest();
    let more = true;
    while (more) {
      const page = await api("GET", wsPath(`/room?limit=${PAGE}&after=${encodeURIComponent(state.nextCursor)}`));
      merge(page.messages, "append");
      if (page.nextCursor) state.nextCursor = page.nextCursor;
      more = page.messages.length === PAGE;
    }
    render(true);
  }

  // Receipts change on messages already shown: re-read the newest page and replace what we have.
  async function refreshReceipts() {
    if (state.pinned) return loadPinned();
    if (state.thread) return loadThread(state.thread.threadId);
    const page = await api("GET", wsPath(`/room?limit=${PAGE}`));
    merge(page.messages, "append");
    render(false);
  }

  async function loadThread(threadId) {
    let after = null;
    const all = [];
    let page;
    do {
      page = await api("GET", wsPath(`/threads/${encodeURIComponent(threadId)}${after ? `?after=${encodeURIComponent(after)}` : ""}`));
      all.push(...page.messages);
      after = page.nextCursor;
    } while (after);
    state.thread = { threadId, subject: page.subject };
    state.pinned = false;
    state.messages.clear();
    state.order = [];
    merge(all, "append");
    $("thread-name").textContent = `thread ${shortThread(threadId)} "${page.subject}"`;
    $("thread-bar").hidden = false;
    $("older").hidden = true;
    render(true);
  }

  // Every pinned message of the workspace, from anyone, oldest first. Unpinning one here drops it from the view.
  async function loadPinned() {
    const page = await api("GET", wsPath("/pinned"));
    const first = !state.pinned;
    state.pinned = true;
    state.thread = null;
    state.messages.clear();
    state.order = [];
    merge(page.messages, "append");
    $("thread-name").textContent = `pinned messages (${page.messages.length})`;
    $("thread-bar").hidden = false;
    $("older").hidden = true;
    render(first);
  }

  async function closeThread() {
    state.thread = null;
    state.pinned = false;
    $("thread-bar").hidden = true;
    resetLog();
    await loadNewest();
  }

  function recipientsLabel(m) {
    const others = state.participants.filter((p) => p.agentId !== m.fromAgentId).map((p) => p.agentId);
    if (m.to.length >= 3 && others.length > 0 && others.every((id) => m.to.includes(id))) return "@all";
    return m.to.join(", ");
  }

  function receiptMarks(m) {
    const total = m.receipts.length;
    if (total === 0) return null;
    const read = m.receipts.filter((r) => r.readAt).length;
    const acked = m.receipts.filter((r) => r.ackedAt).length;
    let text, cls = "rc";
    if (acked === total) { text = "✓✓"; cls += " all-acked"; }
    else if (read === total) { text = "✓"; cls += " all-read"; }
    else if (read + acked === 0) { text = "·"; }
    else { text = `✓${read}/${total}${acked ? ` ✓✓${acked}/${total}` : ""}`; }
    const span = el("span", cls, text);
    span.title = m.receipts.map((r) => `${r.agentId}: ${r.ackedAt ? "acked" : r.readAt ? "read" : "unread"}`).join("\n");
    return span;
  }

  // Reactions (thumbs_up acks a message addressed to you; agents only ever add thumbs_up).
  const REACTIONS = [["thumbs_up", "👍"], ["heart", "❤️"], ["pin", "📌"], ["smile", "🙂"], ["frown", "🙁"]];

  function reactionBar(m) {
    const box = el("span", "reacts");
    const me = myAgentId();
    const list = m.reactions || [];
    for (const [key, glyph] of REACTIONS) {
      const who = list.filter((r) => r.emoji === key).map((r) => r.agentId);
      if (who.length === 0) continue;
      const mine = who.includes(me);
      const chip = el("button", "rx" + (mine ? " mine" : ""), `${glyph} ${who.length}`);
      chip.type = "button";
      chip.dataset.react = key;
      chip.dataset.on = String(!mine);
      chip.title = who.join("\n") + (mine ? "\n(click to take yours back)" : "");
      box.append(chip);
    }
    const pick = el("span", "rx-pick");
    for (const [key, glyph] of REACTIONS) {
      if (list.some((r) => r.emoji === key && r.agentId === me)) continue;
      const b = el("button", "rx-add", glyph);
      b.type = "button";
      b.dataset.react = key;
      b.dataset.on = "true";
      b.title = key === "thumbs_up" ? "thumbs up (acknowledges it, if it is addressed to you)" : key.replace("_", " ");
      pick.append(b);
    }
    box.append(pick);
    return box;
  }

  async function react(button) {
    const li = button.closest("li[data-id]");
    if (!li) return;
    try {
      await api("POST", wsPath(`/messages/${encodeURIComponent(li.dataset.id)}/reactions`),
        { emoji: button.dataset.react, on: button.dataset.on === "true" });
      await refreshReceipts();
    } catch (e) {
      setStatus("wait", `reaction failed: ${e.message}`);
    }
  }

  function line(m) {
    const li = el("li", m.inReplyToId ? "reply" : null);
    li.tabIndex = 0;
    li.dataset.id = m.messageId;
    if (state.replyTo && state.replyTo.messageId === m.messageId) li.classList.add("selected");
    if ((m.reactions || []).some((r) => r.emoji === "pin")) li.classList.add("pinned");
    li.title = `${m.type} · thread ${shortThread(m.threadId)} · ${new Date(m.createdAt).toLocaleString()} · via ${m.fromNodeId}`;

    li.append(el("span", "t", `[${hhmm(m.createdAt)}] `));
    if (m.inReplyToId) li.append(el("span", "to", "↳ "));
    li.append(el("span", "who" + (m.fromKind === "human" ? " human" : ""), `<${m.fromAgentId}>`));
    li.append(el("span", "to", ` → ${recipientsLabel(m)} `));
    li.append(el("span", "ty", `[${m.type}]`), " ");
    if (m.workItemKey) li.append(el("span", "wi", m.workItemKey), " ");
    li.append(el("span", "subj", (m.inReplyToId ? "re: " : "") + m.subject), " ");
    const thr = el("span", "thr", shortThread(m.threadId));
    thr.dataset.thread = m.threadId;
    thr.title = "show this thread only";
    li.append(thr, " ");
    const marks = receiptMarks(m);
    if (marks) li.append(marks);
    const awaits = awaitsMyReply(m);
    if (awaits) {
      li.classList.add("awaiting");
      const tag = el("span", "awaits", "⮐ waiting for your reply (click to reply in the thread)");
      tag.title = "Answer in the thread, so the agent sees its question answered";
      li.append(tag, " ");
    }
    li.append(el("span", "body", m.body));
    const atts = attachmentsOf(m);
    if (atts) li.append(atts);
    li.append(reactionBar(m));
    const action = noticeAction(m);
    if (action) {
      li.append(action.kind === "resume"
        ? decisionButtons("resume", action.id, "resume", null)
        : decisionButtons(action.kind, action.id, "approve", action.kind === "review" ? "send back" : "reject"));
    }
    return li;
  }

  // Images on a message, each a link to the full image in a new tab. Ids come from the Hub; the URL is built here.
  function attachmentsOf(m) {
    if (!m.attachments || m.attachments.length === 0) return null;
    const box = el("span", "atts");
    for (const a of m.attachments) {
      const url = `${API}/workspaces/${encodeURIComponent(m.workspace)}/attachments/${encodeURIComponent(a.attachmentId)}`;
      const link = el("a");
      link.href = url;
      link.target = "_blank";
      link.rel = "noopener";
      link.title = `${a.fileName || "image"} · ${Math.max(1, Math.round(a.size / 1024))} KB · open full size`;
      const img = el("img");
      img.src = url;
      img.alt = a.fileName || "image";
      img.loading = "lazy";
      img.decoding = "async";
      link.append(img);
      box.append(link);
    }
    return box;
  }

  // A question, proposal or action request to me from another participant that I haven't answered in its thread.
  function awaitsMyReply(m) {
    const me = myAgentId();
    if (!me || m.fromAgentId === me || m.fromKind === "system" || !m.to.includes(me)) return false;
    if (!["question", "proposal", "action_request"].includes(m.type)) return false;
    for (const other of state.messages.values()) {
      if (other.threadId === m.threadId && other.fromAgentId === me && other.createdAt > m.createdAt) return false;
    }
    return true;
  }

  // The coordinator's "waiting for you" notice gets the same approve/reject as the board, while it is still pending.
  function noticeAction(m) {
    const board = state.board;
    if (!board || m.fromKind !== "system" || m.type !== "action_request") return null;
    const change = (board.pendingChanges || []).find((c) => c.noticeMessageId === m.messageId);
    if (change) return { kind: "change", id: change.changeId };
    if (!m.workItemKey) return null;
    const stateOf = (key) => {
      for (const e of board.epics) for (const i of e.items) if (i.key === key) return i.plan && i.plan.state;
      return null;
    };
    if (m.subject.startsWith(`${m.workItemKey} waiting for your review`)) return stateOf(m.workItemKey) === "review" ? { kind: "review", id: m.workItemKey } : null;
    if (m.subject.startsWith(`${m.workItemKey} waiting for `)) return stateOf(m.workItemKey) === "waiting" ? { kind: "resume", id: m.workItemKey } : null;
    return null;
  }

  function render(stickToBottom) {
    const pane = document.querySelector(".log-pane");
    const atBottom = pane.scrollHeight - pane.scrollTop - pane.clientHeight < 40;
    const items = [];
    let day = null;
    for (const id of state.order) {
      const m = state.messages.get(id);
      const d = dayOf(m.createdAt);
      if (d !== day) {
        day = d;
        items.push(el("li", "day", `-- ${d} --`));
      }
      items.push(line(m));
    }
    const empty = state.pinned ? "-- nothing pinned: hover a message and click 📌 --"
      : state.thread ? "-- empty thread --" : "-- nobody has said anything yet --";
    if (items.length === 0) items.push(el("li", "notice", empty));
    $("log").replaceChildren(...items);
    $("older").hidden = !state.prevCursor || !!state.thread || state.pinned;
    if (stickToBottom && atBottom) pane.scrollTop = pane.scrollHeight;
    else if (stickToBottom && state.order.length <= PAGE) pane.scrollTop = pane.scrollHeight;
  }

  // ---------------------------------------------------------------- participants

  async function loadParticipants() {
    state.participants = await api("GET", wsPath("/participants"));
    const online = state.participants.filter((p) => p.online).length;
    $("toggle-people").textContent = `people (${online}/${state.participants.length})`;
    const items = state.participants
      .slice()
      .sort((a, b) => (b.online - a.online) || a.agentId.localeCompare(b.agentId))
      .map((p) => {
        const li = el("li", (p.online ? "on " : "") + p.kind);
        li.append(el("span", "dot", "●"), " ");
        const name = el("span", "name", p.agentId);
        name.title = "mention";
        name.dataset.mention = p.agentId;
        li.append(name);
        if (p.kind === "human") li.append(el("span", "to", " (human)"));
        const meta = [p.displayName, p.roles.length ? p.roles.join(",") : null, p.nodes.length ? "on " + p.nodes.join(",") : null]
          .filter(Boolean).join(" · ");
        if (meta) li.append(el("span", "meta", meta));
        for (const c of p.claims) {
          li.append(el("span", "claim", `⚑ ${c.workItemKey}/${c.scope} until ${hhmm(c.leaseUntil)}`));
        }
        return li;
      });
    $("participants").replaceChildren(...items);
  }

  // ---------------------------------------------------------------- work board (ADR-0007, ADR-0008)

  const STATE_MARK = { done: "✓", in_progress: "▶", blocked: "⧗", ready: "○", review: "◐", waiting: "⏸" };
  const RUN_MARK = { running: "▶", waiting: "…", stopping: "■", stopped: "■" };
  const STOP_TEXT = {
    epic_complete: "epic complete", window_ended: "window ended", turn_limit: "turn limit", stop_requested: "stopped by a human",
    crash_loop: "agent kept failing", usage_limit: "usage limit reached", budget_limit: "spending cap reached", runner_error: "runner failed",
  };
  const short = (id) => (id || "").replace(/^.*\//, "");

  function decisionButtons(action, id, approveLabel, rejectLabel) {
    const box = el("span", "decide");
    const note = el("input", "note");
    note.type = "text";
    note.placeholder = action === "resume" ? "your answer to the agent (optional, passed on with Resume)" : "note (optional)";
    note.maxLength = 1000;
    note.dataset.noteFor = id;
    const approve = el("button", "approve", approveLabel);
    approve.type = "button";
    approve.dataset.action = action;
    approve.dataset.id = id;
    approve.dataset.approve = "true";
    box.append(note, approve);
    if (rejectLabel) {
      const reject = el("button", "reject", rejectLabel);
      reject.type = "button";
      reject.dataset.action = action;
      reject.dataset.id = id;
      reject.dataset.approve = "false";
      box.append(reject);
    }
    return box;
  }

  // Stop is always safe (the run finishes its turn, nothing is deleted), so it needs no confirmation.
  function stopButton(runId) {
    const box = el("span", "decide");
    const stop = el("button", "stop", "stop");
    stop.type = "button";
    stop.dataset.action = "stop";
    stop.dataset.id = runId;
    stop.title = "Stop this run after its current turn; it posts a report";
    box.append(stop);
    return box;
  }

  function renderSupervision(sup) {
    if (!sup) return;
    for (const b of $("supervision").querySelectorAll("button")) {
      b.classList.toggle("active", b.dataset.level === sup.level);
      b.setAttribute("aria-pressed", String(b.dataset.level === sup.level));
    }
    $("supervision-meta").textContent = sup.changedBy
      ? `set by ${sup.changedBy.replace(/^.*\//, "")} at ${hhmm(sup.changedAt)}`
      : "from the Hub settings";
    state.supervision = sup.level;
  }

  async function decide(button) {
    const id = button.dataset.id;
    const noteInput = button.closest(".decide").querySelector("input.note");
    const body = { approve: button.dataset.approve === "true", note: noteInput && noteInput.value.trim() ? noteInput.value.trim() : null };
    button.disabled = true;
    try {
      if (button.dataset.action === "review") {
        await api("POST", wsPath(`/work-items/${encodeURIComponent(id)}/review`), body);
      } else if (button.dataset.action === "resume") {
        await api("POST", wsPath(`/work-items/${encodeURIComponent(id)}/resume`), { note: body.note });
      } else if (button.dataset.action === "stop") {
        await api("POST", wsPath(`/runs/${encodeURIComponent(id)}/stop`), {});
      } else {
        await api("POST", wsPath(`/scratchpad/changes/${encodeURIComponent(id)}`), body);
      }
      await loadBoard();
    } catch (e) {
      button.disabled = false;
      setStatus("wait", e.message || "could not record that");
    }
  }

  async function setLevel(level) {
    if (level === state.supervision) return;
    try {
      renderSupervision(await api("POST", wsPath("/supervision"), { level }));
    } catch (e) {
      setStatus("wait", e.message || "could not change supervision");
    }
  }

  async function loadBoard() {
    const board = await api("GET", wsPath("/board"));
    const hadBoard = state.board !== null;
    state.board = board;
    if (hadBoard || state.order.length) render(false);
    $("board").hidden = false;
    renderSupervision(board.supervision);
    $("epics").replaceChildren(...board.epics.map((epic) => {
      const p = epic.progress;
      const box = el("div", "epic" + (p.complete ? " complete" : ""));
      const head = el("div", "epic-head");
      head.append(el("span", "key", p.epicKey), " ", el("span", "title", p.title), " ",
        el("span", "count", p.complete ? `${p.done}/${p.total} complete` : `${p.done}/${p.total} done`));
      box.append(head);
      if (p.cycles.length) box.append(el("div", "cycle", "cycle: " + p.cycles.join("; ")));
      const list = el("ul", "items");
      for (const item of epic.items) {
        const plan = item.plan || { state: "ready", blockedBy: [] };
        const li = el("li", plan.state);
        li.append(el("span", "mark", STATE_MARK[plan.state] || "·"), " ", el("span", "key", item.key), " ", el("span", "title", item.title));
        const who = item.activeClaims.length ? item.activeClaims[0].ownerAgentId
          : plan.state === "done" ? plan.completedBy : plan.assignedAgentId;
        const detail = [
          plan.state === "review" ? `review: ${(plan.reviewRequestedBy || "").replace(/^.*\//, "")} is waiting for you`
            : plan.state === "waiting" ? `${short(plan.parkedBy)} waits for ${plan.waitingOn ? short(plan.waitingOn) : "a human"}: ${plan.waitingReason || ""}`
            : who ? who.replace(/^.*\//, "") : null,
          plan.state === "blocked" && plan.blockedBy.length ? "← " + plan.blockedBy.join(", ") : null,
          plan.supervision === "supervised" && state.supervision === "autonomous" ? "(supervised)" : null,
          plan.state !== "done" && plan.reviewNote && plan.reviewedBy ? `returned: ${plan.reviewNote}` : null,
        ].filter(Boolean).join(" ");
        if (detail) li.append(el("span", "meta", detail));
        if (plan.state === "review") li.append(decisionButtons("review", item.key, "approve", "send back"));
        if (plan.state === "waiting") li.append(decisionButtons("resume", item.key, "resume", null));
        li.title = `${item.key}: ${plan.state}`;
        list.append(li);
      }
      box.append(list);
      return box;
    }));
    renderRuns(board.runs || []);
    loadUsage().catch(() => {});
    const pending = board.pendingChanges || [];
    $("pending-head").hidden = pending.length === 0;
    $("pending").replaceChildren(...pending.map((c) => {
      const li = el("li");
      const what = c.op === "add_decision" ? "decision" : c.op === "resolve_question" ? "resolve" : "note";
      li.append(el("span", "op", what), " ", el("span", "title", c.text));
      li.append(el("span", "meta", [c.requestedBy.replace(/^.*\//, ""), c.workItemKey, c.question ? `question: ${c.question}` : null].filter(Boolean).join(" · ")));
      li.append(decisionButtons("change", c.changeId, "approve", "reject"));
      return li;
    }));
    $("decisions").replaceChildren(...board.decisions.map((d) => {
      const li = el("li");
      li.dataset.thread = d.threadId;
      li.tabIndex = 0;
      li.title = d.text;
      li.append(el("span", "time", `[${hhmm(d.createdAt)}]`), " ", el("span", "title", d.subject));
      li.append(el("span", "meta", `${d.decidedBy}${d.with.length ? " with " + d.with.join(", ") : ""}`));
      return li;
    }));
  }

  // Token usage per agent, estimated at API list prices: a yardstick, not a bill (subscription logins).
  async function loadUsage() {
    renderUsage(await api("GET", wsPath("/usage?days=7")));
  }

  function tokens(n) {
    return n >= 1e9 ? (n / 1e9).toFixed(1) + "G" : n >= 1e6 ? (n / 1e6).toFixed(1) + "M" : n >= 1e3 ? Math.round(n / 1e3) + "k" : String(n);
  }

  function total(t) { return t.inputTokens + t.outputTokens + t.cacheReadTokens + t.cacheWriteTokens; }

  function renderUsage(u) {
    const used = total(u.total) > 0;
    $("usage-head").hidden = !used;
    if (!used) { $("usage").replaceChildren(); return; }
    const money = (c) => (c == null ? "" : ` · ≈$${Number(c).toFixed(2)}`);
    const rows = u.agents.map((a) => {
      const li = el("li");
      li.append(el("span", "key", short(a.agentId)), " ",
        el("span", "meta", `today ${tokens(total(a.today))} · ${tokens(total(a.period))}${money(a.period.costUsd)}`));
      li.title = a.models.map((m) => `${m.model} (${m.client}): ${tokens(m.totals.inputTokens)} in, ${tokens(m.totals.outputTokens)} out, `
        + `${tokens(m.totals.cacheReadTokens)} cache read, ${tokens(m.totals.cacheWriteTokens)} cache write`
        + (m.priced ? money(m.totals.costUsd) : " · no price configured")).join("\n");
      return li;
    });
    const sum = el("li", "total");
    sum.append(el("span", "key", "all"), " ", el("span", "meta", `${tokens(total(u.total))}${money(u.total.costUsd)}`));
    sum.title = u.note;
    $("usage").replaceChildren(...rows, sum);
  }

  // Unattended runs (ADR-0009): seen and stopped here, never started (only the PC that does the work starts one).
  function renderRuns(runs) {
    // A run's turn count and running/waiting state change without a durable event: poll while any run is live.
    state.runsLive = runs.some((r) => r.state !== "stopped");
    $("runs-head").hidden = runs.length === 0;
    $("runs").replaceChildren(...runs.map((r) => {
      const li = el("li", r.state);
      li.append(el("span", "mark", RUN_MARK[r.state] || "·"), " ", el("span", "key", short(r.agentId)), " on ",
        el("span", "title", r.epicKey), " ", el("span", "state", r.state));
      const turns = r.maxTurns ? `${r.turnsUsed}/${r.maxTurns} turns` : `${r.turnsUsed} turns`;
      const facts = r.state === "stopped"
        ? [`${STOP_TEXT[r.stopReason] || r.stopReason}${r.stopDetail ? ` (${r.stopDetail})` : ""}`, turns]
        : [turns, r.until ? `until ${hhmm(r.until)}` : null, r.state === "stopping" ? `stop asked by ${short(r.stopRequestedBy)}` : null];
      facts.push(r.costUsd > 0 ? `$${Number(r.costUsd).toFixed(2)}` : null, r.branch ? `branch ${r.branch} on ${r.nodeId}` : r.nodeId);
      li.append(el("span", "meta", facts.filter(Boolean).join(" · ")));
      li.title = `run ${r.runId}, started by ${r.startedBy} at ${new Date(r.startedAt).toLocaleString()}`;
      if (r.state === "running" || r.state === "waiting") li.append(stopButton(r.runId));
      return li;
    }));
  }

  // ---------------------------------------------------------------- live stream (SSE)

  function openStream() {
    closeStream();
    setStatus("wait", "connecting");
    const es = new EventSource(wsPath("/stream"));
    state.stream = es;
    es.onopen = () => { setStatus("on", "live"); schedule("tail"); schedule("people"); };
    es.onerror = () => {
      // The browser reconnects by itself and sends Last-Event-ID; check whether we are still logged in.
      setStatus("wait", "reconnecting");
      if (es.readyState === EventSource.CLOSED) {
        api("GET", `${API}/me`).then(() => setTimeout(openStream, 3000)).catch(() => {});
      }
    };
    es.addEventListener("message", (e) => {
      try { const ref = JSON.parse(e.data).refId; if (ref) state.arrived.add(ref); } catch { /* fetch anyway */ }
      schedule("tail");
    });
    es.addEventListener("receipt", () => schedule("receipts"));
    es.addEventListener("claim", () => { schedule("people"); schedule("board"); });
    es.addEventListener("work", () => schedule("board"));
    es.addEventListener("decision", () => schedule("board"));
    es.addEventListener("supervision", () => schedule("board"));
    es.addEventListener("scratchpad", () => schedule("board"));
    es.addEventListener("run", () => schedule("board"));
    es.addEventListener("context", () => schedule("people"));
  }

  function closeStream() {
    if (state.stream) state.stream.close();
    state.stream = null;
  }

  // Coalesce bursts of events (an @all post is one event per recipient) into one fetch of each kind.
  function schedule(kind) {
    state.pending[kind] = true;
    if (state.refreshTimer) return;
    state.refreshTimer = setTimeout(async () => {
      state.refreshTimer = null;
      const p = state.pending;
      state.pending = { tail: false, receipts: false, people: false, board: false };
      try {
        if (p.tail) { await loadTail(); announce(); }
        if (p.receipts && !p.tail) await refreshReceipts();
        if (p.people || p.tail) await loadParticipants();
        if (p.board) await loadBoard();
      } catch (e) {
        if (!(e instanceof ApiError && e.status === 401)) setStatus("wait", "fetch failed, retrying");
      }
    }, 150);
  }

  // ---------------------------------------------------------------- composing

  function setReply(m) {
    state.replyTo = m;
    $("replying").hidden = false;
    $("replying-to").textContent = `<${m.fromAgentId}> "${m.subject}" ${shortThread(m.threadId)}`;
    for (const li of document.querySelectorAll(".log li.selected")) li.classList.remove("selected");
    const li = document.querySelector(`.log li[data-id="${CSS.escape(m.messageId)}"]`);
    if (li) li.classList.add("selected");
    $("input").focus();
  }

  function clearReply() {
    state.replyTo = null;
    $("replying").hidden = true;
    for (const li of document.querySelectorAll(".log li.selected")) li.classList.remove("selected");
  }

  async function send() {
    const input = $("input");
    const text = input.value.trim();
    if ((!text && state.tray.length === 0) || state.sending) return;
    $("post-error").textContent = "";
    state.sending = true;
    try {
      await Promise.all(state.tray.map((t) => t.done));
      if (state.tray.some((t) => t.status === "failed")) {
        $("post-error").textContent = "Some images did not upload: remove them ([x]) or add them again.";
        return;
      }
      const body = { text };
      if (state.replyTo) body.parentMessageId = state.replyTo.messageId;
      if (state.tray.length > 0) body.attachmentIds = state.tray.map((t) => t.id);
      const key = "ui-" + (crypto.randomUUID ? crypto.randomUUID() : String(Date.now()) + Math.random());
      const sent = await api("POST", wsPath("/messages"), body, { "Idempotency-Key": key });
      if (sent && sent.messageId) state.mine.add(sent.messageId);
      input.value = "";
      autosize();
      clearReply();
      clearTray();
      schedule("tail");
    } catch (e) {
      $("post-error").textContent = e.code ? `${e.code}: ${e.message}` : e.message;
    } finally {
      state.sending = false;
      announce();
    }
  }

  // ---------------------------------------------------------------- sound

  // A short chime for a new message from someone else; two notes when it waits for my reply. Generated with Web
  // Audio: no sound file, nothing for the CSP to allow. Browsers only start audio after a click or key press on the
  // page, so the context is created on the first one.
  let audio = null;
  let lastChime = 0;

  function unlockAudio() {
    if (!window.AudioContext && !window.webkitAudioContext) return;
    if (!audio) audio = new (window.AudioContext || window.webkitAudioContext)();
    if (audio.state === "suspended") audio.resume().catch(() => {});
  }

  function tone(freq, at, length, volume) {
    const osc = audio.createOscillator();
    const gain = audio.createGain();
    osc.type = "sine";
    osc.frequency.value = freq;
    gain.gain.setValueAtTime(0.0001, at);
    gain.gain.exponentialRampToValueAtTime(volume, at + 0.015);
    gain.gain.exponentialRampToValueAtTime(0.0001, at + length);
    osc.connect(gain).connect(audio.destination);
    osc.start(at);
    osc.stop(at + length + 0.02);
  }

  function chime(urgent) {
    if (!state.sound || !audio || audio.state !== "running") return;
    const now = Date.now();
    if (now - lastChime < 1500) return; // a burst of messages chimes once
    lastChime = now;
    const t = audio.currentTime + 0.01;
    if (urgent) {
      tone(660, t, 0.18, 0.2);
      tone(990, t + 0.16, 0.3, 0.2);
    } else {
      tone(880, t, 0.25, 0.12);
    }
  }

  // Called after new messages were fetched and after my own post returned. Ids not in view (a thread or the pinned
  // view is open) count as someone else's unless I posted them.
  function announce() {
    if (state.sending || state.arrived.size === 0) return;
    const me = myAgentId();
    let any = false;
    let urgent = false;
    for (const id of state.arrived) {
      if (state.mine.has(id)) continue;
      const m = state.messages.get(id);
      if (m && m.fromAgentId === me) continue;
      any = true;
      if (m && awaitsMyReply(m)) urgent = true;
    }
    state.arrived.clear();
    if (any) chime(urgent);
  }

  function setSound(on) {
    state.sound = on;
    try { localStorage.setItem("aex.sound", on ? "on" : "off"); } catch { /* ignore */ }
    const b = $("sound");
    b.textContent = on ? "🔔" : "🔕";
    b.setAttribute("aria-pressed", on ? "true" : "false");
    b.title = on ? "Sound on new messages: click to mute" : "Muted: click for a sound on new messages";
  }

  // ---------------------------------------------------------------- images

  function addImages(files) {
    const images = [...files].filter((f) => f && f.type && f.type.startsWith("image/"));
    for (const file of images) {
      if (state.tray.length >= IMG.maxPerMessage) {
        $("post-error").textContent = `At most ${IMG.maxPerMessage} images per message.`;
        break;
      }
      const item = { file, url: null, id: null, status: "uploading", error: null, done: null };
      state.tray.push(item);
      item.done = upload(item);
    }
    renderTray();
  }

  async function upload(item) {
    try {
      const blob = await fitImage(item.file);
      item.url = URL.createObjectURL(blob);
      renderTray();
      const name = item.file.name || "pasted image";
      const res = await fetch(wsPath("/attachments") + "?name=" + encodeURIComponent(name), {
        method: "POST",
        credentials: "same-origin",
        headers: { Accept: "application/json", "Content-Type": blob.type },
        body: blob,
      });
      const json = await res.json().catch(() => null);
      if (!res.ok) {
        if (res.status === 401) showLogin();
        throw new ApiError(res.status, json && json.code, json && json.detail);
      }
      item.id = json.attachmentId;
      item.status = "ready";
    } catch (e) {
      item.status = "failed";
      item.error = e.message;
    }
    renderTray();
  }

  // Keep a supported image under the limit as it is (GIFs keep their animation). Anything else is drawn onto a
  // canvas, its long edge at most IMG.maxEdge, and saved as JPEG.
  async function fitImage(file) {
    if (IMG.types.includes(file.type) && file.size <= IMG.maxBytes) return file;
    let bitmap;
    try { bitmap = await createImageBitmap(file); } catch { throw new Error("this browser can't read that image"); }
    const scale = Math.min(1, IMG.maxEdge / Math.max(bitmap.width, bitmap.height));
    const canvas = document.createElement("canvas");
    canvas.width = Math.max(1, Math.round(bitmap.width * scale));
    canvas.height = Math.max(1, Math.round(bitmap.height * scale));
    canvas.getContext("2d").drawImage(bitmap, 0, 0, canvas.width, canvas.height);
    if (bitmap.close) bitmap.close();
    for (const quality of [0.85, 0.7, 0.5]) {
      const blob = await new Promise((resolve) => canvas.toBlob(resolve, "image/jpeg", quality));
      if (blob && blob.size <= IMG.maxBytes) return blob;
    }
    throw new Error("image too large even after scaling down");
  }

  function renderTray() {
    const tray = $("tray");
    tray.hidden = state.tray.length === 0;
    tray.replaceChildren(...state.tray.map((t, i) => {
      const li = el("li", t.status === "failed" ? "failed" : null);
      if (t.url) {
        const img = el("img");
        img.src = t.url;
        img.alt = "";
        li.append(img);
      }
      const label = t.status === "uploading" ? "uploading…" : t.status === "failed" ? `failed: ${t.error}` : (t.file.name || "pasted image");
      li.append(el("span", "name", label));
      const x = el("button", null, "[x]");
      x.type = "button";
      x.dataset.remove = String(i);
      x.setAttribute("aria-label", "Remove this image");
      li.append(x);
      return li;
    }));
  }

  // Uploads that are never sent are deleted by the Hub after a day.
  function clearTray() {
    for (const t of state.tray) if (t.url) URL.revokeObjectURL(t.url);
    state.tray = [];
    renderTray();
  }

  function removeFromTray(i) {
    const [t] = state.tray.splice(i, 1);
    if (t && t.url) URL.revokeObjectURL(t.url);
    renderTray();
  }

  function autosize() {
    const t = $("input");
    t.style.height = "auto";
    t.style.height = Math.min(t.scrollHeight + 2, 160) + "px";
  }

  // @ completion over participant ids, plus "all"; a short name after the '/' is accepted by the Hub too.
  function updateCompletion() {
    const t = $("input");
    const before = t.value.slice(0, t.selectionStart);
    const match = /(^|[\s(])@([\w./-]*)$/.exec(before);
    const box = $("completion");
    if (!match) { box.hidden = true; state.completion.items = []; return; }
    const q = match[2].toLowerCase();
    const me = myAgentId();
    const ids = state.participants.map((p) => p.agentId).filter((id) => id !== me);
    const items = ["all", ...ids].filter((id) => id.toLowerCase().includes(q)).slice(0, 12);
    state.completion = { items, index: 0, start: before.length - match[2].length };
    if (items.length === 0) { box.hidden = true; return; }
    box.replaceChildren(...items.map((id, i) => {
      const li = el("li", null, "@" + id);
      li.setAttribute("role", "option");
      li.setAttribute("aria-selected", i === 0 ? "true" : "false");
      li.addEventListener("mousedown", (e) => { e.preventDefault(); accept(i); });
      return li;
    }));
    box.hidden = false;
  }

  function moveCompletion(delta) {
    const c = state.completion;
    c.index = (c.index + delta + c.items.length) % c.items.length;
    [...$("completion").children].forEach((li, i) => li.setAttribute("aria-selected", i === c.index ? "true" : "false"));
  }

  function accept(i) {
    const t = $("input");
    const c = state.completion;
    const id = c.items[i];
    const caret = t.selectionStart;
    t.value = t.value.slice(0, c.start) + id + " " + t.value.slice(caret);
    const pos = c.start + id.length + 1;
    t.setSelectionRange(pos, pos);
    $("completion").hidden = true;
    c.items = [];
    t.focus();
  }

  function insertMention(id) {
    const t = $("input");
    const sep = t.value && !/\s$/.test(t.value) ? " " : "";
    t.value += `${sep}@${id} `;
    t.focus();
    autosize();
  }

  // ---------------------------------------------------------------- wiring

  function wire() {
    $("login-form").addEventListener("submit", async (e) => {
      e.preventDefault();
      $("login-error").textContent = "";
      const token = $("token").value.trim();
      try {
        const me = await api("POST", `${API}/login`, { token });
        $("token").value = "";
        await showRoom(me);
      } catch (err) {
        $("login-error").textContent = err.status === 429 ? "Too many attempts; wait a minute." : `Login refused: ${err.message}`;
      }
    });

    $("logout").addEventListener("click", async () => {
      try { await api("POST", `${API}/logout`, {}); } catch { /* already gone */ }
      showLogin();
    });

    $("workspace").addEventListener("change", (e) => enterWorkspace(e.target.value));
    $("older").addEventListener("click", () => loadOlder().catch(() => {}));
    $("thread-close").addEventListener("click", () => closeThread().catch(() => {}));
    $("show-pinned").addEventListener("click", () => loadPinned().catch((e) => setStatus("wait", `pinned: ${e.message}`)));
    $("cancel-reply").addEventListener("click", clearReply);
    let saved = null;
    try { saved = localStorage.getItem("aex.sound"); } catch { /* ignore */ }
    setSound(saved !== "off");
    $("sound").addEventListener("click", () => {
      unlockAudio();
      setSound(!state.sound);
      if (state.sound) { lastChime = 0; chime(false); } // a sample, so you know what it sounds like
    });
    for (const kind of ["pointerdown", "keydown"]) document.addEventListener(kind, unlockAudio, { passive: true });
    $("toggle-people").addEventListener("click", () => $("room").classList.toggle("show-people"));

    $("log").addEventListener("click", (e) => {
      if (e.target.closest(".atts a")) return; // opens the image; doesn't start a reply
      const rx = e.target.closest("button[data-react]");
      if (rx) { react(rx); return; }
      if (e.target.closest(".decide")) {
        const b = e.target.closest("button[data-action]");
        if (b) decide(b);
        return;
      }
      const thr = e.target.closest(".thr");
      if (thr) { loadThread(thr.dataset.thread).catch(() => {}); return; }
      if (window.getSelection && String(window.getSelection()).length > 0) return; // let people copy text
      const li = e.target.closest("li[data-id]");
      if (li) setReply(state.messages.get(li.dataset.id));
    });
    $("log").addEventListener("keydown", (e) => {
      if (e.target.closest(".decide") || e.target.closest(".reacts")) return;
      const li = e.target.closest("li[data-id]");
      if (li && e.key === "Enter") setReply(state.messages.get(li.dataset.id));
    });

    $("participants").addEventListener("click", (e) => {
      const name = e.target.closest("[data-mention]");
      if (name) insertMention(name.dataset.mention);
    });

    const openDecision = (e) => {
      const li = e.target.closest("li[data-thread]");
      if (li && (e.type === "click" || e.key === "Enter")) loadThread(li.dataset.thread).catch(() => {});
    };
    $("decisions").addEventListener("click", openDecision);
    $("decisions").addEventListener("keydown", openDecision);
    $("supervision").addEventListener("click", (e) => {
      const b = e.target.closest("button[data-level]");
      if (b) setLevel(b.dataset.level);
    });
    for (const id of ["epics", "pending", "runs"]) {
      $(id).addEventListener("click", (e) => {
        const b = e.target.closest("button[data-action]");
        if (b) decide(b);
      });
    }

    $("post-form").addEventListener("submit", (e) => { e.preventDefault(); send(); });
    $("attach").addEventListener("click", () => $("file").click());
    $("file").addEventListener("change", (e) => { addImages(e.target.files); e.target.value = ""; $("input").focus(); });
    $("tray").addEventListener("click", (e) => {
      const b = e.target.closest("button[data-remove]");
      if (b) removeFromTray(Number(b.dataset.remove));
    });
    const composer = $("composer");
    const hasFiles = (e) => e.dataTransfer && [...e.dataTransfer.types].includes("Files");
    for (const target of [composer, $("room")]) {
      target.addEventListener("dragover", (e) => { if (hasFiles(e)) { e.preventDefault(); composer.classList.add("dropping"); } });
      target.addEventListener("dragleave", () => composer.classList.remove("dropping"));
      target.addEventListener("drop", (e) => {
        if (!hasFiles(e)) return;
        e.preventDefault();
        composer.classList.remove("dropping");
        addImages(e.dataTransfer.files);
        $("input").focus();
      });
    }
    const input = $("input");
    // A pasted screenshot arrives as a file. Text in the same paste still goes into the box.
    input.addEventListener("paste", (e) => {
      const files = e.clipboardData ? [...e.clipboardData.files].filter((f) => f.type.startsWith("image/")) : [];
      if (files.length === 0) return;
      if (!e.clipboardData.getData("text/plain")) e.preventDefault();
      addImages(files);
    });
    input.addEventListener("input", () => { autosize(); updateCompletion(); });
    input.addEventListener("click", updateCompletion);
    input.addEventListener("blur", () => { $("completion").hidden = true; });
    input.addEventListener("keydown", (e) => {
      const open = !$("completion").hidden && state.completion.items.length > 0;
      if (open && (e.key === "ArrowDown" || e.key === "ArrowUp")) { e.preventDefault(); moveCompletion(e.key === "ArrowDown" ? 1 : -1); return; }
      if (open && (e.key === "Tab" || e.key === "Enter")) { e.preventDefault(); accept(state.completion.index); return; }
      if (open && e.key === "Escape") { $("completion").hidden = true; return; }
      if (e.key === "Escape" && state.replyTo) { clearReply(); return; }
      if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); send(); }
    });

    // Presence and claims also change without durable events (sessions coming and going).
    setInterval(() => { if (state.me && state.ws) schedule("people"); }, 30000);
    setInterval(() => { if (state.me && state.ws && state.runsLive) schedule("board"); }, 15000);
    // Usage arrives with each agent turn, without an event of its own.
    setInterval(() => { if (state.me && state.ws) loadUsage().catch(() => {}); }, 120000);
  }

  async function start() {
    wire();
    try {
      await showRoom(await api("GET", `${API}/me`));
    } catch {
      showLogin();
    }
  }

  document.addEventListener("DOMContentLoaded", start);
})();
