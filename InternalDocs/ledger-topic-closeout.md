# Close a verified topic and its project item

Use `work_reconcile` to find candidates. Inspect the original request, current
ownership, remaining holds and each acceptance criterion before preparing a
closeout. A PR merge proves integration only. If the request includes installation,
runtime behavior, owner review, package publication or cleanup, keep it open
until that evidence exists. Preserve planned, paused and declined work.

## Prepare one private plan

Use the canonical `topic:` ID from the topic record. Keep the plan and proof in
a trusted local directory controlled by the account running the agent. The
reviewer records exactly who authorized closure, which evidence they verified
and why it satisfies the request. The digest binds that decision to the plan.
It cannot authenticate the reviewer or decide whether the evidence is sufficient.

The example below uses fictitious IDs, dates and a placeholder hash. Replace
them with the current values. Expiry must be in the next 24 hours. Each proof
must be a nonempty local file of at most 16 MiB. Prefer a small reviewed test
or deployment receipt. Remove secrets before hashing. The command accepts one
to 32 distinct criteria and checks each SHA-256 before sending.

```json
{
  "topicId": "topic:sample-render",
  "repo": "example/project",
  "number": 17,
  "issueId": "I_sample",
  "issueUpdatedAtUtc": "2026-03-24T11:35:12Z",
  "viewer": "operator-account",
  "authority": "Owner approved closing request 17 and marking the linked card Done after visual acceptance",
  "reviewer": "reviewer-session-id",
  "expiresAtUtc": "2026-03-24T12:30:00Z",
  "acceptance": [
    {
      "criterion": "The requester accepted the rendered layouts",
      "artifact": "/private/evidence/render-acceptance.json",
      "sha256": "<64 hex digits>",
      "accepted": true
    }
  ],
  "board": {
    "projectId": "PVT_sample",
    "itemId": "PVTI_sample",
    "fieldId": "PVTSSF_sample",
    "currentOptionId": "01234567",
    "doneOptionId": "89abcdef",
    "updatedAtUtc": "2026-03-24T11:35:18Z"
  }
}
```

Read `viewer.login`, issue `id` and `updatedAt` from authenticated GitHub
GraphQL. Use the exact IDs and timestamp of the linked project item, its
project, the single-select `Status` field, its current selection and the
`Done` option. Omit `board` for issue-only authority. The executor leaves all
other fields and items alone. It never posts a comment. Existing requests
closed as completed can start with board repair by pinning their closed
revision.

## Check, authorize and verify

```text
IntelligenceX.Ledger topic-closeout plan.json
IntelligenceX.Ledger topic-closeout plan.json --apply <digest> --config <agent.json> --enqueue
```

The first command validates local evidence and prints the plan with its digest.
Read it and compare with the authorized scope before applying. Omit `--enqueue`
to execute in the foreground. Omit `--config` to use the local agent's default.
Only enroll on one machine. The agent serializes attempts per issue within
its state directory. GitHub has no atomic cross-resource transaction here.
Keep other actors off the same task while the agent verifies both resources.

The worker uses the installed authenticated `gh` client for GitHub.com and reads
the exact issue and optional linked item before changing anything. It pins the
viewer, node IDs, issue and board revisions and status selection. It fingerprints
the revisions of every discussion comment, including earlier owner responses.
Incomplete, changing or duplicate pages and discussions over 1,000 comments
stop the run. The executor closes the issue as completed and verifies the exact
close event before setting the separate project field. If GitHub already set
the field to Done, verification suffices.

Read `<agent-state>/topic-closeout/<digest>.json` for the durable result. Only
`complete` confirms all requested readbacks. Record the receipt under the same
topic with `topic-update` and reconcile any remaining project fields separately.
A completed receipt describes the verified checkpoint. Reopening an issue
requires a new review, never a replay of the old approval.

## Interruptions and recovery

- Keep the original plan and proof available. To pause, create
  `plan.json.pause` beside the plan. A pause cannot recall a write already sent.
- The worker persists intent before each send. After GitHub confirms the close,
  the worker saves the issue revision, event ID and transition count before
  reading back the issue. Recovery requires the same evidence. A lost mutation
  response, intervening reopen or changed discussion stops for review. A
  completed issue stays closed even if the board update fails. Never resend
  an ambiguous write.
- Transient I/O errors receive up to three scheduled retries. On a hold, inspect
  `reason`, `pending`, the current request and the board. Stopped jobs leave
  the active queue and retain the receipt and enrollment history.
- After verifying that scope and evidence still match, remove the pause and
  explicitly enqueue the same digest to resume. Changes or expiry require
  a newly reviewed plan. Resolve any ambiguous send before authorizing a
  replacement. Never clear a pending marker or edit a receipt by hand.
