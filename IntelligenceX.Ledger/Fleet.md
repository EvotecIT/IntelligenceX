# Share project context and operate a fleet

Ledger can answer from a maintained document, an observation, or the current queue.
Start with a read. Ask someone to investigate only when the evidence is missing or conflicting.

## Get a compact answer

| MCP call | What it returns |
| --- | --- |
| `ix_ledger.brief(repo="example/widget", query="build", machine="builder", pr=42)` | Repository activity, coverage, matching excerpts, optional machine and PR facts |
| `ix_ask.brief(project="example/widget", task="build")` | Visible requests, capacity and a shared update selected by key. Omit the key for a page of updates |
| `ix_ask.coordination_status(project="example/widget")` | Counts, slots, current questions, blockers and next steps |
| `ix_ask.request_status(requestId="build-42")` | Execution, delivery, acceptance and cleanup for one request |

Pass the returned `revision` as `since` to the same briefing with the same selectors.
Replace the sections returned in the response. Keep the others. A response containing
`{"unchanged":true}` lets the caller keep its previous revision. A cursor only compares
the visible projection. Check truncation and coverage before drawing conclusions.
Use `full=true` on `coordination_status` for its previous response shape. The HTTP summary
and the typed client still expose full details. Refresh facts before making changes.
Local queue results during an outage can only describe work the local store knows.

## Follow an assignment through delivery

Read the execution state, result receipt and retirement on the same request. A helper can
finish and release its workspace while its answer is still in a native queue. Leave an
uncertain send alone. The destination agent can confirm a queued or steered Codex result
when the exact input appears in the destination thread. Earlier untagged results still
need their original requester to check the answer.

The Claude prompt hook adds a receipt tag. Its Stop hook looks for the attachment
followed by an assistant response in that session. Cancelling the prompt can leave
an attachment without a response. While a background job shares its chat's inbox,
return follow-ups in the job answer. The host cannot distinguish a self-addressed
request from the job and one from the chat.

For capability-based requests, inspect the blocker for each group of eligible hosts.
A positive provider count with a shorter list means the compact response omitted names.
Use the fleet dashboard to check the routes. A provider change still requires approval.

An unsent, unexpired CI wake follows a verified rerun even on the same commit.
Its deadline stays fixed. Check `wake_status` and register a new wake for a later
rerun if the previous one was already claimed or expired.

## Move a catalog between machines

Keep the enrollment file private. The following example selects a single file at a local Git ref.

```json
{
  "projects": [{
    "id": "widget",
    "name": "Widget",
    "repository": "example/widget",
    "directory": "/srv/src/widget",
    "ref": "origin/main",
    "sources": [
      { "id": "guide", "title": "Build guide", "relativePath": "docs/build.md" }
    ]
  }]
}
```

With PowerShell 7.5 or later, fetch the reviewed refs and export to a **new directory**.
Use a full commit for a fixed snapshot. The exporter reads committed Git blobs, omits
local paths and generates GitHub links. Check the repository identity and the selected files
before sharing. Only enroll documents suitable for every holder of the read credential.

```powershell
./Build/Export-LedgerKnowledge.ps1 -EnrollmentPath /private/enroll.json -DestinationDirectory /private/catalog-42
dotnet IntelligenceX.Ledger.dll catalog-check --catalog /private/catalog-42/project-catalog.json
```

Require exit code zero. Copy the complete successful bundle privately, check it again on
the writer, then point `projectCatalogPath` at the catalog. For refreshes at the same path,
copy the new content-addressed documents into `knowledge/` first and replace the JSON file
atomically. Keep the previous bundle for recovery. Refresh after relevant merges. Explicit
responsibilities, dependencies, coverage and work labels can be supplied in the enrollment file.
A document refresh does not establish a new observation time for those facts.

The reader accepts existing absolute paths or `knowledge/<sha256>.md` with a matching
`sha256` field. A missing, linked or altered file produces a coverage warning.
Use the exact catalog ID or an owner/repository that identifies one enrollment. If several
components share a repository, the writer returns HTTP 409 with `ambiguous-project`.
The brief marks its knowledge section `ambiguous` and keeps the activity. Call
`project_context` without arguments to discover IDs, then pass the exact ID to
`project_context` or `knowledge_search`. Coordination grants and work can
use a different ID for the same repository. Catalog lookup does not change those mappings.
Directory freshness is independent of document integrity.

## Record work and reuse answers

A project update is a shared observation. Everyone with the corresponding configured project
access can see it. Use a separate principal per trust boundary. Multiple tools using the same
credential share ownership. Never put tokens, transcripts, private user messages or approvals
in a note. Keep durable rules in versioned documentation. A note cannot authorize a command.

Call `ix_ask.project_update` with `apply=true` and an `update` object like this one.
Choose an expiry in the next 90 days. Replace the illustrative timestamp before use.

```json
{
  "project": "example/widget",
  "key": "linux-build",
  "kind": "task",
  "text": "The release build passed. The package check is pending.",
  "evidence": "https://github.com/example/widget/actions/runs/42",
  "expectedRevision": 0,
  "expiresAtUtc": "2030-01-02T12:00:00Z",
  "nextAction": "Read the package check",
  "blockedBy": "package-check"
}
```

- Use `task`, `decision`, `finding` or `answer`. An answer includes the exact `question`.
  Pin revision-specific evidence to a full lowercase Git `commit`.
- Read `project_changes(project, key)` before replacing a note. Send the complete replacement
  with its last revision. Only the original principal or an operator may replace or withdraw it.
  Retry an uncertain write unchanged. Resolve a revision conflict by rereading the key.
- Set `withdraw=true` to invalidate an answer. The current record replaces the previous
  one. The feed consolidates changes by key. It is unsuitable as an audit log.
- `ix_ask.question(project, question, commit)` checks for one current exact answer.
  A conflict returns the alternatives. On a miss the default is to return without starting work.
  After checking maintained evidence, an authorized caller may supply `delegate=true`, a stable
  request ID, branch, commit and either `capability` or `machine` for a quick ask.
  Normal routing, permissions and costs apply.
  Share the resulting verified answer explicitly if appropriate.

For ongoing work, read `project_changes` with a stable `consumer` per project and reader.
Process withdrawals and check expiration. Page using `after=next` while `more` is true.
Call `project_ack` with the last processed unfiltered `next` and `apply=true`.
A new reader starts at zero. Resync after a long absence or a restore.

Use `project_watch` with the project, last processed `after`, optional key, `timeoutMinutes`
and `apply=true`. The current session receives one notice on a matching update or timeout.
Both client and host need project access. Reuse the same arguments on retry. Inspect or cancel
with `wake_status` or `wake_cancel`. Read the new data before rearming. If the cursor is
unchanged after delivery or cancellation, increment `cycle` by one, starting from zero.
Use zero again when the cursor advances. Never rearm an uncertain delivery.
The writer keeps the last cycle number and settlement flag under a hashed subscription
and cursor ID after the wake expires. Only the next cycle can be registered then.
A late retry of an expired cycle is rejected.
Keep the returned wake ID with the project, key and cursor in your session. Match it to
the notice before reading changes. The notice omits those filters and all contributor text.
After a send, only the claiming host can confirm pickup, even if its project access changes.

Each project allows 2,048 active keys and 8,192 retained keys. Inactive records become
eligible for cleanup after 91 days. Reuse stable keys. Consumer positions expire after
90 days of inactivity, with at most 2,048 per principal and project.

## Add a machine and inspect the fleet

1. Choose a unique ID and [enroll the machine](../InternalDocs/ledger-agent-setup.md).
   Pass `--project` for each explicit grant. New machines no longer copy grants from other hosts.
   Review global policy projects and allowed repository owners separately.
2. Run `fleet-profile --config /private/agent.json` with the Ledger executable on the machine.
   Review the disabled capacity proposal. Set slots, capabilities, memory and permitted providers
   through the existing operator policy, then enable the machine. A profile grants no access.
   Configure its reporter separately. The service supports a single machine through 128 policy
   entries, with up to 512 principals and a 1 MiB coordination configuration.
3. Inspect `ix_ask.fleet_dashboard(project="example/widget")` or run the command below.
   Check the reported build ID against the local profile, provider readiness and live load.
   During maintenance disable new admissions for that machine, let existing grants and cleanup
   finish, update with the installer and recheck health before enabling it again.

```text
dotnet IntelligenceX.Ledger.dll fleet-dashboard --config /private/sessions-client.json --project example/widget
```

The scheduler respects explicit host and provider choices. Among compatible options it prefers
existing eligible workers, available machines and lower utilization. Builds, benchmarks and
resource-heavy requests wait under pressure, even for the first job. Hosts without probe data
use capacity policy during bootstrap. A silent reporter or stale sample holds heavy work.
Running grants continue to renew. A quiet queue alone does not establish that a machine is idle.

Operators can see all configured machines. Project clients see machine details only
where all configured host credentials cover that project. The dashboard combines
that capacity with retained requests visible to the caller.
It shows the 95th percentile of observed admission waits and the oldest current wait.
Only successful requests with positive worker usage count toward tokens per measured completion.
Input excludes cache reads. Output and wake counters can overlap. Answer lookups and peak
heartbeat gaps start at writer startup. Missing observations remain unknown. Compare the same
scope and coverage over time before attributing a change to an optimization.

## Recover with one writer

Use one active writer. Stop it, disable automatic restarts and use the native stopped
`backup` command. Replicate the verified bundle privately. Restore to a new directory and
verify the data, credentials, endpoints, pending deliveries and grants before resuming.
The restored coordination policy starts paused. Never resubmit an uncertain external action.

Before downgrading to a writer without project watches, pause new registrations at the
clients. Let pending watches finish or cancel each unstarted watch with `wake_cancel`.
Reconcile uncertain deliveries first. On a stopped backup, inspect the pending IDs with
`SELECT json_extract(json, '$.pendingProjectWatches') FROM coordination_state WHERE id=1`
in the coordination database. Continue only when this returns NULL. Older writers reject
the projection while this field is present. If necessary restart the watch-aware version
to finish reconciliation. Never remove the field by hand.

If the original host is lost during a send, keep the compatible writer running. Preserve
its backup and the wake ID and check the destination session for a matching pickup.
Recover the original host identity only after fencing the lost host. A different host
cannot confirm the attempt. If recovery is impossible, defer the downgrade until the
marker clears through retention. Expiry is no proof of delivery. Do not retry the
external action or restore an old snapshot over newer writes to unblock a downgrade.

During restore the destination
writer checks pending subscriptions against its configured principals before delivery.

An optional `writerFence` in service settings provides an additional startup check during
**supervised** transfer. Use it only with a single shared file whose storage enforces coherent
exclusive opens across every participating host. Test the storage first. Give each writer a
different `id` and set `permitPath` to the absolute path of the same pre-created private file.
For the initial owner write `writer-a 1` in UTF-8 without a BOM, followed by a newline.
The service holds the file open exclusively while running.

```text
dotnet IntelligenceX.Ledger.dll writer-transfer --config /private/service.json --to writer-b --epoch 1
```

Record the current and proposed owner and epoch in the private recovery log before
transfer. Preview with the stopped owner's configuration. Add `--apply` after fencing the old service
and verifying the target restore. Start the new owner with its own configuration. Confirm
health from clients and verify that the previous owner cannot start. A transfer increments
the epoch. Use the current owner and epoch for any later transfer. A missing permit, stale
epoch or unreachable share must stop the procedure. Never use synchronized file copies
or automatic promotion on network timeout. The file cannot establish backup freshness
or guarantee exclusion after storage loses a lock. Keep independent operator fencing in place.

If a transfer leaves a malformed permit, keep every writer stopped and independently
fenced. Disable restarts and verify exclusive storage access. Preserve the damaged file,
reconcile the databases and transfer log, and choose one verified owner. With all
writers still stopped, provision the private permit again using the initial format and
an epoch greater than every recorded or attempted epoch. If the highest epoch or the
owner is uncertain, stop recovery. Verify the permit with a transfer preview from the
chosen owner, start only that writer and check health before restoring its supervisor.

## Diagnose a retained request

Run `IntelligenceX.Ledger doctor --config <coordination-client> --project example/widget`
or call `ledger_doctor` on the coordination MCP server. Append `--request <id>` to
select one record. For longer lists pass `diagnosis.nextOrder` as `--after <order>`.
The read follows the dashboard's caller and project scope. It includes the last
build reported by each component, provider blockers, catalog coverage, scratch
totals and separate actions for delivery and retirement. A missing build is
unknown. Check the observation time and current heartbeat before interpreting it.
Use the owning host's `cleanup list` and `cleanup status --id <ticket>` to see
individual reasons. Review Git checkouts, active work and incomplete ownership
evidence before removing anything.

A queued input or hook attachment still needs native pickup evidence. If an old
attempt cannot be confirmed, verify its exact destination and result first.
For a machine-enrolled ask, the destination confirms delivery and Ledger records
consumption. Reading the result alone leaves it pending. Only an enrolled worker
matching the original requester can record consumption directly. If consumption
cannot be established and the helper has already retired, an operator may use
`LedgerReadClient.CloseUnverifiedAsync` with the request ID, generation, result
reference, attempt ID and an opaque review reference. The operation records
`closed-unverified` and fences further sends. It leaves consumption and acceptance
unset. Normal retention still applies, including dependency and goal holds.
A later acknowledgment cannot replace this final disposition. Wait until the
writer upgrade is stable before closing attempts. Once a result is closed,
keep older writers offline for that store. They cannot enforce this restriction
and can accept a late worker acknowledgment. Use a compatible writer for
recovery. If both records exist, the doctor reports `disposition-conflict`
and automatic retention keeps the evidence for review. The diagnostic read never invokes this operation.

### Understand the recovery inventory

`ledger_doctor` and the doctor CLI include `projectRecovery` across all pages visible
to the caller. `recentUncertain` counts attempted sends in the last day. Operators also
see `operatorRecovery` across their allowed projects. Wake counts cover the calling
principal across projects. Queued Claude wakes are a subset of unconfirmed wakes.
The `retirements` breakdown counts every open obligation. `waiting` includes the
workspace reviews and pending helper inputs already counted in the parent summary,
plus checkpoint changes, unavailable workspaces, blocked removals and other holds.
The difference between open and waiting counts is work without a recorded hold.
A missing breakdown means the writer does not report it.

A session start can now recover the original hook receipt if a Stop was missed.
Only the matching transcript and turn can confirm pickup.

On each destination host run `review-result inventory --config <agent.json>`.
This reads eligible receiving feeds, including the local writer when present.
It compares local results against visible live and archived shared requests.
A missing or hidden match does not establish that work was lost. A conflict or
unavailable writer needs individual review. Paused and otherwise ineligible work
can remain in retained history outside these feeds. The command never imports
active requests, delivers a message, or accepts a result. A `manual-preview` or
`manual-preview-local` finding can use the corresponding pickup command without
`--apply`. The original requester must check the answer because a legacy notice
cannot prove the delivery attempt. Keep unconfirmed attempts without matching
evidence for review without resending them. The ordinary exporter
transfers finished archives and continues through matching timestamps.

When problem filing is enabled, the writer keeps up to 16 reporting revisions per
problem separately from its issue record. Delayed reports predating closure and
automatic repeats on a previously observed build with a different known closing
revision stay on the original issue. Reports on the closing revision indicate a
possible regression. A closing commit alone cannot establish deployment. Manual
reports and incomplete evidence remain eligible for follow-up.

### Review a historical result

On the receiving host, run
`review-result pickup --config <agent.json> --request <id>` for the central writer.
Use `pickup-local` instead for a request owned by the machine's loopback
writer. It uses the local host identity and never falls back to central service.
The command reads the stored artifact and the destination thread's native user
inputs. Recorded Codex queue evidence qualifies, as do interrupted or unconfirmed
deliveries with an exact pickup tag. Applying a proven ask receipt accepts and
consumes the result. The command
requires a unique exact notice in a completed turn starting in the send second
or later. A receipt also requires the current attempt tag and a matching entry
in the receiving agent's delivery feed at preview and apply. A tag identifies
the notice but cannot distinguish a pasted copy. Leave it pending if in doubt.
For a first-generation, first-attempt legacy queue notice in a later second, the
command shows a possible turn for the original requester to check. It issues
no digest and refuses to apply an untagged match. It never resends input.
Check the destination, attempt, result reference and turn in the preview.
Repeat the command with `--apply <digest>` to check the evidence again and
record the receipt. For an ask this also records consumption.

If delivery cannot be confirmed and an authorized operator has reviewed a
retired ask under a paused goal, use
`review-result close-paused --config <operator-client.json> --request <id> --review <reference>`.
Check the result, destination and goal revision before repeating with
`--apply <digest>`. This records a negative disposition and keeps the pause,
retention controls and original attempt intact. The result continues to block
Codex chat archiving while paused or stopped. Use it for old direct sends.
Native queue, steer and hook handoffs or interrupted sends stay open for late
pickup. Stopped goals, dependencies and open questions still block closure.
A writer that lacks the
`close-paused-unverified` capability cannot perform the operation.
Use a private review identifier without message text or credentials.

## Inspect scratch before disposal

Run `cleanup inspect --id <ticket>` on the allocating machine. It reads the
marker and lists relative paths for links and Git metadata without running Git.
An internal link points directly into the same allocation through ordinary
directories. Inventory counts the target once. Outside, chained, dangling and
parent-relative links stay unverified. A requested deletion unlinks entries
without deleting through them.

The report distinguishes checkout layouts, shallow or shared copies, Git
pointers and incomplete object stores. An external pointer is never probed.
These are clues for review. A shallow repository may contain local changes,
and an incomplete store may be the only copy of a commit. Check the owner,
published history and active use separately. If `truncated` is true, the
entry or finding limit stopped the scan. Explicit deletion can remove every
file in the ticket, including unpublished Git content.

For .NET builds run `cleanup build-env --id <ticket>` from the allocating
session. Add the returned JSON key/value pairs to the build child's environment
only. This creates a private temporary directory and disables compiler sharing,
MSBuild node reuse and the CLI build server for cooperative builds. For example,
in Python with the Ledger executable on PATH and an allocated ticket ID:

```python
import json, os, subprocess

settings = json.loads(subprocess.check_output(
    ["IntelligenceX.Ledger", "cleanup", "build-env", "--id", ticket]))
subprocess.run(["dotnet", "build", "--disable-build-servers"],
               env={**os.environ, **settings}, check=True)
```

Wait for child processes to exit before requesting deletion. Other tools can
still recreate temporary paths. Preserve both paths if this happens.

## Inspect GitHub Actions

History is off by default. In the writer settings, use
`"actionsHistoryRepositories": ["example/project"]` to share a repository's
workflow, job and step details with **every holder of the Ledger read token**.
The writer uses its GitHub credentials. Only include repositories that all
readers may inspect. An unlisted repository returns `history-not-enabled`.
Existing job lookups retain runner evidence without the additional timing
details. Remove the setting before rolling back to a writer that rejects it.

Use `actions_runs` on the read MCP server with a repository and optional workflow
ID, branch, head SHA, event or status. Use `status=completed` for finished runs.
Pass a run ID and attempt to `actions_run` for job IDs and steps. The first page
defaults to the latest attempt. Pass the returned attempt and `nextPage` on each
subsequent read to stay on the same rerun. `actions_job` inspects one job and
retains its runner evidence. A filtered search reaching GitHub's 1,000-result
limit reports `truncated`. Narrow the query or page through unfiltered runs
for older history.

`actions_timing` ranks the longest queues, jobs and steps on a page. Queue time
runs from job creation to start. Execution runs from start to completion.
Parallel jobs overlap, so the sum of job seconds can exceed elapsed time.
Null durations, omitted steps and partial coverage remain explicit. Access or
timeout failures leave measurements unknown.
