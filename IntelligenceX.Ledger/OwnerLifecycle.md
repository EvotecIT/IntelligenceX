# Topics and owner attention

Use one stable `topic:` ID per deliverable. A session is an execution attempt.
A parent initiative can outlive many sessions, deliveries and child milestones.
An archived conversation, a closed pull request and a reviewed installation
are different observations.

## Read the portfolio

Use `ix ledger owner_dashboard [owner/repo] --config <client.json>` or
`GET /api/ledger/v1/owner-dashboard?repo=owner/repo`. The MCP tool
`owner_dashboard` defaults to five cards per section. Supply `id` to select
one record and `limit` to adjust the cap. A truncated or stale read cannot
establish an empty inbox. A scoped view excludes unrelated projects.

The projection refreshes locally every three minutes using the existing
catalog. It adds no GitHub calls. Board holds for an owner remain visible
even when a linked PR merged. When every linked PR is finished and at least
one merged, the card has `merged: true`, is listed after open requests and is
counted in `waitingAfterMerge` instead of `waitingOnOwner` and `unread`.
A hold marked with one of the board's `acceptanceMarkers` (`Acceptance` by
default) or a current question from the assigned session still counts as waiting.
Check the original board item before acting on an old hold. Use `work_reconcile` for agent handoffs, missing owners and
detailed evidence. Merged references are candidates for verification.

## Enroll two separate roles

Generate independent random secrets of at least 32 bytes. Install the encoded
values as `topicToken` and `ownerToken` in the protected service settings.
Keep them distinct from reporter, reader and coordination credentials.
An omitted role disables its writes. The topic operator has a private
`topic-client.json` with `endpoint`, `certificateSha256` and `topicToken`.
The display uses a separate owner credential. Exchange credentials only
through trusted local provisioning. Never check them into a repository.

All ledger readers can read the dashboard. Keep questions, options and
evidence references suitable for that audience. Never include a secret,
private conversation, answer payload from another application or local
credential path. Use stable IDs and links for evidence.

## Record work

Run `IntelligenceX.Ledger topic-update <topic.json> --config <topic-client.json>`
on the enrolled operator host. It sends a checkpoint to `POST /api/ledger/v1/topics`.

```json
{
  "id": "topic:export-layout",
  "expectedRevision": null,
  "repo": "example/product",
  "title": "Choose an export layout",
  "kind": "question",
  "status": "waiting",
  "reason": "Two reviewed sample layouts are available.",
  "nextAction": "Select the example to use.",
  "answers": ["Compact", "Detailed"],
  "url": "https://github.com/example/product/issues/123",
  "steps": ["Review the samples", "Verify the selected layout"],
  "evidence": ["samples-v2"]
}
```

Use a null expected revision on creation and the exact returned revision
on updates. An identical retry is safe. A conflict requires a new read.
Keep the same ID, kind, repository, parent and canonical issue. Append
steps and evidence in matching order. Optional `goalId`, `requestId`,
`sessionId`, `pullRequests` and `parentId` link the work. Register the parent
first. Record an explicit disposition before closing a parent. The service
rejects incomplete evidence for completion and open children for either
terminal state. Evidence is the operator's attestation. For external writes
use the [separate reviewed closeout plan](../InternalDocs/ledger-topic-closeout.md).

Kinds are initiative, milestone, work, question, decision and acceptance.
Statuses are planned, active, waiting, paused, completed and retired. Only
waiting questions, decisions and acceptance requests address the owner.
Keep automatic retries and agent conversations off this surface.

## Receive and consume a response

The display posts `id`, `revision`, `device` and `action` to
`/api/ledger/v1/owner-receipt`. Use displayed only after rendering,
acknowledged for seen, snoozed with a future `snoozeUntilUtc` within seven
days, or answer with the exact `answer` from two to four question choices.
A response applies to just that revision across devices. A conflicting
answer is refused. Reconnect by reading the dashboard. An expired snooze
returns to attention. Acknowledgement and option selection confer no
authority to run commands, merge, spend money or deploy.

The responsible actor reads `answer` and supplies it as `consumedAnswer`
on the next checkpoint. Clear choices when leaving the waiting state.
Use the original authenticated approval route for consequential actions.
Keep the canonical private issue available if the display or actor is
offline. Do not wake an agent just to poll for receipt changes.

Metrics include seven-day revision counts and mean seconds from each
checkpoint or board update to a recorded display, acknowledgement or
answer. A displayed receipt describes software rendering, never human
attention. The seven-day merge list covers catalog-linked pull requests
only. Read `housekeeping --config <agent.json>` for local queue counters and
scoped usage. Quiet waits measure recorded worker waits. Avoided model
turns and hypothetical monetary savings cannot be inferred from them.
