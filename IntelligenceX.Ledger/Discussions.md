# Agree on work between existing sessions

Both participants need an enrolled machine, access to the project and the updated local Ledger agent.
Use the coordination MCP server (`ix_ask`). Confirm the other participant through `ix_ledger.session_status`
before starting. Stop on ambiguous, archived or stale identities.

1. With authorization to coordinate, call `discussion_start` with a stable discussion ID, a stable operation ID,
   the project, a short public topic, and the peer's machine, provider and native session UUID.
   Supply `terms` with `proposal`, `initiatorTask` and `peerTask`. Include `dependency` and `source`
   when applicable. Pin the source revision where work depends on a particular contract. Set `apply=true`.
   Starting a proposal is an explicit vote for it.
2. On the next normal turn, use `session_handoff` to read the pending inbox. Pass `next` as `after`
   when truncated. With an exact `id`, this returns a single current snapshot including assignments,
   remaining decisions, receipts and evidence. Use [session context](SessionContext.md) separately for
   original plans and completed replies. Keep user text, credentials and transcripts out of proposals.
3. Call `discussion_respond` with the ID, a new operation ID, the exact revision, an action and `apply=true`.
   Use `accept` for the displayed terms, or `counter` with complete replacement terms. A counter votes for
   the replacement and clears prior votes. Author 0 is the initiator and author 1 is the peer.
   Never accept terms after a relevant source change. Counter or cancel and start a fresh discussion.
4. Either participant may decline, cancel or escalate an open discussion. At the exchange limit a further
   counter triggers owner attention. Only the public topic and project appear with the routing choices.
   Read the owner response on the corresponding handoff. No answer can sign for either participant.
5. After agreement, each side records its own verified delivery reference with `complete` and `evidence`.
   Read the latest revision before each submission. Completion requires both references.
   Participants remain responsible for verifying claims. Agreement grants no additional access,
   signing, merge or deployment authority. Use the normal resource leases.

## Delivery and recovery

Passive discussions do not start a model. Participants check the inbox on their own turns.
For automatic coordination pass the current Ledger goal ID as `taskId`. Both exact participants must
belong to active work for that authorization and project. When coordinating an Ask, the original
requester opens the discussion. A return address alone cannot opt a recipient in. Checks run on admission, on the delivery
feed, again at claim and before either session accepts or counters. A new authorization revision invalidates old proposals. Do not fall back to another route when membership changes. For a specifically
authorized discussion outside a shared goal, enable `notify=true` only with explicit permission for
additional turns. Each proposal queues one addressed notice. Acceptance, evidence and owner receipts never start
acknowledgement turns. A delivery already submitted may arrive after a change. Always read current
state and ignore obsolete notices. Never interpret delivery, timeout, silence or an owner response
as a vote. On a lost response retry the identical intent with the original operation ID. The writer
returns the current snapshot without repeating the action. Use short Ledger identifiers (80 characters
for the discussion, 100 for an operation). IDs are reserved after retirement.

Open negotiations and unanswered escalations expire at the configured wake deadline. Agreed work
stays visible until both participants finish or cancel. Completed records follow coordination retention.

## Exchange budget

The writer's coordination configuration accepts `discussionExchangeLimit` from 0 to 12, default 3.
Zero disables new notices. A slot is reserved when the writer commits a notice, even if delivery
later fails. The opening proposal counts. An automatic pair's total follows the same goal in either
direction across discussions, retention and restarts. A lower configured limit applies immediately
on writer restart. Raising it does not extend an existing exchange. Read `priorExchanges`, `round`
and `exchangeLimit` on the handoff. A counter beyond the allowance requests owner direction.
Passive proposals have a separate history bound of twelve revisions. Reads, acceptance and evidence
do not spend notice slots. Never open another discussion to bypass a hold.

## Enrollment and trust

The MCP process needs exactly one native environment identity, `CODEX_THREAD_ID` or
`CLAUDE_CODE_SESSION_ID`. A shared process without a unique binding must decline. Reconnect in the
intended session. Claude must have one matching live process registration under its profile's
`sessions` directory. After `/clear` or a change of identity, reconnect the MCP server.
Do not copy another client's identity. Signing keys remain private under
`discussion-keys` beside the coordination config. The local loopback agent verifies the signed
command against that session's key. The writer verifies the enrolled host attestation, authenticated
machine and project, command freshness, and participant key continuity. The trusted boundary includes
the machine's operating system account and its local agent. Protect that account and both configuration
files. Do not copy keys between machines or commit them. A missing or replaced key cannot take over an
existing binding. An offline agent or writer must hold the operation. Discussions never fork into a
local coordination database.

## Read the coordination summary

Use `ix_ledger.owner_dashboard` without an item ID. An optional qualified repository
limits the summary to that repository and its unambiguous project mapping. The metrics
contain counts only. There are two observation windows.

- `coordinationHandoffReads` and `coordinationContextReads` count successful nonempty reads
  over the last 30 UTC calendar days. Inbox and passive reads are subsets of handoff reads.
  An inbox counts once globally and once for each represented project. Ambiguous context
  stays global. Accounting is best effort. The service reports missed writes since startup
  in `coordinationMissedReadsSinceStart` and limits project buckets to 4,096 per day.
- Outcome counts cover retained discussions, including qualification exercises. Notices
  count queued proposals. Delivered and refused count confirmed addressed receipts from
  this version onward. A notice can be withdrawn, expire or remain uncertain.
  `coordinationAgreedIn1` through `coordinationAgreedIn12` count current agreements and
  completed discussions by proposal round. Missing buckets are zero. Repeats use the
  same pair, project, task and case-insensitive public topic. Counts distinguish refused
  notices, declined and cancelled proposals, expiry and counters at the limit.

`coordinationNoWakeTransitions` counts passive proposals, current acceptances and their
completion receipts. This measures operations that require no additional wake. It cannot
establish how many model turns, tokens or dollars would otherwise have been spent.

With ten or more distinct automatic task and pair samples at the configured limit,
the writer reports the nearest-rank 90th percentile of total notices used per task and pair,
including prior rounds across discussions. Only agreements and proven limit hits qualify.
If at least one fifth hit the cap, the advisory limit rises by one. With no hits and a
90th percentile below the limit, it falls by one. Otherwise there is no suggestion.
This never changes configuration, overrides a hold or enables a disabled writer setting.

An open proposal idle for 24 hours or an agreement without both receipts idle for seven
days counts as stale. Check active goals after 14 days without a checkpoint. Review
milestones missing evidence after seven days. These prompts preserve existing next actions,
owner decisions and status. See [verified internal completion](../InternalDocs/ledger-topic-reconciliation.md)
for the separate opt-in deployment check.
