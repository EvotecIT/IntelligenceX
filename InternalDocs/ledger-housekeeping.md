# Measure quiet work and retained receipts

Run on the machine that owns the queues. The command reads the local agent
and reporter settings, then counts retained state without launching workers
or changing jobs. It emits aggregate JSON without task titles, checkout paths,
account tokens, request IDs, proofs or session IDs.

```text
IntelligenceX.Ledger housekeeping --config <agent.json>
IntelligenceX.Ledger housekeeping --config <agent.json> --day 2026-03-24
IntelligenceX.Ledger housekeeping --config <agent.json> --local-only
```

The default includes one read of the coordination usage report for the current
UTC day. The date option selects another UTC day for that report only.
`--local-only` skips the usage request.

## Read the result

- `pulls.steps` and `pulls.quietWaits` sum the actual counters on retained
  PR delivery jobs. A quiet wait records that the agent scheduled another
  check without a model turn. This includes waiting for a branch lock.
  Terminal jobs keep their earlier waits. A fresh enqueue under the same
  digest keeps the counters.
- `pulls.states` separates current waits, failed worker attempts,
  pauses, agent attention, unresolved writes, holds and successful outcomes.
  `foregroundWaiting` means the last receipt could wait and has no retained
  background enrollment. It cannot establish that a process is still alive.
- `topics` counts [closeout](ledger-topic-closeout.md) jobs and their
  receipts. `unconfirmed` counts outstanding write intents. Reconcile
  them against GitHub before authorizing a replacement.
- `archives` counts deferred archive records. `cleanupPending` and
  `cleanupHeld` identify archived chats whose independent worktree
  cleanup still needs attention. `scratch` summarizes local disposal tickets.
- `usage` covers the coordinator records visible to the authenticated
  host for that UTC day. Multiple hosts may see the same request. Never sum
  these reports across machines. The report can include at most 10,000 archived
  requests alongside live ones. Missing aggregates or unreadable usage leave
  the totals unknown.
- `knownCostUsd` includes only reported amounts. An entirely unpriced day
  yields null. Check `unknownCosts` and `synthetic` before using any partial
  amount. `observedCostsComplete` applies only to observed records, with a
  positive record count and zero unknown costs and synthetic entries.
- `savings` stays unmeasured. Computing dollars saved or model turns avoided
  would require a comparable baseline for the same tasks.

Queue counts span retained local history independently of the usage date.
A missing queue under available state means no retained records there. Each
queue scan covers at most 10,000 matching files. Reads can overlap updates by
the running agent. Inspect `partial`, `invalid`, `unavailable`, `truncated`
and `missingReceipts` before comparing snapshots. A partial result exits 1,
invalid arguments exit 2 and a successful observation exits 0. Successful
observation can still report unresolved work.
