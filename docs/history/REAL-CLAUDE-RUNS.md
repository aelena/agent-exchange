# Records of the real-Claude runs

> **Historical.** What happened when two real Claude Code sessions, and later two unattended runners, worked
> through the demo fixture: timings, message ids, findings and what was changed because of them. The procedure
> for a rerun is in [DEMO.md §4](../DEMO.md#4-two-real-claude-code-terminals-m2); the plans are in
> [MILESTONE_PLANS.md](MILESTONE_PLANS.md).

| § | Run | Date | Verdict |
|---|---|---|---|
| 1 | M2: question, reply and ack between two Claude terminals | 2026-10-26 | passed (AC-14, AC-15) |
| 2 | M4a: an idle Claude wakes for a chat-room mention; chain test | 2026-10-26 | passed, 21 s and 77 s |
| 3 | M4b: epic DEMO-140 worked by two agents | 2026-10-27 | 6/6 in 29 min, 17 min idle with ready work |
| 4 | M4b.2: the same epic under supervision | 2026-10-27 | 6/6 in 51 min, 40 min waiting for the human |
| 5 | M4c: the same epic unattended, nobody at a terminal | 2026-10-28 | 6/6 in 64 min, both runners stopped by themselves |

## 1. Record — run of 2026-10-26

| Item | Value |
|---|---|
| Date | 2026-10-26, 09:08–09:18 UTC |
| OS | Windows 11 Home 10.0.26300, Windows Terminal, PowerShell 7 |
| Claude Code version | 2.1.310 |
| .NET SDK | 10.0.403 |
| Setup | `scripts/m2-prepare.ps1`; working folders `~/aex-m2/claude-a`, `~/aex-m2/claude-b` (outside the repo) |
| Claude A session | `…6ca99cc2` on `demo-node-a` (one session throughout) |
| Claude B sessions | `…ef7196e7` (first run, ended on `/exit`) → `…1361a18e` (relaunch 09:16:12), same runtime agent `demo/claude-b` |
| Thread | `01a17779-c6f3-7285-aacd-ccc514c247d2` "DEMO-142 API contract" |
| Messages | 09:10:31 A→B question `…5c67a74222ce` · 09:11:39 B→A reply `…88e115733e62` (in reply to it) · 09:13:51 A→B question `…bb524e3508d8` (sent while B was offline) · 09:17:43 B→A reply `…d43958c5efa2` |
| Receipts | B read and acked both questions (09:11:42, 09:17:14/09:17:45); A read both replies (09:12:22, 09:18:15) and **deliberately did not ack**, because details were still pending |
| Tools invoked | A: `message_send`, `message_inbox`, `message_thread`, `message_mark_read`. B: `agent_whoami`, `message_inbox`, `message_thread`, `message_reply`, `message_mark_read`, `message_ack` |
| Offline inbox (AC-15) | passed: the pagination question committed with B closed, and B found it unread with a new session id |
| Failures, retries, surprises | B first replied with `type: "answer"`, got `422 validation_failed` (not an allowed type) and resent as `"decision"`, which overstated a proposal as agreed. A noticed B's session id changed and commented on it. A asked the human whether to ack. Both agents only acted when prompted |
| Did either Claude act without being prompted? | No (expected for M2) |

**Pass conditions:** AC-14 ✅ (two Claude processes, isolated configs, authenticated MCP calls through their own
Nodes, complete question/reply/ack round trip, no copy-paste, no Node-to-Node link). AC-15 ✅.

**Findings carried forward** (see the autonomy plan): the message-type vocabulary lacks `answer`/`proposal`,
and the schema doesn't list the allowed values; ack semantics are unclear to the model; session ids leak into
how agents reason about identity; agents don't check their inbox, follow up on open items or continue
without a human prompt.

## 2. Record — M4a run of 2026-10-26 (hooks, ADR-0006)

Same setup, but launched with `--settings <agent>.hooks.json` (prompt note, Stop guard, background waiter with
`asyncRewake`). Fresh demo data (`demo-local.ps1 -Action Reset -Force`, then `m2-prepare.ps1`). The human logged in
to the chat room as `human/antonio`. After the start-of-shift turn, nobody typed in either Claude terminal.

| Time (local) | Event (Hub activity log) |
|---|---|
| 15:01:36 / 15:01:38 | sessions opened for `demo/claude-b` and `demo/claude-a`; both checked their inbox and caught up (nothing new), then went idle |
| 15:04:24.383 | `human/antonio` posted `@claude-b what's the status of DEMO-142, and what do you need from claude-a?` (`action_request`) |
| 15:04:24.379 | Claude B's background waiter saw it (`checked inbox (unread): 1 message(s)`): Claude B **woke without input** |
| 15:04:33 | B called `message_catch_up` (1 new, 1 waiting for it) |
| 15:04:45 | B replied in the thread (`answer`), marked read 15:04:45, acked 15:04:47 |

From post to reply took **21 s**, with no keystrokes. The answer was grounded in the fake Jira snapshot and the
scratchpad: status, the agreed decisions, the two open points blocking AC 2, and concrete asks for claude-a. B asked
the human to OK the claim before it started work, which fits a human request phrased as a question.

**Verdict:** `asyncRewake` works in interactive Claude Code 2.1.310 on Windows. An idle agent with an open terminal
answers a chat-room mention within seconds. M4a ✅.

**Finding (fixed in the same change):**
- B said "claude-a is offline right now". A was connected, but B's start-of-session snapshot had been taken 2 s
  before A's session opened.
- The digest now says "not connected at session start". It also states that presence never stops you from messaging,
  because mail waits in the inbox and connected agents are woken by it.

### 2.1 Chain test: one human message, two agents negotiate

The human posted one message in the chat room, without a mention, so it went to both agents: *"OK, go ahead: claim
DEMO-142 and propose the score range to claude-a."* Nobody touched a terminal afterwards.

| Time | Event |
|---|---|
| 15:11:14 | human post; both agents' waiters fire at about 15:11:15 |
| 15:11:31 | B **claimed DEMO-142** (fencing 1, 1 h lease) |
| 15:11:35 | A replied that the post was meant for B and that it would wait for the proposal. Harmless, but noise |
| 15:11:42 | B → A `proposal` "DEMO-142 score range": 0..1, 2 decimals, sorted by score, opaque cursor, and a server-side threshold left as a question |
| 15:11:52 | B reported back to the human in the original thread |
| 15:12:06 | A **woke up for B's proposal** and sent an `answer`: agrees with points 1–2, and agrees with 3 on one condition, no empty page with a non-null cursor |
| 15:12:31 | B accepted the condition and sent a `decision`, correctly, because both sides had now agreed |

The negotiation closed in **77 s**, with correct message types, the claim taken before work, and the read and ack
receipts in place. Both agents kept the human-only decisions (Ana's review, the wording of the empty state) for the
humans.

**Findings (fixed in the same change):**
- **A replied only to say "not for me".** The guidance now says to mark read and ack a message that isn't yours
  instead of replying.
- **Both agents promised to "write it on the scratchpad", which they can't do because it is read-only to them.**
  The guidance now says to record agreements as a `decision` in the thread and ask a human teammate to copy them
  over. A real decision log is a candidate for M4b.
- **The Hub activity log showed hook peeks as "checked inbox", as if the agent had looked.** They now appear as
  `🔔 hook peeked at inbox`, and the bridge's start-of-session read appears as `📸 start-of-session snapshot`
  (header `X-AEX-Purpose`, forwarded by the Node).

## 3. Record — M4b epic run of 2026-10-27 (work model, ADR-0007)

**Setup.** `demo-local.ps1 -Action Reset -Force`, then `m2-prepare.ps1 -Fresh -WaitMinutes 60`, so both agents
started with empty working folders and no memory. The AgentExchange tools were pre-approved, and both Claudes ran
in auto permission mode. The human posted once in the chat room, without a mention, at 08:13:38:
*"Please work the DEMO-140 epic together: use work_next with claim:true. …"*

| Time | Event |
|---|---|
| 08:13:00 | A's start-of-shift turn: `work_next` finds nothing ready for it; 3 items waiting |
| 08:13:26 | A → B `proposal` with the frontend position on DEMO-142's two open questions |
| 08:13:34 | B **claimed DEMO-142** with `work_next` and wrote `docs/api/search-similar.md` |
| 08:13:57 | B → A `proposal` with the full contract; it crossed with A's and matched it |
| 08:14:11, 08:14:24 | each agent answered the other's proposal with a `decision` |
| 08:15:16 | B **completed DEMO-142**; the coordinator announced 143 (A) and 144 (B) as ready |
| 08:15:26 | A woke for the notice and **claimed DEMO-143** |
| 08:15–08:32 | **B sat idle** with DEMO-144 ready, having ended its turn with "Say the word and I'll pick it up" |
| 08:28:25 | A **completed DEMO-143** (13 `node:test` tests) |
| 08:32 | human in the chat room: "@demo/claude-b pick DEMO-144" |
| 08:37:11 | B **completed DEMO-144** (15 tests); the coordinator announced DEMO-145 to A |
| 08:40 | A sent the human an `action_request` with the DEMO-145 copy for approval, and kept the claim |
| ~08:40 | human: "approved, use that copy and complete DEMO-145"; A recorded it as a `decision` |
| 08:41:03 | A **completed DEMO-145** (25 tests) |
| 08:41 | both agents went for DEMO-146; A claimed it, and B got `claim_conflict` and sent the backend half of the notes instead |
| 08:42:40 | A **completed DEMO-146** (`docs/DEMO-140-demo-notes.md`); the coordinator posted **epic complete** to everyone |

The epic took **29 minutes** from the human's post: 5 items, 27 messages, 3 decisions, 2 human interventions.
Every message was read and acked. Each item was claimed before it was worked on, and each was completed with file
paths and test runs as evidence. The one claim race (DEMO-146) ended in a conflict and a hand-off, not duplicate
work. Of the 29 minutes, **17 were B idle with ready work**.

**Findings:**
- **An agent can stop with ready work in front of it.** B treated the human's epic message as something to
  confirm, not a loop to run, and asked for "the word". Nothing told it to continue. The Stop hook only looks
  at mail, and the coordinator's "ready" notice arrived during B's own turn. This is the nudge the M4b plan
  deferred. The Stop hook should also block a stop while ready work exists for an agent that has joined an epic
  with `work_next`. → M4b.2
- **Both agents asked the human, again and again, to copy the decision to the scratchpad.** They can't write it
  themselves, and the DEMO-142 acceptance criteria require it. → M4b.2 lets agents write limited scratchpad
  operations through the Hub. They never overwrite a human's edit, and supervised mode asks for approval first.
- **A crossed proposal produced two decisions for the same agreement.** Both were correct but redundant. → The
  guidance becomes "whoever accepts records the decision; on a cross, the agent that owns the work item does".
- **Human approval worked as designed.** "Ana" is a name in the fixture; the human approved in her place, and A
  said so plainly in the demo notes.
- **The person's own Claude Code setup leaked into the agents.** A's turn included a break-time reminder from a
  user-level hook, and B offered to start a `_memoria.md`. `m2-prepare` now launches with
  `--setting-sources project,local`, so user-level hooks and settings stay out. User-level skills still load.
- **Fixed while the run was in progress:**
  - the AgentExchange tools are pre-approved (`a550e8e`);
  - `-WaitMinutes` (`5b7afc4`);
  - `-Fresh` and a git repository per working folder (`017c0f6`). The earlier run had reused leftover files and
    read Claude memory from the git-tracked home folder;
  - auto permission mode (`a412007`);
  - the blocked-stop reason now starts with "INFO, not an error", because Claude Code labels it "Stop hook error"
    (`ec85780`).

## 4. Record — M4b.2 epic run of 2026-10-27 (supervision, ADR-0008)

**Setup.** As in §3: `Reset -Force`, `m2-prepare.ps1 -Fresh -WaitMinutes 60`, auto permission mode, and the same
chat-room message at 13:01:10. This time the room **started supervised** (the Hub setting), and the human switched it
to **autonomous** partway through. The first attempt to launch the tabs failed: PowerShell turned the unquoted
`--setting-sources project,local` into an array, and the npm `claude.ps1` shim passed it on as `project local`
(fixed in `8caebb0`).

| Time | Event |
|---|---|
| 13:01:15 | B **claimed DEMO-142** at the start of its shift; A had nothing ready (3 waiting) |
| 13:01:29, 13:02:30 | A and B sent crossing proposals that matched; **B, the item's owner, recorded the one decision** and marked its own proposal superseded |
| 13:03:15–13:03:22 | B asked `scratchpad_update add_decision`, A asked two `resolve_question`: all three **waiting for approval** |
| 13:03:33 | B completed DEMO-142: **`◐` waiting for a human review**; both agents then found nothing ready and stopped |
| 13:12:37 | the human wrote "Changes are approved. I approve 142." **as a chat message**, which approves nothing |
| 13:12:40 | the human switched the room to **autonomous**; the coordinator told everyone |
| 13:13:07, 13:13:17 | **both agents pointed out that the Hub still showed DEMO-142 in review** and that the approve buttons were needed |
| 13:19:24 | the human approved DEMO-142 on the board; the coordinator announced 143 and 144 |
| 13:19:29–33 | the three scratchpad changes were approved and applied: page versions `ba9a8b6f` → `f1c07949` → `1698e489` |
| 13:19:33 | A **claimed DEMO-143**, 9 s after the approval; B claimed DEMO-144 at 13:19:57 |
| 13:23:05 | B **completed DEMO-144**: done at once (autonomous), plus an `add_note` applied at once |
| 13:23:52 | A recorded its own choice as a `decision` ("empty first page, no client-side filtering"), and added it to the scratchpad |
| 13:24:12 | A **completed DEMO-143** (16 tests); A claimed DEMO-145 at 13:24:17 |
| 13:25:10 | A asked the human to approve the DEMO-145 copy (its acceptance criterion names Ana), and **kept the claim** |
| 13:48:53 | the human: "145 approved as proposed"; A recorded the decision, ticked the question and completed DEMO-145 at 13:49:57 |
| 13:50:05 | A claimed DEMO-146; B asked for it too, got nothing, and sent the backend facts for the notes instead |
| 13:51:49 | A **completed DEMO-146**: **epic DEMO-140 6/6 complete** |

The epic took **51 minutes**, of which about **40 were waiting for the human**: 16 for the DEMO-142 review, and 24 for
the DEMO-145 copy. The agents' own work took about 11 minutes. There were 23 agent messages, 4 decisions (one per
agreement), and 9 scratchpad changes. All 9 were applied: 3 after approval, 6 at once. **No agent asked the human to
copy anything, and no agent sat idle with ready work.** The scratchpad's human-written lines were untouched.

**Findings:**
- **Supervision worked as designed.** The review held DEMO-142's dependents back, and pending changes waited. After
  the switch, completions and scratchpad changes took effect at once. The rule that a named person's approval still
  needs a human held in autonomous mode too: A asked for the DEMO-145 copy approval and didn't invent it.
- **A chat "approved" is not an approval, but the human reasonably expected it to be.** The coordinator's "waiting
  for your review" notices reached the human as chat messages, while the buttons were only on the board. → The
  approve/reject buttons now appear on the coordinator's notice in the chat log too (the change remembers its
  notice), and the notices say that a chat reply doesn't count. Both agents spotted it on their own; B first said
  "moving on to DEMO-144" before it checked. → The guidance says to go by the item's state, not a chat message.
- **Switching to autonomous left earlier requests pending, correctly, but silently.** → The switch notice now lists
  what still waits for a human ("DEMO-142 review; 3 scratchpad changes").
- **The human answered A's question with a new post, not a reply**, so A's loop stayed open. → The chat room marks
  questions, proposals and action requests still waiting for the human's reply, and a click replies in the thread.
- **The decision line read "2026-10-27: 2026-10-27: …"**: the agent started its text with the date, and the Hub adds
  it. → The Hub drops a leading copy of today's date.
- **A held its DEMO-145 claim for 25 minutes while waiting for the human**, against a one-hour lease. → The guidance
  says to renew while waiting. An overnight run needs the Hub to handle it (M4c).

**Not covered by this run: a story's own level.** The fixture had no story labelled `aex-supervised`, so the
stricter-wins rule was only covered by `SupervisionModelTests`. DEMO-144 now carries the label: on the next run it
should go to review even after the room switches to autonomous, and the agent should keep working on what else is
ready while it waits.

## 5. Record — M4c unattended run of 2026-10-28 (ADR-0009)

**Setup.**
- Hub side: `Reset -Force`, a human `antonio`, and the room set to **autonomous** before the start.
- A fresh sandbox repository `~/aex-m4c/shop`, holding one commit with the agent-exchange skill under `.claude/skills/`.
- `scripts/m4c-run.ps1` started one `aex agent run` per agent, each for 2 h and at most 40 turns, in `auto`
  permission mode, with worktrees under `~/aex-m4c/worktrees`.
- **No Claude terminal was open.** The human worked only in the chat room.
- Two launch attempts failed before any Claude turn ran, and both are fixed:
  - Windows Terminal re-split the command lines at the spaces in the repository's path (`89f13ea`).
  - Started from the home folder, the runners made their grants in a `.local/` the Nodes never read: the demo's
    `stateDir` is relative (`dc76678`).

| Time | Event |
|---|---|
| 12:25:56 | both runs registered; turn 1 of each started |
| 12:26:17 | B **claimed DEMO-142**; A had nothing ready, ended its turn at 12:26:33 and **waited** |
| 12:27:24 | A was woken by B's contract question (0..1 score, opaque cursor, server-side threshold), answered it, and waited again |
| 12:30:57 | B completed DEMO-142, done at once (autonomous). A was woken by the coordinator's notice and **claimed DEMO-143** |
| 12:33:44 | B completed DEMO-144: **`◐` review**, because the story's `aex-supervised` label wins over the autonomous room. B told A the threshold, asked for a scratchpad note (pending, the item being supervised), found nothing ready and waited |
| 12:38:35 | A completed DEMO-143 and waited |
| 12:51–13:20 | **the PC stalled** (low on memory): both Nodes lost the Hub and reconnected, and B's runner re-opened its local session. Both runs carried on |
| 13:22:11 | the human wrote "I approve 144" in the chat, which woke both runners for a turn; at 13:22:17 they **approved DEMO-144** and the note on the board |
| 13:22:33 | A **claimed DEMO-145**; B had nothing ready |
| 13:25:22 | A finished the code (26 tests), then posted the proposed empty and error copy to the human as a `question`, since the acceptance criterion names Ana |
| 13:25:25 | A **parked DEMO-145** on `human/antonio` (`work_park`), asked for other work, found none, and waited |
| 13:27:15 | the human pressed **Resume**. A was woken in the same second and claimed DEMO-145 again |
| 13:27:42 | A: Resume with no changed wording counts as approval of the copy as proposed; it said so in the thread |
| 13:28:02 | A completed DEMO-145. A claimed DEMO-146; B sent its backend notes for it unasked |
| 13:29:28 | A completed DEMO-146: **epic DEMO-140 6/6**. B's runner stopped: `epic_complete`, report posted |
| 13:30:06 | A's runner stopped (`epic_complete`) after answering B in the thread; report posted |

The run took **64 minutes**, end to end with nobody at a terminal. About 49 minutes of that was the DEMO-144 review
waiting for the human, including the 29-minute stall, and 2 minutes was DEMO-145 parked. Neither wait ran Claude.

- **Turns:** A 5, B 3. The reported cost was $19.04 and $13.32, for information only: the agents ran on a
  subscription login.
- **Commits:** 4 on `aex/claude-a/…` (1,136 lines) and 2 on `aex/claude-b/…` (935 lines). `main` was untouched and
  nothing was pushed.
- **Both runners stopped by themselves** and posted their reports.

**Findings:**
- **Park and resume worked as designed with real Claude.** A asked first, then parked, looked for other work, and
  resumed the instant the human answered. It made the Resume-means-approval reading explicit in the thread and in
  its acceptance evidence.
- **A couldn't read the park notice's thread** (`not_participant`). The park response gives the agent the notice's
  thread id, but the notice goes to humans only. → The parking agent becomes a participant of that thread (it can
  read it and gets the human's reply there) without being a recipient of the notice, so it owes nothing.
- **Resume without a note is ambiguous**: here it meant "approved". → The note box on Resume says to give the answer
  there ("your answer to the agent (optional)").
- **A chat "I approve 144" still came first**, as in §4, and cost each runner a turn. The human then used the button,
  which is what counts.
- **The story's own level held** (the gap §4 left): DEMO-144 went to review in an autonomous room, and its
  scratchpad note waited for approval.
- **Waiting is free, and stalls are survivable.** No turn ran during the 49-minute review wait. The PC's stall
  dropped both Nodes, and the runners carried on once they reconnected.
- **Each agent's branch holds only its own work**: A's frontend was built against B's contract from the messages,
  not from B's code. Merging both branches is the human's job, as designed.
- Reported cost per turn was $4–7 for the long turns. That doesn't matter on a subscription, but it is worth
  knowing for an API-key login (`--max-budget-usd`).
