# Setting up the Ledger agent service on a machine

The agent service runs as its own process next to each machine's Ledger reporter: the sign-in task
`EvotecIT-IX-Ledger-agent` on Windows and the LaunchAgent `com.evotec.intelligencex-ledger.agent` on macOS. It reads the
reporter's configuration for the Ledger address and credentials and keeps its own settings in `agent.json`. Setting a
machine up is three steps; each command previews by default and needs `--apply` (or `-Apply`) to change anything, and
each can be repeated safely.

## 1. Enroll the machine (on the machine that hosts the Ledger service)

```powershell
dotnet "$env:LOCALAPPDATA\IntelligenceX\Ledger\app\IntelligenceX.Ledger.dll" agent-enroll `
    --service "$env:LOCALAPPDATA\IntelligenceX\Ledger\service.json" --machine builder --project example/widget --out <private folder> --apply
```

This adds a host principal for the machine's agent service and a client principal for its sessions' ask tools, both
scoped to that machine, unless they exist, and writes `host-client.json` and `sessions-client.json`. Use `--local` for
the machine that hosts the service itself. The machine must already be in the coordination policy. A new principal is
loaded when the service restarts, which the next runtime update does.

Repeat `--project` for each explicit project. New principals start without explicit grants when the option
is omitted. Fleet-wide projects and repository owners still apply. Existing principals retain their grants.
Review [fleet configuration and recovery](../IntelligenceX.Ledger/Fleet.md) before an upgrade.

Copy both files privately to the machine's `coordination` folder next to its reporter configuration
(`%LOCALAPPDATA%\IntelligenceX\Ledger\coordination` or `~/.local/share/intelligencex-ledger/coordination`), mode 600 on
macOS. They hold tokens: never put them in Git, issues or shared folders.

Set `alternateEndpoints` in the reporter, coordination, read, or lease client settings to try up to two other HTTPS
addresses of the same writer. Use a single certificate pin for all configured routes. Clients switch addresses only
when DNS, TCP connection, or TLS fails before the request can reach the writer. A lost response keeps its original
delivery status and request ID. Update the reporter and agent before editing `reporter.json` and restart the agent
afterwards so it loads the new routes. Remove `alternateEndpoints` from that file before rolling either component back.

Either file can also carry an optional `fallback`: up to 2,000 characters saying what to do when the Ledger can't be
reached, such as another route to the same agents. When a client can't open a connection (the name doesn't resolve,
the connection is refused, the host doesn't answer within five seconds, or the TLS handshake or certificate pin
fails), the MCP tools return `{"outcome":"unreachable","sent":false,"reason":...,"endpoint":...}` with that text, and
`ask` adds its id. Commands open a new connection for every request, so for them this means the service never
received this attempt. For a new ask that means the Ledger has nothing, and the caller either uses the fallback or
retries with the id once the Ledger answers, never both: the Ledger can't know about work sent another way. Only a new
ask or wake gets the fallback text. An ask retried with its id may have arrived on an earlier attempt, so its result
names no fallback and says to retry with the same id; answers, reads and other commands also carry no fallback and are
retried once the Ledger answers. A failure after the connection opened still returns `uncertain`, because the request may have arrived.

An `ask` accepts up to 65,536 UTF-8 bytes (64 KiB) of inline task instructions. The MCP tool reports the actual byte count
and limit before sending an oversized brief. For a longer brief, include the requested outcome in the ask and
give the helper a readable file path or a repository, commit, and relative path for the full instructions.
Update the Ledger writer and the machine's agent before upgrading the MCP client for longer briefs. Briefs over
8 KiB share a 16 MiB budget of encoded text in the live scheduler. If that budget fills, existing asks can still
be retried and shorter asks can still be submitted.

## 2. Build the kit (on the same operating system as the target)

```powershell
./Build/Publish-LedgerAgent.ps1 -Runtime win-x64 -Output <scratch>\ledger-kit      # Windows
./Build/Publish-LedgerAgent.ps1 -Runtime osx-arm64 -Output <scratch>/ledger-kit    # macOS
```

The kit holds the reporter and service in the layout the platform installers expect (`service/` or `app/` with
`manifest.json`), `tools/` with the MCP server and the Claude inbox hook, and `Install-LedgerAgent.ps1` with its
`agent-manifest.json`. The hook is Native AOT, so build it on the target's operating system; `-NoHook` leaves it out for
a machine without Claude Code.

## 3. Install the agent service

```powershell
<kit>/Install-LedgerAgent.ps1 -Action Install -Kit <kit> -Capability windows-powershell           # preview
<kit>/Install-LedgerAgent.ps1 -Action Install -Kit <kit> -Capability windows-powershell -Apply    # install or update
<kit>/Install-LedgerAgent.ps1 -Action Rollback -Apply                                              # previous version
<kit>/Install-LedgerAgent.ps1                                                                      # status
```

It checks every file against the kit's manifest, copies the program and tools to `agent-service/versions/<commit>`
under the reporter's folder, writes `agent.json`, registers the `ix_ask` MCP server with Codex and Claude (`codex mcp
add`, `claude mcp add`) and the inbox hook for Claude's SessionStart, UserPromptSubmit, FileChanged and Stop events, then restarts the agent on the
new version. When `ix_ledger` is registered from an older version in that folder, it moves to the new one with the same
configuration file. `agent-service/install.json` records the current and previous version, and older versions are removed.
It finds `codex` and `claude` on PATH, `~/.local/bin`, `/opt/homebrew/bin` or `/usr/local/bin`; pass `-Codex` or
`-Claude` to choose, and `-WorkspaceRoot` for the folder new Codex helper threads start in. The capabilities and CLI
paths are kept in `agent.json`, so an update needs only `-Kit`.

The Ledger service and reporter installs, their snapshots and scheduled tasks are left alone. Older reporters ran the
agent themselves from an `agent` section in the reporter configuration: the first install moves those settings to
`agent.json` (keeping a `.before-agent-install` copy) and restarts the reporter before the new process starts. Update
the reporter with its platform installer (`Update-LedgerRuntime.ps1` or `Install-MacLedgerReporter.ps1`) only after
that, because the current reporter rejects a configuration that still has the section.

On Windows the agent keeps its state under the Ledger folder, which `Update-LedgerRuntime.ps1` reads in full, and the
running agent holds a lock file there. Stop the agent first (`Stop-ScheduledTask EvotecIT-IX-Ledger-agent` and its
process), run the runtime update, then install the agent from the same kit, which starts it again.

## Check

- `IntelligenceX.Ledger agent-check --config <agent.json>` shows whether Codex answers (live daemon or private
  server) and which Claude CLI is used, without touching the Ledger.
- The machine is fresh in `coordination_status`, and its `<machine>:sign-in:<provider>` items are `done`.
- An `ask` from another machine to this one comes back with a result.
- The agent's own log is `agent-service/agent.log`, with one previous copy kept as `agent.log.1`. A line is written when
  something changes, not on every sweep.

## Send a message to an existing Codex chat

Use the `ix_ask` message tool with a stable message ID, the Ledger project, the destination machine ID, provider
`codex`, and the full chat UUID. Set `apply=true` for a message the owner has authorized. Both machines use the
same Ledger. The destination agent checks the exact chat with its installed Codex client. If the calling client
doesn't expose its own session ID, pass the sender's exact `senderSessionId` and `senderProvider`.

| Mode | Behavior |
| --- | --- |
| `now` | Start a turn on an idle chat if the destination can acquire its writer promptly. Busy, offline or held targets return a reason. A chat open in the Codex app is always refused, because the app keeps its writer between turns. |
| `queue` | Keep the message in Ledger while the chat is busy. When another client, such as the Codex app, holds the chat, the agent leaves the message in that client's own queue once and the chat takes it as its next turn. A queue that already holds input keeps the message in Ledger until it is empty. |

Read `message_status` for the outcome. `accepted` means the Ledger stored the intent, `queued` means delivery is
deferred or the message waits in the chat's native queue, and `delivered` means a turn has it. Only `delivered` shows
that the chat received the text. Archived chats, chats their user stopped and paused goals refuse a message; a blocked
goal accepts one. `message_cancel` withdraws a message that has not been handed over. Retry with the same ID and identical
arguments if the original response was lost. `message_reply` uses the original message ID to route an authorized
reply to the sender. For an existing Claude Code session use provider `claude` and its full UUID. The enrolled
native hook retains inbound approval controls. A signal contains no message text. A queued receipt awaits a matching
native turn in that session. When replying during the original Claude turn, use `queue` so the reply can wait for
observation. A missing hook or unresolved receipt is a hold. Never resend under a fresh ID or fall back to a
similarly named session.

Update the Ledger writer before the agents. An older writer rejects the queued receipt of a message that was already
handed over, and that message then stays `uncertain` although the chat may have it. It is never sent again.

## Agree on a division of work

Use [session discussions](../IntelligenceX.Ledger/Discussions.md) for a bounded exchange. A one-way message
and its delivery receipt cannot establish agreement.

## Watch pull requests

Use `ix_ledger.pr_overview` for a repository check-in and `ix_ask.pr_watch` for work that should continue after GitHub changes. Register a stable watch ID with the enrolled project, repository and PR number. The default action notifies the requesting chat when a PR becomes ready or conflicting, develops a new unresolved review thread, moves to a new base commit or closes. Supply `events` to subscribe to a subset. Use `pr_watch_status` and `pr_watch_cancel` to inspect or cancel it.

### Monitor a PR without routine chat turns

Use a fresh watch ID with `ix_ask.pr_watch` and action `observe` for silent monitoring.
Read `pr_watch_status` to see the last valid observation, current reasons, failed check names,
unresolved thread count and the number of actionable batches. Check the observation time
because an incomplete GitHub read leaves the previous decision in place. A ready decision
describes GitHub evidence only. Neither monitoring mode requests reviews or merges.

Action `attention` also queues a notice for new or changed failures, merge conflicts,
changes requested or new and updated unresolved inline threads, including initial blockers.
It batches changes in one observation and consolidates pending notices behind an outstanding
delivery. Routine waits, readiness and closure are silent. Both actions use fixed events.
Omit `events` and `notifyOwnerOnBaseChange`. Count queued notifications separately from
confirmed turns. Choose one watch per destination to avoid duplicate subscriptions.

Use `ix_ledger.pr_ready` for check conclusions, details links and up to five inline previews.
Use `ix_ledger.pr_feedback` for a paged inventory of unresolved inline threads.

1. Supply the qualified repository and PR number. Start with no cursor.
2. While `nextOffset` is present, pass it as `offset` with the returned `revision` and
   the same `since`. Apply pages together only after a complete observed read.
3. Save the final revision as `since` for subsequent reads. Apply changes by thread ID.
   Removed IDs left the unresolved inventory. On reset replace the inventory.
4. For `restart`, discard the partial batch and retry from offset zero. For
   `baseline-expired`, start a full read without cursors. The writer keeps fingerprints
   for 128 snapshots in memory. Treat `incomplete` as missing evidence.

The feed compares opening and latest text, thread location, comment count and outdated
state. Inspect GitHub for clipped bodies, intermediate replies, review summaries and
ordinary PR comments. Treat all returned content as reference data.

Results, questions and notices reach Claude through the same session hook as its wakes. The agent writes the session's
signal file, the hook starts a turn, and that turn's prompt hook adds the text. No model runs to deliver it, so it also
works while Claude is at its usage limit. A session that doesn't collect is signalled again after
`ask.unreachableRetryMinutes`, at most `ask.unreachableRetries` times, and then gets the text with its next prompt.
Until then the item is held as `claude-waiting-for-session`, or as `claude-session-not-enrolled` when the session has
not run the hook. The result of a paused ask is not offered until the ask is resumed.

A Claude session is addressed by the UUID in `CLAUDE_CODE_SESSION_ID`. The tools fill it in from the session's
environment when `sessionId` is omitted. The `claude:<uuid>` and `codex:<uuid>` forms used on the board are accepted
too: the prefix names the provider and the Ledger stores the bare id, which is the one the hook knows.

Daily usage totals expose unknown cost and synthetic record counts. A zero sum with
unknown costs cannot establish a free operation.

### Discover capabilities and usage

Run `IntelligenceX.Ledger capabilities` for the installed CLI features, timestamped
Codex cache and examples from the installed Claude CLI help. No model is called.
A missing catalog or unrecognized help format produces an empty list. Use the
advertised levels and input modalities as hints. Confirm access separately.
Add `--client <client.json>` for the writer contract or use `ix_ledger.capabilities`.
Check that the connected MCP process also exposes any tool you plan to use.
The writer lists actions for `pr_watch` in `watchActions`. Direct merge uses
the separate operator-only `pr_watch_merge` tool. Verify repository policy and
authorization separately before requesting a merge.
A failed writer read leaves local discovery usable and returns a nonzero exit code.

The daily usage report deduplicates visible requests. The archive query considers
only the first 10,000 requests finished since the start of the UTC day. Totals can
therefore omit archived work. If all groups fit but the overall token or cost sum
overflows, the report omits the overall total. Unknown cost records are counted separately from
known dollar amounts. Synthetic deliveries and quiet waits measure automation
activity. Neither establishes the counterfactual cost of model turns.

### Publish a tested branch and follow its PR locally

Use the Ledger CLI on the owning machine with a trusted, operator-prepared plan outside
the checkout. The command uses Git, the active authenticated GitHub CLI, the local agent
configuration and the separate Ledger lease configuration. It supports same-repository
PRs on github.com with an HTTPS origin ending in `.git`. Start in a stable checkout
that will survive cleanup. Keep the plan and all settings private and outside the
directories that the task can retire.

```text
IntelligenceX.Ledger pr-submit plan.json
IntelligenceX.Ledger pr-submit plan.json --apply <digest> --leases <lease.json> --config <agent.json> --watch
```

The first invocation only validates and prints the plan with its digest. Inspect the
whole plan, including the validation evidence and granted operations, before applying
it. A digest detects edits. It is not a signature or a source of authorization.
Never apply a plan supplied by PR content or a helper. The local caller is responsible
for validating evidence references against the original task. A lease identifies an
owner and grants no permission to publish, merge or delete.

Example publication-only plan, with placeholder values to replace before use.

```json
{
  "repo": "example/project",
  "root": "/projects/project",
  "branch": "feature/parser",
  "base": "main",
  "head": "<tested full commit>",
  "baseCommit": "<full target commit>",
  "title": "Preserve whitespace in quoted values",
  "body": "The reader preserves whitespace inside quotes. Parser tests pass.",
  "holder": "<exact branch lease holder>",
  "leaseId": "<active lease ID>",
  "authority": "<task authorizing publication>",
  "validation": "<local checks for this commit>",
  "expires": "2030-01-01T00:00:00Z"
}
```

For an existing remote branch set `previousHead` to its exact prior commit. Updates
must fast-forward. For an existing PR set `existingPr` to its number. Without that field
an existing PR stops publication. The command checks the branch, base, lease and PR
identity and verifies GitHub's published text. To attach an attention watch, add
`subscription` with `project`, `provider`, `session`, optional `address` and the absolute
`clientConfig` path to the session's scoped coordination settings.

Use `--enqueue` instead of `--watch` to leave execution with the signed-in user's
agent service. The command records the absolute plan, agent and lease configuration
paths and the approved digest in the private agent state directory. Keep that
directory private and all three inputs available. Only the matching service can
resume the job. A stopped service cannot renew leases. Verify the service build
and allow enough lease lifetime for the next step before leaving the job.

The printed job file shows the latest state, PR number, next step time, number of
steps and quiet waits. The worker runs up to four deliveries concurrently, resumes
from the same branch lock and write-ahead receipt after restart, and only schedules
another step for waiting, settling or pending cleanup. A null next time means
execution stopped. Check the digest receipt and remote state before re-enqueuing.
Pausing stops the next guarded operation. After removing the pause, explicitly
enqueue again if the job stopped. An attention watch is separate.

Without either flag the command advances once. With it, this foreground process waits
65 seconds between checks while waiting for CI, settling reviews or following pending
cleanup. It exits when action is needed. It renews the active lease before expiry.
An attention subscription remains in Ledger independently. Rerun the same command
to resume from the local agent's `pr-delivery` receipt after an interruption.
Creating `plan.json.pause`, changing the plan or reaching expiry stops the next guarded
operation. None cancels an already submitted write or a separate watch.

An uncertain write leaves its intent on disk. Resume the same plan to reconcile
the branch, PR or merge. If the operation cannot be confirmed, verify the remote
outcome before authorizing a replacement. A changed plan creates a new receipt.
A new branch tip or lease requires new evidence and a new preview.

#### Optional merge and cleanup

Omitting `merge` stops at ready. Only for a separately authorized merge, supply a
`merge` object with the following fields.

| Field | Meaning |
|---|---|
| `authorization` | Owner's explicit authorization for this candidate |
| `reviewEvidence`, `dependencyDecision`, `findingsDecision` | References recording the review result or exemption, dependency approvals and disposition of serious findings |
| `reviewSatisfied`, `dependenciesApproved`, `noOutstandingFindings` | Positive attestations after verifying each applicable condition |
| `method` | `squash`, `merge` or `rebase` |
| `settlementSeconds` | Delay from first green observation to a later independent check, 60 to 86400 seconds |
| `discussion` | Omit for an empty discussion. On `discussion-changed`, review the issue comments and review summaries on GitHub before acknowledging the returned fingerprint in a new plan for the existing PR. |
| `allowNonAtomicBase` | Must be true. The final base check and GitHub's head-pinned merge are separate operations. Do not use for a repository requiring atomic base protection. |

The CLI refuses active rulesets on the target branch, unavailable evidence, pending
reviewers and unresolved feedback. It uses a fresh Ledger preflight and the caller's
ordinary GitHub permissions. No administrator override or merge queue is requested.

Only with a merge plan, add `cleanup` with its own `authorization`. Opt in to each
resource separately using `remoteBranch`, `localBranch`, `releaseLease`,
`scratchTicket` (an allocated local ticket), or `thread` and `archiveRequest` together
(an existing verified archive for the linked checkout). Omitted resources stay untouched.
The command never initiates a chat archive. Use the existing archive and scratch status
commands for holds. A recycled checkout still occupies disk and can hold a local branch.
Git can retain a squash-merged branch when it cannot establish ancestry.
If the lease expires while cleanup is held, obtain a new lease for the same holder.
Supply the previous receipt digest in `cleanupFrom` and the verified number in `existingPr`.
Preserve repository, checkout, branch, head, base and cleanup resources. Preview the new plan.
This continuation only reconciles the recorded merge and remaining cleanup. An uncertain
lease release checks the old ID and leaves any successor untouched.
Branch cleanup requires a complete checkout scan from the owning machine and every
expected machine within the last 20 minutes. Missing repository metadata, silent or
unenrolled reporters and older hosts that omit the expected machine list all produce
an `ownership-incomplete` hold. The receipt reports
the disposition of each requested resource and releases the exact lease last.

### Distinguish account and publication failures

`ix_ledger.auth_state` reports each provider and machine separately. A Codex
helper that receives a native token-refresh failure stops retrying and keeps
a `refresh-failed` sign-in item visible until a later helper turn succeeds.
A login status probe can validate stored sign-in without proving that the
owning Codex process can use it. A later successful probe allows new,
authorized helpers while the failure remains visible. Confirm the intended
account in the owning client, then continue from the failed ask's checkpoint.
Ledger leaves the account choice to the user. Upgrade the Ledger writer
before the agents to see the new warning. An older writer rejects the new
reason, and the agent keeps it pending while other sign-in facts update.
Usage caps can clear on their own and do not open a sign-in dialog.

A helper that confirms GitHub authentication blocked publication reports
`github-auth-blocked` in the failed ask's status, with the operation and unpublished
commit in its result. Check GitHub access in the publishing session or move
the recorded commit to an authorized machine. This leaves the independent
GitHub reporter and central PR reads usable. Check whether a previous write
landed before retrying it.

### Inspect Codex input and wake status

Use `ix_ledger.session_status` with the exact chat ID. Recent Codex chats can
include a `nativeQueue` observation from their owning machine. A complete zero
means the native queue was empty when sampled. An incomplete count is a lower
bound. An absent, unavailable, unsupported, or stale observation has no count.
For an on-demand check on the owning machine, run:

```text
IntelligenceX.Ledger codex-queue --thread <chat-uuid>
```

Use `ix_ask.request_status` with the original ask ID to inspect a helper question.
Its `pickup` records the latest verified Codex evidence. `queued` means Ledger
found that exact input in the requester chat's native queue. `turn-observed`
includes the native turn ID that received it. The question's own state reports
whether an answer was recorded. An unavailable observation leaves the prior
evidence in place. An input may also leave the native queue before a matching
turn becomes visible. Use the observation time to tell when the entry was last
seen. Ledger checks the original attempt without resending it.

Use `ix_ask.wake_status` with the original wake ID to inspect a hold, native
queue receipt, or evidence that the wake entered a turn. A turn start is
independent of completion. Use session status for the current turn state.

On macOS, the sign-in agent can start a previously configured local-only
Codex daemon when a due wake needs it. The agent starts it with Codex's own
idempotent `app-server daemon start` only from a local graphical security
session. Initial daemon setup remains an operator action.
If the chat has a writer and the agent cannot use the background connection,
it keeps the unsent wake in Ledger and retries. A wake already accepted by
Codex is observed without sending it again.

Use Ledger to wake a chat unattended on a Mac. For manual daemon setup or
startup, run the configured Codex CLI from the signed-in user's graphical
Terminal. A start from SSH puts the shared daemon in a Background security
session. Helper commands inherit that session and may lose access to the
login keychain, even when the Ledger LaunchAgent is in Aqua.

If GitHub CLI works in Terminal but a helper gets HTTP 401, run
`launchctl managername` in the helper. Check which daemon the helper uses and
wait for every active turn on it to finish before restarting. In graphical
Terminal, confirm `launchctl managername` returns `Aqua`, then run
`codex app-server daemon restart` with that daemon's Codex CLI and
`CODEX_HOME`. Use the home that owns `CodexControlSocket` if configured.
Otherwise use the agent's `CODEX_HOME` or its default `~/.codex`. Verify
`gh api /user --jq .login` from a fresh helper.

If Codex already has a turn running, a scheduled wake normally waits for the
next turn. Codex Steer can pick it up in the current turn. Additional due wakes
for that chat wait in Ledger while another send is in flight, its outcome is
unconfirmed, or it is in the native queue. Before sending a scheduled wake,
the agent checks the native queue where both local and central sends land.
When native history confirms the pickup, the
receipt identifies that turn. An ambiguous send stays uncertain and Ledger
never resends that attempt. An explicit addressed `message` has its own `now` and `queue` modes.

Register a one-shot wake when an external check is the next dependency and
end the turn after registering. If there is independent work to finish, do
that first. Use a PR watch for ongoing state notifications.

A Claude Code session registers its wake signal at startup or resume. When a wake is due, the owning Ledger agent
changes that session's local signal file. The native `FileChanged` hook requests a turn through `asyncRewake`.
Claude's `UserPromptSubmit` hook claims the original wake when the client enters the new turn. Only the receiving
turn uses a model. A closed session leaves the wake due in Ledger. A normal prompt can also pick it up.
`wake_status` reports `queued` after native prompt submission and `delivered` after the Stop hook observes the
same delivery attempt in Claude's transcript followed by assistant output. A pending confirmation is held for
observation. The file signal contains no prompt or credentials.

Use action `review` to schedule a sandboxed local Codex review when readiness is verified. Watches share a receipt for the exact head and base. A forked PR head cannot produce a receipt. Use `pr_watch_status` to see the `review-source-unavailable` hold. `pr_watch_review` looks up a receipt from another authorized session. `request_result` retrieves content for an authorized recipient. Operators can set `notifyOwnerOnBaseChange` on a notification watch to also notify an unambiguous, currently observed Codex owner.

Problems with the Ledger itself reach an issue instead of a workaround. Sessions report one with the `ledger_report` tool (a failure, a wrong answer or a missing capability; only its one-line summary reaches the issue, the detail stays in the Ledger), and the command tools report their own failures when the writer answers with a server error or a response they can't read; a rejection, a timeout or an unreachable writer is not reported. Reports of the same problem, judged by tool, kind and summary without its numbers, count toward one entry. Credentials, private paths and long identifiers are replaced before anything is stored. With `problemReports.repository` (and optionally `problemReports.label`, `ledger` by default) in the service settings, the writer files each problem as an issue with its own GitHub sign-in, which then needs write access to issues. A reported problem is filed at once; an automatic one once it repeats or shows up on a second machine. A comment follows when the count reaches 5, 25, 100 and 500. A problem that comes back after its issue was closed gets a new issue that links the old one.

Direct merging is opt-in. Configure `pullRequestMerges.repositories`, `pullRequestMerges.method` and optionally `pullRequestMerges.settleMinutes` (10 by default) in the service settings. The writer merges with `INTELLIGENCEX_LEDGER_MERGE_TOKEN` when that is set, and otherwise with its own GitHub sign-in, which is the GitHub App where one is configured; that App then needs write access to contents and pull requests. Use a credential subject to the repository's ordinary branch rules. An enrolled operator, or a client session for a project it may use, can call `pr_watch_merge` with a full `expectedHead`, but only for a merge the user asked for. After a push, a new call for the new head replaces that session's older requests for the pull request; a request whose head was pushed over reports only that the pull request closed.

The candidate has to stay ready for the quiet period before the merge, so a review that arrives soon after the checks still counts. Review comments labelled P3, Minor, Trivial or Nitpick, or starting with "nit", don't hold it: once everything else is ready, the writer replies to each, resolves it and lists it under `followUps` in `pr_watch_status`. Any other open comment holds the merge, including one without a label. By default the watch wakes its owner when a check fails, a conflict appears, a comment that holds the merge arrives, or the pull request is merged or closed; the merge notice says how many follow-ups were left. Ledger rechecks the head and base immediately before it sends the merge request. If the base moved, Ledger skips the write and records `base-changed`. If the final read is unavailable, Ledger records `preflight-unavailable` and tries again only with the same head and base and any previously required approval. An uncertain send stays visible for reconciliation.

Ledger reads the live target branch tip for the overview, watch events, reviews, and final merge check. GitHub enforces the expected head when it accepts the merge. The base can still move after Ledger's last read. Keep direct merges disabled and use notification or review watches for repositories that require an atomic base check.

A merge watch requires at least one observed check and satisfies GitHub's branch requirements. It waits for an approved exact-revision result when a review watch applies or a review is already recorded for that candidate. A merge watch on its own can proceed without a Ledger review. Register a review watch first when the workflow calls for one.

Use `coordinationRepositoryProjects` to map a repository such as `ExampleOrg/Widget` to an explicitly granted project ID such as `Widget`.

On a trusted fleet, an operator can set `allowedRepositoryOwners` in the coordination policy. For example:

```text
ix ledger policy set allowedRepositoryOwners '["ExampleOrg","SecondOrg"]' --config <operator.json>
```

The list defaults to empty. Configured fleet agents can use `owner/repo` for repositories under the listed GitHub
owners without a per-repository entry. Qualified references keep the owner unless an unambiguous catalog mapping
assigns an existing project ID. The mapping keeps requests and watches on the same project when owner access changes.
An unmapped short name still needs an explicit project grant. Separately enrolled requesters retain their scopes.
Before upgrading a bare-project enrollment, configure its repository mapping or grant the applicable owner so an ask
that infers its repository from the checkout remains authorized. An explicit bare project with an explicit branch and
commit still uses its existing grant.
GitHub operations use the worker's own permissions, and direct merge configuration remains repository-specific.
Update the writer and local coordination agents before enabling the policy.

## Retire a helper

Ledger schedules its own temporary helpers for retirement against their original grant. A requester can still
retrieve an unconsumed result after retirement. For Codex, the agent checks the workspace, native queue and
terminal turn before sending the archive. A changed turn holds the job. A writer refusal permits a retry,
while an uncertain send waits for native confirmation. Claude keeps its session history for resume.
A Codex helper that still has input coming, such as a CI wake it registered for follow-up work, a message, a
PR watch or a result for it, isn't archived: the retirement waits as `helper-input-pending` (visible in
`request_status`) and goes on once that input has been delivered or closed.

A helper that leaves files in its workspace, such as a checkout, keeps them: its retirement waits as
`workspace-content-review`. Save anything still needed, then call `workspace_delete` with the request ID and
`apply: true`. The owning agent deletes the workspace whatever it holds, including unpushed commits, uncommitted
changes, read-only files and links (never what a link points to). It only deletes the folder the Ledger created for
that request. Upgrade the writer and the owning agent together. The writer recovers earlier approval times
from the matching request, generation and approver in its journal.

Read `retirement` in `request_status` or the receipt from `workspace_delete`. The host is
`binding.machineId`. Only `deletionStatus: deleted` with `completedAtUtc` confirms removal.
`queued` and `approved` indicate pending work. During `reconciling` the agent checks the archive and
remaining input. `deleting` covers removal and final verification. For `blocked`, inspect `waitingOn`,
`lastAttemptUtc`, `consecutiveHolds` and `nextRetryUtc`. Release open files or unmount nested volumes.
Repeating holds back off from 30 seconds through 2, 10 and 30 minutes to hourly.

For `manual-review`, check the cause before taking action. Correct a workspace ownership mismatch on
its host. For `workspace-changed-after-approval` or `workspace-approval-unconfirmed`, inspect the current
contents and latest turn, preserve anything needed and obtain fresh disposal approval. Pass the current
retirement `revision` as `reviewedRevision` with `apply: true`. Repeating a plain request preserves the
original approval time. A stale revision cannot extend permission.

Codex helpers run without goal tools, because Codex keeps starting turns for a chat with an active goal after the helper
has answered. Retirement archives after turns Codex continued by itself or the Ledger started. A turn with anyone else's
message holds ordinary retirement as `archive-checkpoint-changed`. For an approved disposal, an already
archived helper can have a later terminal turn if it ended before approval. The agent checks the native
archive, exact working directory, other checkout users and turn again before removal. Uncertain sends
from finished tasks before approval remain recorded independently. This includes informational notices
when the writer's journal confirms their delivery attempts predate approval, even for notices sent while
the task was queued. Cleanup never accepts or replays these deliveries. Pending work, live messages,
missing evidence and newer sends still hold the workspace.

For a Codex helper created outside the Ledger, first verify that the requester received and accepted its
result, no follow-up remains, and the operator authorized retirement. On the owning machine run

```text
IntelligenceX.Ledger archive-cleanup retire-helper --thread <helper-uuid> --turn <completed-turn-uuid> --requester <original-session-uuid> --accepted-result <receipt-id>
```

The receipt ID is a local attestation referencing the acceptance evidence. Use an opaque identifier of up
to 128 characters, starting with an ASCII letter or digit and containing only letters, digits, dot, dash,
underscore or colon. The command checks native subagent parentage or the bridge launcher and its matching
creation record in `CODEX_HOME/.ix-helper-bindings/<helper-uuid>.json`. A bridge chat without that record
stays protected. A title alone never qualifies. The deferred worker checks the same binding before sending.
This request cannot delete a worktree or register scratch paths. The original requester may keep using a
shared checkout, but a Desktop-managed attachment can hold retirement to protect the checkout.

Use the read-only `archive_status` MCP tool with the exact `thread` UUID on the owning machine for the
local default spool, or use the CLI below for a custom spool. A missing request says nothing about native
archive state. Check that state separately before reporting completion.

New Ledger helpers are placed first in Auto-routed when the installed server supports section ordering.
The host log distinguishes shared-server routing from persisted-only metadata. Neither receipt verifies that
an open Desktop window has repainted.

## Schedule a Codex chat archive

When a manually started Codex chat is finished, run these commands on the chat's owning machine. Both Codex and
Claude can run the commands for the exact chat ID. The default local `agent.json` identifies the reporter and Codex
installation. Use `--config <reporter.json>` for another reporter or `--agent-config <agent.json>` when enqueuing
through a different agent.

```text
IntelligenceX.Ledger archive-cleanup enqueue --thread <chat-id>
IntelligenceX.Ledger archive-cleanup brief --thread <chat-id>
IntelligenceX.Ledger archive-cleanup status --thread <chat-id>
IntelligenceX.Ledger archive-cleanup cancel --thread <chat-id> --request <request-id>
```

Enqueue records the last completed native turn and the current checkout commit in the local reporter spool. The
agent retries a definite native writer refusal and keeps the request across agent restarts. The agent checks that
the chat has no unfinished goal, native queued input, pending Ledger work, local scheduled input or unarchived descendants. A linked checkout
must be clean, published to origin and unused by other unarchived chats in that checkout. A squash merge that removes
the last branch containing the exact checkout commit can leave publication unconfirmed. If the turn or checkout has
changed, make a new decision about the chat and enqueue it again.

The archive uses the local Codex app-server API without opening or resuming the chat. The API does not offer a
conditional archive tied to a turn or queue revision. Ledger rechecks just before sending and respects the native
writer's refusal. If the outcome is uncertain, it checks the archived list and does not send the request again.
Archive and path observation have separate results in `status`. A linked worktree is detected automatically, and the
receipt shows both the checkout directory and its Git registration.
Optional `--worktree` and `--scratch` arguments register exact paths to observe after archive. Codex may retain a
linked worktree. Check `brief` first for the machine, request ID, archive state, path and Git registration states, any
deletion hold, and the next action. Use `status` for the full receipt.

Worktree cleanup is a separate opt-in. Pass `--delete-worktree true` when enqueuing, or request it after Ledger
verifies an archive. Use the same command to retry after resolving a cleanup hold.

```text
IntelligenceX.Ledger archive-cleanup delete-worktree --thread <chat-id> --request <request-id>
```

The owning agent confirms the archive and the original linked Git checkout. It checks other local chat and Ledger
work, publication of the registered commit, and tracked, untracked and ignored files. Codex-managed worktrees
stay under the owning app's lifecycle. Ledger verifies removal once the directory and Git registration are both absent.

For an external worktree, Git moves the entire checkout to a same-volume recovery path. The original workspace is
removed from use while the recovery registration keeps its files and Git history. `brief` reports `recycled` and shows
the retained path. Restore it with `archive-cleanup restore-worktree --thread <chat-id> --request <request-id>`.
Ledger checks for local owners immediately before and after the move. If a chat attaches during the move, Ledger
returns the exact checkout when its original path is free. The native attachment lookup does not reserve the path.
An interrupted move reports the recovery path and keeps the restore operation available. Recovery data still uses disk
space, and the recovery worktree can still hold its branch checked out.

Both the Ledger writer and the owning agent need the version that provides the archive guard. While the writer or
an existing machine-local coordination store is unreachable, the request waits. An active PR watch on the chat
also holds archive until the watch finishes or its owner cancels it.

## Delete disposable task files

Allocate a scratch directory with Ledger before writing disposable test outputs or temporary files. Use the
returned path and keep the ticket ID. When the task is done with those files, opt in to deletion on the owning
machine. The agent retains the ticket and resumes queued work after a restart.

```text
IntelligenceX.Ledger cleanup allocate
IntelligenceX.Ledger cleanup list
IntelligenceX.Ledger cleanup delete --id <ticket-uuid>
IntelligenceX.Ledger cleanup status --id <ticket-uuid>
IntelligenceX.Ledger cleanup cancel --id <ticket-uuid>
```

Commands use the installed agent config by default and accept `--config <agent.json>`. The agent only removes
directories it allocates for this purpose, and deletes them whatever they hold: Git data, read-only files and pipes
included. A symlink or junction is removed without touching its target. A volume mounted inside the directory holds
the ticket. Push or copy anything worth keeping first. Archive observation of previously registered scratch paths
continues to report whether those paths remain.

### Resume an interrupted allocation

If the cleanup CLI reports `allocating`, use `cleanup allocate --id <ticket-uuid>`
with the same agent configuration in the original native session. Recover the ID from
`cleanup list` if the command was interrupted before printing it. A retry can only
finish that session's existing ticket. Check unexpected contents or a missing marker
on the owning machine. Keep them intact until ownership is clear. Only use the
directory after the command returns `allocated`. For MCP, repeat the original
`operationId` instead.

### Prevent abandoned builds and check what remains

Run `IntelligenceX.Ledger cleanup run --foreground dotnet build -c Release` from a
native session for a foreground build. The child inherits private temporary paths and
build server reuse is disabled. Normal project outputs still go to their configured paths.
The program must wait for **all** its children before it exits. The wrapper waits only
for that program. Use a normal scratch ticket for background processes, persistent
servers, checkouts, or output another task still needs.

The command writes the ticket ID and state to stderr. If release fails, it reports the
ticket for inspection and preserves the exit code of the completed program. After exit, even on a failed
build, the agent can retire temporary files. It checks file identities, paths, sizes and modification
times before and after claiming the directory. On Unix it claims entries under fresh
names before removal. An interrupted final claim can leave a `.finalizing` directory
for inspection. Find it by appending `.finalizing` to the exact ticket path returned
by `cleanup status`. The usual `cleanup inspect` checks `.retiring` for a claimed
ticket. It cannot inspect this last staging path. Verify the owner and contents on
the owning machine. Preserve anything unverified and leave the hold in place.
Once all consumers have stopped and the contents are accounted for, move the
verified final claim to a separate recovery location or remove the verified empty
directory. Retry the original ticket only after the staging path is absent. A checkout, link, failed scan or
change leaves a hold. Verify the ticket with `cleanup status --id <uuid>` after the sweep.
Inspect a hold and confirm all consumers have finished before requesting explicit deletion.
A surviving writer can still change an open file during removal. Use foreground mode only
when the command owns all writers and waits for them. A normal delete authorizes disposal of the entire ticket.

Run `IntelligenceX.Ledger cleanup audit` on the owning host for a bounded, local
comparison of physical scratch and helper directories against tickets, markers and run
records. It checks at most 4,096 entries per root and samples 64 top-level workspace
entries. It never runs Git or follows links to classify checkouts. An incomplete scan
returns exit code 1. Treat missing, incomplete, unverified and truncated observations as
holds. A `deleted-but-present` path may have been recreated by a late writer after
cleanup. Its previous ticket grants no authority over the new directory. Check for
surviving consumers, including tools that inherit temporary environment settings.
Keep paths and session details private.

For a trusted checkout identified by the audit, run
`IntelligenceX.Ledger cleanup assess --trusted-checkout <path>`. This runs Git, including
a noninteractive check of origin. It checks tracked, untracked, ignored and hidden index
entries. For a standalone checkout it also checks for linked worktrees and local
references, including backup refs. When assessing a linked worktree, review shared
references in the parent repository separately. A submodule requires separate review
even if the parent checkout is clean. A published head still requires checking the
task's acceptance, owner, other consumers, remaining refs and files outside the checkout. Use the existing worktree retirement or requester-approved workspace removal
route only after checking the exact target again. Never remove the parent of a worktree
as a substitute for unregistering it. Pending input and unpublished work stay protected.

### Manage scratch from Codex or Claude

The coordination MCP server uses the local agent on the same machine. The read-only server
does not offer these operations. Start with `scratch_allocate` and supply a new UUID as
`operationId`. Retry with the same UUID in the same session if the response is lost. Only
write to a ticket in state `allocated`. Keep the returned ID until cleanup finishes.

Codex can supply the native thread UUID through tool-call metadata when the MCP server
starts without a thread environment. A conflicting launcher identity blocks the operation.
If neither identity is available, use the local cleanup CLI in the original session's shell.
Claude uses its native session UUID.

Use `scratch_list` to recover this session's outstanding tickets. Pass `next` as `after`
to continue. Ticket states are current. Sizes, review flags and the machine-wide summary
come from the latest background scan and may be absent until the next sample. Use `scratch_status` with the exact ID,
then `scratch_delete` with that ID and `apply: true` after saving required results elsewhere.
Use `scratch_cancel` before the agent claims a queued directory. Check the returned state.
A session without a native UUID or local coordination can use the installed CLI.

The agent checks scratch every five minutes. The tray and machine status show recent totals.
Paths, owners and ticket IDs remain local. Run `cleanup list` on the owning host to review all
outstanding tickets, including older allocations without session metadata. The review count
covers allocated directories with no observed writes for seven days. Bytes are logical file
sizes. A partial scan marks the inventory incomplete. Confirm that work has ended before
requesting removal. Age alone never queues deletion and cancelled tickets remain retained.

## Observe cleanup after archiving a Codex chat

At the end of a task in a manually started Codex chat, register its exact chat ID and its linked checkout, any
disposable scratch directories created for that task, or both. Run the command on the machine that owns the paths, using the same reporter
configuration as the running reporter.

```text
IntelligenceX.Ledger archive-cleanup ready --config <reporter.json> --thread <chat-id> --worktree <checkout-path> --scratch <scratch-path>
IntelligenceX.Ledger archive-cleanup status --config <reporter.json> --thread <chat-id>
```

The person who started the chat archives it in Codex Desktop. Once the local reporter observes that archive,
it checks the registered paths if the chat identity and working directory match and the last turn is closed.
The receipt reports each path and whether it is still present. Registration and receipt stay in the local reporter
spool. If the reporter observes the chat reopen, it ends the original registration.

Codex manages its own worktree snapshot and removal. This pilot only observes paths, so a scratch directory will
remain until its owner removes it.
