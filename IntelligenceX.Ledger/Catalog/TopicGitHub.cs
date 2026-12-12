using System.Globalization;
using System.Text.Json;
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
            comments(last:1) { totalCount nodes { id updatedAt } }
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
        mutation($issue:ID!) { closeIssue(input:{issueId:$issue, stateReason:COMPLETED}) { issue { id } } }
        """;
    private const string Done = """
        mutation($project:ID!, $item:ID!, $field:ID!, $option:String!) {
          updateProjectV2ItemFieldValue(input:{projectId:$project, itemId:$item, fieldId:$field,
            value:{singleSelectOptionId:$option}}) { projectV2Item { id } }
        }
        """;

    public async Task<TopicSnapshot> InspectAsync(CancellationToken stop) {
        var repo = plan.Repo.Split('/');
        string[] fields = ["-f", "owner=" + repo[0], "-f", "repo=" + repo[1], "-F", "number=" + plan.Number.ToString(CultureInfo.InvariantCulture)];
        const string query = "query($owner:String!, $repo:String!, $number:Int!";
        var raw = plan.Board is { } board
            ? await ExecuteAsync(query + ", $item:ID!) {" + Issue + Item + "}", [.. fields, "-f", "item=" + board.ItemId], stop)
            : await ExecuteAsync(query + ") {" + Issue + "}", fields, stop);
        return Parse(plan, raw);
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
        var discussion = OwnerTopics.Revision(new {
            title = issue.GetProperty("title"), edited = issue.GetProperty("lastEditedAt"), comments = issue.GetProperty("comments")
        });
        return new(completed, issue.GetProperty("updatedAt").GetDateTimeOffset(), done, discussion);
    }

    public async Task SendAsync(string action, CancellationToken stop) {
        if (action == "issue") await ExecuteAsync(Close, ["-f", "issue=" + plan.IssueId], stop);
        else if (action == "board" && plan.Board is { } board)
            await ExecuteAsync(Done, ["-f", "project=" + board.ProjectId, "-f", "item=" + board.ItemId,
                "-f", "field=" + board.FieldId, "-f", "option=" + board.DoneOptionId], stop);
        else throw new TopicHold("invalid-operation");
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
