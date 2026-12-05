# Quality review

Reviewed 2026-12-05 at commit `2471741`, on Windows 11 with .NET SDK 10.0.403 and Docker.

**Classification: portfolio-grade.** A pilot used by two people, not a production candidate.

**Status: CONDITIONAL.** The system works and its claims are backed by tests and recorded runs, but three
gates fail or are untested: there is no baseline or measurable success criterion, no performance
measurement, and the real-agent evidence is one run per scenario with the model version unrecorded. See
[what would change the status](#what-would-change-the-status).

Each gate is PASS, FAIL, NOT TESTED or NOT APPLICABLE. "Today" means run for this review on the machine
above.

## Checks run today

| Check | Command | Result |
|---|---|---|
| Build | `dotnet build AgentExchange.slnx` (Debug; warnings are errors, analyzers on) | 0 warnings, 0 errors |
| Unit | `dotnet test --project tests/AgentExchange.UnitTests` | 186 passed, 0 failed |
| Integration | `dotnet test --project tests/AgentExchange.IntegrationTests` | 138 passed, 0 failed (run before the two README-only commits) |
| Node contract | `dotnet test --project tests/AgentExchange.NodeContractTests` | 40 passed, 0 failed |
| Bridge | `dotnet test --project tests/AgentExchange.BridgeTests` | 46 passed, 0 failed |
| System | `dotnet test --project tests/AgentExchange.SystemTests` | 12 passed, 0 failed, 1 skipped: `DockerRemoteTests` (a Node in a container enrolls by code over HTTPS and survives a Hub crash) is opt-in with `AEX_DOCKER_REMOTE=1` and was not run |
| Dependencies | `dotnet list AgentExchange.slnx package --vulnerable --include-transitive` | no vulnerable packages in any of the 10 projects |
| CI | `gh run list` | `ci` (Release build, the four test tiers, the Hub image build, and the end-to-end job `scripts/demo-local.sh test`, on Ubuntu) and `image` green on `a456730`; the two later commits change only the README |

Not run today: the interactive demo ([DEMO.md](docs/DEMO.md)) by hand, any run with real Claude Code, the
two-machine checklist, a secret scanner (the review before publication used regular expressions over the
history; gitleaks was not installed).

## Baseline gates

| Gate | Status | Evidence and gaps |
|---|---|---|
| Business relevance | FAIL | The problem and who has it: README [Why](README.md#why). Acceptance criteria with stable ids (AC-1 onward): [SPECS.md](docs/history/SPECS.md). Missing: a measurable success criterion, and a comparison with the simple alternative (one agent, or two people pasting between chats) |
| Architecture | PASS | [ARCHITECTURE.md](docs/ARCHITECTURE.md), README diagrams, [ADRs 0001 to 0010](docs/ADR/), the contract in [PROTOCOL.md](docs/PROTOCOL.md) |
| Engineering quality | PASS | Warnings are errors with analyzers on (`Directory.Build.props`, `.editorconfig`); central package versions (`Directory.Packages.props`); five test tiers. Build and tests above |
| Reproducibility | PASS | `global.json` pins the SDK; `deploy/.env.example` and `deploy/seed.example.json` hold no secrets; one local path, `scripts/demo-local.{ps1,sh}`, which CI runs end to end on every push. The demo was not rerun by hand today |
| Correctness | PASS | The tiers and what each proves: README [Testing](README.md#testing). Negative cases include impersonation, foreign claims, claim races and replayed commands. Gap: no table maps each acceptance criterion to its tests |
| Security and privacy | PASS | Trust boundaries, credentials and untrusted content: [SECURITY.md](docs/SECURITY.md). Denials are audited; tokens are stored as hashes; no vulnerable dependencies today. Open findings are listed [below](#known-gaps) and the pilot limits in [SECURITY.md §7](docs/SECURITY.md#7-known-limitations-pilot) |
| Reliability | PASS | Idempotency, fencing tokens, reconnect and outage behaviour are tested (`MessagingAtomicityTests`, `ClaimTests`, `EventFeedTests`, `LocalApiContractTests`, `RunnerWaitTests`); recovery in [OPERATIONS.md](docs/OPERATIONS.md). Open findings below |
| Operability | PASS | Health endpoints, an activity log, audit events, start/stop, backup, rotation and rollback: [OPERATIONS.md](docs/OPERATIONS.md), [DEPLOY.md](docs/DEPLOY.md). No metrics or traces |
| Performance and cost | NOT TESTED | No latency, throughput or resource measurements exist. The only cost figure is what one unattended run reported ($32.36 for 8 turns, on a subscription login) |
| Delivery | PASS | CI on every push and pull request; a second workflow builds and publishes the Hub image; migrations apply at start; rollback by image tag ([DEPLOY.md](docs/DEPLOY.md)). Gaps: no tags, releases or version numbers; actions are pinned by tag, not by commit |
| Documentation | PASS | README, guides, reference, ADRs, licence and NOTICE, and [results and limitations](README.md#results-and-limitations). Gaps: no CONTRIBUTING; the specification is kept under `docs/history` and no longer maintained |
| Executive relevance | PASS | README states the problem, the results of the real runs, the failures they exposed and what remains unproven; next steps in the [roadmap](README.md#roadmap). Gap: no baseline comparison, the same one as under business relevance |

## AI and agent gates

Agents are the users of this system, and the unattended runner drives a model directly, so these apply.

| Gate | Status | Evidence and gaps |
|---|---|---|
| Run conditions recorded | FAIL | [REAL-CLAUDE-RUNS.md](docs/history/REAL-CLAUDE-RUNS.md) records the date, OS, Claude Code version (2.1.310), setup scripts, permission mode and the human's prompts. It does not record which model the sessions used |
| Evaluation sets and repeat runs | FAIL | One fixture (the DEMO-140 epic) and one run per scenario. No repeated runs, so no measure of variation; no adversarial or ambiguous cases with a real model |
| Baseline comparison | FAIL | None. The same epic was not given to a single agent or done by hand |
| Measured outcomes | PASS | Task completion, elapsed time, time waiting for the human, human interventions, turns and reported cost per run: README [results](README.md#results-and-limitations) and the records. Measured once each |
| Regression prevention | PASS | Agent behaviour is covered without a model by simulated agents and a fake Claude (`TwoAgentScenarioTests`, `EpicRunSystemTests`, `RunnerSystemTests`), in CI. There are no thresholds for real-model behaviour |
| Tracing, budgets and limits | PASS | Hub activity log and audit events; per-run turn logs; limits on hours, turns, turns per hour and budget, and a crash limit ([ADR-0009](docs/ADR/0009-unattended-runs.md), `RunnerPolicyTests`) |
| Untrusted content | PASS | Messages, Jira titles and scratchpad text are marked as data in the digest, the hooks and the runner's prompts (`HookTests`, `RunnerPolicyTests`, `SessionStartTests`); [SECURITY.md](docs/SECURITY.md). Not tested: an injection attempt against a real model |
| Identity and authorization outside the model | PASS | The sender always comes from the session, never from the request; workspace separation and claim ownership are enforced by the Hub (`NodeIdentityTests`, `MessagingAclTests`, `WorkModelTests`) |
| Write tools and approvals | PASS | Claims with fencing, idempotency keys, supervised and autonomous levels, review of completions, append-only scratchpad writes; Jira is never moved or edited ([ADR-0008](docs/ADR/0008-supervision-levels.md), `SupervisionModelTests`) |
| Side effects tested in isolation | PASS | Jira and Confluence are fakes or stubs in every automated test; unattended runs work in their own worktree and branch |
| Review, escalation and ownership | PASS | Items that need a human are parked and resumed; a human can Stop a run from the chat room; each run posts a report. No drift monitoring, which a two-person pilot does not need |

## Known gaps

Reported by the code review of 2026-12-05 and not fixed since. They were not re-verified for this document.

| Severity | Where | Problem |
|---|---|---|
| Medium/low | `Node/Cli/AdminCommands.cs`, `EnrollCommands.cs` | `aex admin … --hub-url http://…` sends the admin token in clear text. The Node refuses a non-loopback `http://` Hub; the admin commands do not |
| Medium/low | `Hub/Api/Auth.cs` (node token) | Each request with a bad node token writes an audit row before any rate limit, and nothing prunes the audit table |
| Low/medium | `Hub/Application/WorkPlanService.cs` | A retried `work_complete` in a supervised workspace returns `409` instead of replaying the first answer |
| Low/medium | `Hub/Application/ScratchpadChangeService.cs` | Two approvals of the same scratchpad change append the line to Confluence twice |
| Low/medium | `Node/Runner/TurnOutcome.cs` | A turn killed by a timeout or a crash counts as $0 towards `--max-budget-usd` |
| Low/medium | `scripts/aex-team.ps1`, `aex-team.sh` | Stale PID files are trusted, so `stop` or `update` can kill an unrelated process after a reboot |

The same review listed about fifteen low-severity findings, among them: catch-up can skip a message, an open
chat-room stream survives a token revocation, and `aex-team.sh` has no `invite`. Idempotency records are never
pruned.

Fixed since that review: completing or parking with a claim of another scope (`c51f382`), unmarked text in
the runner's prompts and `git -C` slipping past its deny list (`c51f382`), a Hub restart ending an unattended
run during a back-off (`c51f382`), and wrong admin tokens neither audited nor limited (`a456730`).

## What would change the status

In order of value for the effort:

1. **A baseline.** Give the DEMO-140 epic to one agent alone, record the same figures, and state a success
   criterion the two-agent runs are judged against. Closes business relevance and the baseline gate.
2. **Repeat the unattended run** three times, recording the model, and report the spread. Closes the two
   run gates.
3. **The two-machine pilot** ([REMOTE.md §5](docs/REMOTE.md#5-verification-checklist-ac-16)), which is the
   case the system exists for and has not been run.
4. **A small load measurement** of the Hub: message send and inbox latency at a stated rate on stated
   hardware. Closes performance.
5. The medium/low findings above, then a version tag.

Owner: the repository owner. This review does not certify the system for production use.
