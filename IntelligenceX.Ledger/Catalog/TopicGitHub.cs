using System.Globalization;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Catalog;

/// <summary>Fixed GitHub.com GraphQL operations. No plan-controlled routes, command lines or GraphQL documents.</summary>
internal sealed class TopicGitHub(TopicCloseoutPlan plan, string directory) : ITopicRemote {
    private const string Issue = """
        viewer { login }
        repository(owner:$owner, name:$repo) {
          nameWithOwner
          issue(number:$number) {
            id number state stateReason updatedAt title lastEditedAt
            comments(first:100, after:$cursor) { totalCount pageInfo { hasNextPage endCursor } nodes { id updatedAt lastEditedAt } }
            timelineItems(last:1,itemTypes:[CLOSED_EVENT,REOPENED_EVENT]) {
              totalCount nodes { __typename ... on ClosedEvent { id } ... on ReopenedEvent { id } }
            }
          }
        }
        """;
    private const string Item = """
        node(id:$item) {
          ... on ProjectV2Item {
            id updatedAt isArchived project { id }
            content { ... on Issue { id } }
            fieldValueByName(name:"Status") {
              ... on ProjectV2ItemFieldSingleSelectValue {
                optionId field { ... on ProjectV2SingleSelectField { id options { id name } } }
              }
            }
          }
        }
        """;
    private const string Close = """
        mutation($issue:ID!) { closeIssue(input:{issueId:$issue, stateReason:COMPLETED}) { issue {
          id state stateReason updatedAt
          timelineItems(last:1,itemTypes:[CLOSED_EVENT,REOPENED_EVENT]) {
            totalCount nodes { __typename ... on ClosedEvent { id actor { login } } }
          }
        } } }
        """;
    private const string Done = """
        mutation($project:ID!, $item:ID!, $field:ID!, $option:String!) {
          updateProjectV2ItemFieldValue(input:{projectId:$project, itemId:$item, fieldId:$field,
            value:{singleSelectOptionId:$option}}) { projectV2Item { id } }
        }
        """;

    public Task<TopicSnapshot> InspectAsync(CancellationToken stop) {
        var repo = plan.Repo.Split('/');
        string[] fields = ["-f", "owner=" + repo[0], "-f", "repo=" + repo[1], "-F", "number=" + plan.Number.ToString(CultureInfo.InvariantCulture)];
        const string query = "query($owner:String!, $repo:String!, $number:Int!, $cursor:String";
        return InspectPagesAsync(plan, cursor => {
            string[] variables = cursor is null ? fields : [.. fields, "-f", "cursor=" + cursor];
            return plan.Board is { } board
                ? ExecuteAsync(query + ", $item:ID!) {" + Issue + Item + "}", [.. variables, "-f", "item=" + board.ItemId], stop)
                : ExecuteAsync(query + ") {" + Issue + "}", variables, stop);
        });
    }

    internal static async Task<TopicSnapshot> InspectPagesAsync(TopicCloseoutPlan plan, Func<string?, Task<JsonElement>> read) {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var revisions = new List<string>();
        TopicSnapshot? initial = null;
        int? count = null;
        string? cursor = null;
        for (var page = 0; page < 10; page++) {
            var data = await read(cursor);
            var snapshot = Parse(plan, data);
            initial ??= snapshot;
            var comments = data.GetProperty("repository").GetProperty("issue").GetProperty("comments");
            var expected = comments.GetProperty("totalCount").GetInt32();
            count ??= expected;
            if (initial != snapshot || expected != count || expected is < 0 or > 1000)
                throw new TopicHold("discussion-incomplete");
            var rows = comments.GetProperty("nodes");
            if (rows.GetArrayLength() > 100 || expected > 0 && rows.GetArrayLength() == 0)
                throw new TopicHold("discussion-incomplete");
            foreach (var comment in rows.EnumerateArray()) {
                var id = comment.GetProperty("id").GetString();
                if (string.IsNullOrEmpty(id) || !ids.Add(id) || comment.GetProperty("updatedAt").GetDateTimeOffset() == default ||
                    !comment.TryGetProperty("lastEditedAt", out _)) throw new TopicHold("discussion-incomplete");
                revisions.Add(OwnerTopics.Revision(comment));
            }
            var info = comments.GetProperty("pageInfo");
            if (!info.GetProperty("hasNextPage").GetBoolean()) {
                if (ids.Count != expected) throw new TopicHold("discussion-incomplete");
                return snapshot with { Discussion = LedgerScope.Id([snapshot.Discussion, .. revisions]) };
            }
            cursor = info.GetProperty("endCursor").GetString();
            if (ids.Count >= expected || string.IsNullOrEmpty(cursor) || !cursors.Add(cursor))
                throw new TopicHold("discussion-incomplete");
        }
        throw new TopicHold("discussion-incomplete");
    }

    private static TopicTransition Transition(JsonElement issue, bool closed, string? viewer = null) {
        var timeline = issue.GetProperty("timelineItems");
        var count = timeline.GetProperty("totalCount").GetInt32();
        var nodes = timeline.GetProperty("nodes");
        if (count == 0 && !closed && nodes.GetArrayLength() == 0) return new(0, null);
        if (count <= 0 || nodes.GetArrayLength() != 1 ||
            nodes[0].GetProperty("__typename").GetString() != (closed ? "ClosedEvent" : "ReopenedEvent") ||
            nodes[0].GetProperty("id").GetString() is not { Length: > 0 } id ||
            viewer != null && !viewer.Equals(nodes[0].GetProperty("actor").GetProperty("login").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new TopicHold("issue-history-unconfirmed");
        return new(count, id);
    }

    internal static TopicSnapshot Parse(TopicCloseoutPlan plan, JsonElement data) {
        if (!plan.Viewer.Equals(data.GetProperty("viewer").GetProperty("login").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new TopicHold("viewer-changed");
        var repo = data.GetProperty("repository");
        var issue = repo.GetProperty("issue");
        if (!plan.Repo.Equals(repo.GetProperty("nameWithOwner").GetString(), StringComparison.OrdinalIgnoreCase) ||
            issue.GetProperty("id").GetString() != plan.IssueId || issue.GetProperty("number").GetInt32() != plan.Number)
            throw new TopicHold("issue-identity-changed");
        var completed = issue.GetProperty("state").GetString() switch {
            "OPEN" => false,
            "CLOSED" when issue.GetProperty("stateReason").GetString() == "COMPLETED" => true,
            _ => throw new TopicHold("issue-other-disposition")
        };
        var done = false;
        if (plan.Board is { } expected) {
            var item = data.GetProperty("node");
            var status = item.GetProperty("fieldValueByName");
            var field = status.GetProperty("field");
            if (item.GetProperty("isArchived").GetBoolean() || item.GetProperty("id").GetString() != expected.ItemId ||
                item.GetProperty("project").GetProperty("id").GetString() != expected.ProjectId ||
                item.GetProperty("content").GetProperty("id").GetString() != plan.IssueId ||
                field.GetProperty("id").GetString() != expected.FieldId ||
                !field.GetProperty("options").EnumerateArray().Any(o => o.GetProperty("id").GetString() == expected.DoneOptionId &&
                    o.GetProperty("name").GetString() == "Done"))
                throw new TopicHold("board-identity-changed");
            var selected = status.GetProperty("optionId").GetString();
            done = selected == expected.DoneOptionId;
            if (!(done && completed) && (selected != expected.CurrentOptionId ||
                item.GetProperty("updatedAt").GetDateTimeOffset() != expected.UpdatedAtUtc)) throw new TopicHold("board-changed");
        }
        var discussion = OwnerTopics.Revision(new { title = issue.GetProperty("title"), edited = issue.GetProperty("lastEditedAt") });
        return new(completed, issue.GetProperty("updatedAt").GetDateTimeOffset(), done, discussion, Transition(issue, completed));
    }

    public async Task<TopicCloseProof?> SendAsync(string action, CancellationToken stop) {
        if (action == "issue") {
            var response = await ExecuteAsync(Close, ["-f", "issue=" + plan.IssueId], stop);
            var issue = response.GetProperty("closeIssue").GetProperty("issue");
            if (issue.GetProperty("id").GetString() != plan.IssueId || issue.GetProperty("state").GetString() != "CLOSED" ||
                issue.GetProperty("stateReason").GetString() != "COMPLETED") throw new TopicHold("unconfirmed-issue");
            return new(issue.GetProperty("updatedAt").GetDateTimeOffset(), Transition(issue, true, plan.Viewer));
        }
        else if (action == "board" && plan.Board is { } board)
            await ExecuteAsync(Done, ["-f", "project=" + board.ProjectId, "-f", "item=" + board.ItemId,
                "-f", "field=" + board.FieldId, "-f", "option=" + board.DoneOptionId], stop);
        else throw new TopicHold("invalid-operation");
        return null;
    }

    private async Task<JsonElement> ExecuteAsync(string query, string[] variables, CancellationToken stop) {
        var output = await ReporterWorkspaceCache.RunBoundedAsync("gh", directory,
            ["api", "--hostname", "github.com", "graphql", "-f", "query=" + query, .. variables], stop,
            TimeSpan.FromSeconds(45), nonInteractive: true);
        if (string.IsNullOrWhiteSpace(output)) throw new IOException("github-unconfirmed");
        using var document = JsonDocument.Parse(output);
        if (document.RootElement.TryGetProperty("errors", out _)) throw new TopicHold("github-operation-error");
        return document.RootElement.GetProperty("data").Clone();
    }
}
