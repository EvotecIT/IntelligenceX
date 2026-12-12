# Verify the last deployment step of an internal Ledger topic

Use automatic completion only when deploying the exact merge is the last
authorized criterion. Keep work requiring owner acceptance, validation on
other machines, publication or cleanup open until those criteria are met.
For issues and project items use the [reviewed closeout procedure](ledger-topic-closeout.md).

Submit a checkpoint with the existing operator command
`topic-update <topic.json> --config <topic-client.json>`. Replace the example
repository, pull request and full lowercase PR head commit with reviewed values.

```json
{
  "id": "topic:sample-deployment",
  "expectedRevision": null,
  "repo": "example/project",
  "title": "Deploy the reviewed change",
  "kind": "work",
  "status": "active",
  "reason": "The release is waiting for production deployment.",
  "pullRequests": ["https://github.com/example/project/pull/42"],
  "steps": ["Review", "Deploy to production"],
  "evidence": ["Review passed on the pinned head."],
  "autoClose": {
    "headSha": "0123456789abcdef0123456789abcdef01234567",
    "environment": "production"
  }
}
```

Only active internal work with one outstanding step and one same-repository
PR qualifies. Exclude issue URLs, goals, requests, parents, next actions,
unresolved children, shared PRs and owner decisions. Use a simple environment
name of up to 48 letters, digits, dots, hyphens or underscores. The reserved
`ledger-writer` value verifies the running Ledger writer's exact embedded
commit for `EvotecIT/IntelligenceX` only. It cannot certify fleet rollout.

The writer needs topic enrollment and a healthy GitHub work catalog covering
the repository. Each refresh rotates through at most two pending topics under
the shared GitHub budget and a 45-second deadline. Each candidate costs up
to five GET requests, at most ten per refresh. The writer verifies the exact
PR, head and merge commit once. It then reads the latest deployment for that
environment and its latest status twice. Both reads must agree on the
deployment and the successful status ID and timestamp. Success must still
be within 24 hours when the writer commits. The reserved `ledger-writer`
check needs just one PR read. Missing, stale or conflicting proof keeps the
topic open.

Completion rechecks the topic revision and holds under the writer lock,
appends evidence and records the outcome in topic history. Completed topics
leave the polling set. To pause or withdraw the rule, submit a new checkpoint
with the current `expectedRevision` and omit `autoClose`. The process issues
only reads to GitHub and never starts a deployment.
