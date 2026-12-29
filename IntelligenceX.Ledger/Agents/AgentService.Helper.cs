using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;

namespace IntelligenceX.Ledger.Agents;

internal sealed partial class AgentService {
    private const int MaximumResultBytes = 8192;

    /// <summary>The final answer shape asked of every helper turn: a result, or one question for the requester.</summary>
    private const string GitHubAuthBlocked = ExecutionReceipt.GitHubAuthBlocked;

    internal static readonly JsonObject HelperOutputSchema = new() {
        ["type"] = "object",
        ["properties"] = new JsonObject {
            ["outcome"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("result", "question", GitHubAuthBlocked) },
            ["text"] = new JsonObject { ["type"] = "string" }
        },
        ["required"] = new JsonArray("outcome", "text"),
        ["additionalProperties"] = false
    };

    /// <summary>The final answer of a review ask: the same result-or-question shape, plus a structured verdict with
    /// findings and the checks that were run. A check counts by its final attempt.</summary>
    internal static readonly JsonObject ReviewOutputSchema = new() {
        ["type"] = "object",
        ["properties"] = new JsonObject {
            ["outcome"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("result", "question") },
            ["text"] = new JsonObject { ["type"] = "string" },
            ["review"] = new JsonObject {
                ["type"] = "object",
                ["properties"] = new JsonObject {
                    ["verdict"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("approve", "needs-attention") },
                    ["summary"] = new JsonObject { ["type"] = "string" },
                    ["findings"] = new JsonObject {
                        ["type"] = "array",
                        ["items"] = new JsonObject {
                            ["type"] = "object",
                            ["properties"] = new JsonObject {
                                ["severity"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("critical", "high", "medium", "low") },
                                ["title"] = new JsonObject { ["type"] = "string" },
                                ["file"] = new JsonObject { ["type"] = "string" },
                                ["line"] = new JsonObject { ["type"] = "integer" },
                                ["detail"] = new JsonObject { ["type"] = "string" },
                                ["recommendation"] = new JsonObject { ["type"] = "string" }
                            },
                            ["required"] = new JsonArray("severity", "title", "file", "line", "detail", "recommendation"),
                            ["additionalProperties"] = false
                        }
                    },
                    ["validation"] = new JsonObject {
                        ["type"] = "array",
                        ["items"] = new JsonObject {
                            ["type"] = "object",
                            ["properties"] = new JsonObject {
                                ["check"] = new JsonObject { ["type"] = "string" },
                                ["command"] = new JsonObject { ["type"] = "string" },
                                ["result"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("pass", "fail", "skipped") },
                                ["final"] = new JsonObject { ["type"] = "boolean" },
                                ["notes"] = new JsonObject { ["type"] = "string" }
                            },
                            ["required"] = new JsonArray("check", "command", "result", "final", "notes"),
                            ["additionalProperties"] = false
                        }
                    }
                },
                ["required"] = new JsonArray("verdict", "summary", "findings", "validation"),
                ["additionalProperties"] = false
            }
        },
        ["required"] = new JsonArray("outcome", "text", "review"),
        ["additionalProperties"] = false
    };

    /// <summary>The final answer of a visual review: a design verdict, the surfaces and platforms checked, and findings
    /// that can point at an image by its file name.</summary>
    internal static readonly JsonObject VisualReviewOutputSchema = new() {
        ["type"] = "object",
        ["properties"] = new JsonObject {
            ["outcome"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("result", "question") },
            ["text"] = new JsonObject { ["type"] = "string" },
            ["review"] = new JsonObject {
                ["type"] = "object",
                ["properties"] = new JsonObject {
                    ["verdict"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("approve", "changes", "blocked") },
                    ["summary"] = new JsonObject { ["type"] = "string" },
                    ["instanceReviewed"] = new JsonObject { ["type"] = "boolean" },
                    ["checked"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                    ["findings"] = new JsonObject {
                        ["type"] = "array",
                        ["items"] = new JsonObject {
                            ["type"] = "object",
                            ["properties"] = new JsonObject {
                                ["severity"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("high", "medium", "low") },
                                ["area"] = new JsonObject { ["type"] = "string" },
                                ["issue"] = new JsonObject { ["type"] = "string" },
                                ["suggestion"] = new JsonObject { ["type"] = "string" },
                                ["image"] = new JsonObject { ["type"] = "string" }
                            },
                            ["required"] = new JsonArray("severity", "area", "issue", "suggestion", "image"),
                            ["additionalProperties"] = false
                        }
                    }
                },
                ["required"] = new JsonArray("verdict", "summary", "instanceReviewed", "checked", "findings"),
                ["additionalProperties"] = false
            }
        },
        ["required"] = new JsonArray("outcome", "text", "review"),
        ["additionalProperties"] = false
    };

    internal static bool GitHubRejectedCredentials(string output) =>
        output.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase) &&
        (output.Contains("Bad credentials", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Requires authentication", StringComparison.OrdinalIgnoreCase));

    private static bool IsReview(CoordinationWork work) => work.Request.Helper?.Output == "review";
    private static bool IsVisualReview(CoordinationWork work) => work.Request.Helper?.Output == "visual-review";
    private static JsonObject OutputSchema(CoordinationWork work) =>
        IsReview(work) ? ReviewOutputSchema : IsVisualReview(work) ? VisualReviewOutputSchema : HelperOutputSchema;

    /// <summary>Where the asker's images (and those of the earlier round) are put for the helper, and where the helper puts
    /// images it wants to return, relative to its working directory.</summary>
    internal const string ImagesIn = ".ledger/in", ImagesOut = ".ledger/out";
    private string? Model(CoordinationWork work) => LocalModels.Resolve("codex", work.Request.Helper?.Model ?? _policy.CodexModel);
    private string? Effort(CoordinationWork work) => work.Request.Helper?.Effort ?? _policy.CodexEffort;

    /// <summary>Branch and commit as the helper should read them. An ask about another repository may leave either
    /// open (<c>HEAD</c>, all-zero commit): then the helper uses the default branch, or the latest of the branch.</summary>
    internal static string Where(WorkCheckpoint checkpoint) {
        var branch = checkpoint.Branch == "HEAD" ? "its default branch" : "branch " + checkpoint.Branch;
        return checkpoint.Commit.All(c => c == '0') ? branch + ", latest commit" : branch + ", commit " + checkpoint.Commit;
    }

    internal static string HelperPrompt(CoordinationWork work, string workspace, WatchedReviewGitSource? watchedSource = null) {
        var r = work.Request;
        var from = r.ReturnTo is { } back ? back.Provider + " session " + back.SessionId + " on " + back.MachineId : "another session";
        var prompt = new StringBuilder();
        if (r.Helper is { ContinuesRequestId: { } earlier, ForkSessionId: not null })
            prompt.Append("This continues your earlier work on ask ").Append(earlier).AppendLine(", which is the conversation above. " +
                "This run has its own working directory, separate from the earlier one.").AppendLine();
        prompt.Append("You are a helper for ").Append(from).AppendLine(", working through the IntelligenceX Ledger.")
            .AppendLine().AppendLine("Task:").AppendLine(r.TaskBrief ?? "(no task text)").AppendLine()
            .Append("The work is in the ").Append(r.Checkpoint.Project).Append(" repository (").Append(Where(r.Checkpoint)).AppendLine(").");
        if (WatchedReviewSource.BaseCommit(r) is null)
            prompt.Append("Your working directory ").Append(workspace).AppendLine(" is temporary. For a question or visual check, " +
                "use the supplied evidence first. Only create a checkout when source is required. Fetch the requested revision into " +
                "a dedicated subfolder, limiting history to what the task needs. Keep build outputs and temporary files in owned Ledger scratch. " +
                "For a foreground-only build whose children all finish before exit, use Ledger cleanup run --foreground to retire its temporary files.");
        else if (watchedSource is not null)
            prompt.Append("The verified read-only Git source is ").AppendLine(watchedSource.Directory)
                .Append("Use git -C with this bare repository and diff ").Append(watchedSource.MergeBase).Append(' ').Append(r.Checkpoint.Commit)
                .AppendLine(". Use git show with the same head for surrounding source. Report the checks you could perform in read-only mode.");
        else
            prompt.AppendLine("The host could not prepare both exact Git revisions. Report needs-attention with the missing source as the blocker.");
        if (IsReview(work) && WatchedReviewSource.BaseCommit(r) is null)
            prompt.Append("Review exactly commit ").Append(r.Checkpoint.Commit).AppendLine(": check it out by that SHA (not the branch, " +
                "which may have moved) and confirm HEAD is that commit before you start. If it can't be fetched or HEAD differs, give " +
                "review.verdict \"needs-attention\" with a finding that says so, and don't review anything else.");
        if (!IsReview(work) && !IsVisualReview(work)) {
            prompt.AppendLine("Push work only when the task authorizes publication. If publishing requires authenticated GitHub access, " +
                "check it in this session before the first write with gh auth status --active --hostname github.com. A successful account " +
                "check alone does not establish repository write access or override branch rules.");
            prompt.AppendLine("If the authorized push or PR operation is blocked by a confirmed GitHub authentication error, use outcome " +
                "github-auth-blocked. In text, name the failed operation and error, and give the branch, exact commit and local path " +
                "for any unpublished work. Keep that checkout for recovery. Do not retry an uncertain write, switch accounts, or ask for tokens. " +
                "Report permission, network and CI failures separately.");
        }
        var inbound = Path.Combine(workspace, ImagesIn);
        if (Directory.Exists(inbound) && Directory.GetFiles(inbound) is { Length: > 0 } pictures) {
            prompt.AppendLine().AppendLine("Images sent with this task are in " + inbound + ". Look at each of them before you start:");
            foreach (var picture in pictures.Order(StringComparer.Ordinal)) prompt.Append("- ").AppendLine(picture);
        }
        // An image that could not be fetched is named, so the helper never judges as if it had seen it.
        var present = Directory.Exists(inbound) ? Directory.GetFiles(inbound).Select(Path.GetFileName).OfType<string>().ToArray() : [];
        var missing = (r.Helper?.Images ?? []).Concat(CoordinationImage.References(r.Helper?.PreviousResult)).Distinct(StringComparer.Ordinal)
            .Where(id => !present.Any(name => name.Contains(id, StringComparison.Ordinal))).ToArray();
        if (missing.Length > 0)
            prompt.AppendLine().AppendLine("These images were sent but could not be fetched, so you have not seen them: " +
                string.Join(", ", missing.Select(id => CoordinationImage.ReferencePrefix + id)) + ". Say so in your answer" +
                (IsVisualReview(work) ? "; if you can't judge the design without them, give review.verdict \"blocked\"." : "."));
        if (r.Helper?.PreviousResult is { } previous)
            prompt.AppendLine().Append("This follows ask ").Append(r.Helper.ContinuesRequestId).AppendLine(". Its result was:")
                .AppendLine(previous).AppendLine("Images that result names (ledger-image:<id>) are in " + inbound + " under the same id.");
        prompt.AppendLine().AppendLine("To return images (screenshots you took, marked-up frames), save them as PNG, JPEG, WebP or GIF in " +
            Path.Combine(workspace, ImagesOut) + ", at most " + CoordinationImage.MaximumPerMessage + " files of up to 8 MB. They are " +
            "sent with your result; mention them by file name.");
        if (IsVisualReview(work))
            prompt.AppendLine().AppendLine("This is a visual review: judge the design and user experience, not the code.")
                .AppendLine("Look at every image sent. Where the task says how to reach the running product (a URL, a command to start " +
                    "it, an installed app), use it on this machine and capture your own screenshots of what you check into the output " +
                    "folder; set review.instanceReviewed to true only if you actually used the running product. Judge layout, spacing, " +
                    "alignment, typography, colour and contrast, light and dark themes, legibility at the target sizes, states (empty, " +
                    "loading, error, hover, focus), consistency with the rest of the product, and anything that looks broken or unfinished.")
                .AppendLine("Do not modify, commit, push or delete anything in the repository.")
                .AppendLine("review.verdict is \"approve\" when it is ready to ship as it is, \"changes\" with concrete findings when it " +
                    "is not, and \"blocked\" when you could not judge it (images missing, product unreachable); say why in review.summary. " +
                    "review.checked lists the surfaces, states, themes and platforms you looked at. Each finding names the area, what is " +
                    "wrong, a specific suggestion, and in image the file name it shows (empty when none). text is a short summary for " +
                    "the requester. For a question, fill review with \"blocked\" and empty lists; it is ignored.");
        if (IsVisualReview(work) && r.Helper?.PullRequest is { } pullRequest)
            prompt.AppendLine("Your summary, findings and output images are posted on pull request " + pullRequest + " as an ordinary " +
                "review comment. Write them as plain review notes about the product: no mention of agents, AI, the Ledger, yourself or this " +
                "working directory, and nothing private (paths, tokens, customer data).");
        if (IsReview(work))
            prompt.AppendLine().AppendLine("This is a review. Review the changes on that branch at that commit against the base the task names " +
                    "(the repository's default branch if it names none). Use the repository's own conventions and AGENTS.md. Be adversarial: look " +
                    "for correctness bugs, regressions, missing tests, unsafe changes and anything that should block a merge. Run the validation " +
                    "that matters for these changes (build, tests, analyzers) where practical and record each command in review.validation.")
                .AppendLine("Give every attempt of a check the same check name. If an attempt failed for a setup reason and you corrected and " +
                    "reran it, mark the earlier attempt final: false and the rerun final: true. A final fail blocks the merge.")
                .AppendLine("Do not modify, commit, push or delete anything in the repository, and do not merge.")
                .AppendLine("Set review.verdict to \"approve\" only if nothing should block the merge; otherwise \"needs-attention\" with " +
                    "concrete findings. text is a one-paragraph summary for the requester. For a question, fill review with " +
                    "\"needs-attention\" and empty lists; it is ignored.");
        prompt.AppendLine().AppendLine(Closeout);
        return prompt.AppendLine().AppendLine("Finish with the JSON final answer the output schema asks for:")
            .AppendLine("- outcome \"result\": text is your answer for the requester (keep it under about 6000 characters).")
            .AppendLine("- outcome \"question\": text is one clear question only the requester can answer. The answer arrives in this conversation and you continue.")
            .ToString();
    }

    /// <summary>Turns a review answer into the published result: the verdict as JSON with pass worked out the way the merge
    /// gate always did (approve, no critical or high finding, no check whose final attempt failed). When the whole would pass
    /// the Ledger's 8 KB, superseded check attempts and then the lowest-severity findings are dropped and truncated is set.
    /// Null when the answer has no review.</summary>
    internal static string? ReviewResult(string? finalText, string threadId, string source = "Codex thread") {
        if (string.IsNullOrWhiteSpace(finalText)) return null;
        JsonObject review;
        try {
            if (JsonNode.Parse(finalText) is not JsonObject root || root["review"] is not JsonObject found) return null;
            review = (JsonObject)found.DeepClone();
        } catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
        var verdict = Str(review["verdict"]);
        var findings = review["findings"] as JsonArray ?? [];
        var checks = review["validation"] as JsonArray ?? [];
        // Attempts of one check share its name (compared without case); a check without a name is keyed by its exact command,
        // then its position, and the three kinds never share a key. Each check counts by its last attempt marked final, or by
        // its last attempt when none is, so a check whose only attempt failed still fails.
        var attempts = new Dictionary<string, (string Label, JsonNode? Final, JsonNode Last)>(StringComparer.Ordinal);
        for (var i = 0; i < checks.Count; i++) {
            if (checks[i] is not JsonObject check) continue;
            var (key, label) = Str(check["check"])?.Trim() is { Length: > 0 } named ? ("check:" + named.ToLowerInvariant(), named)
                : Str(check["command"])?.Trim() is { Length: > 0 } command ? ("command:" + command, command) : ("index:" + i, "#" + i);
            var superseded = check["final"] is JsonValue final && final.TryGetValue<bool>(out var isFinal) && !isFinal;
            var known = attempts.TryGetValue(key, out var seen) ? seen : (label, null, check);
            attempts[key] = (known.Label, superseded ? known.Final : check, check);
        }
        var failed = attempts.Values.Where(a => Str((a.Final ?? a.Last)["result"]) == "fail")
            .Select(a => (JsonNode?)JsonValue.Create(a.Label)).ToArray();
        var blocking = findings.Any(f => Str(f?["severity"]) is "critical" or "high");
        var result = new JsonObject {
            ["pass"] = verdict == "approve" && !blocking && failed.Length == 0,
            ["verdict"] = verdict,
            ["failedChecks"] = new JsonArray(failed),
            ["summary"] = review["summary"]?.DeepClone(),
            ["findings"] = findings.DeepClone(),
            ["validation"] = checks.DeepClone()
        };
        bool Fits() => Encoding.UTF8.GetByteCount(result.ToJsonString()) <= MaximumResultBytes;
        if (Fits()) return result.ToJsonString();
        result["truncated"] = "The full review is in " + source + " " + threadId + ".";
        var kept = (JsonArray)result["validation"]!;
        // Superseded attempts go first, then long text is shortened, then the least severe findings are dropped.
        while (!Fits() && kept.FirstOrDefault(c => c?["final"] is JsonValue v && v.TryGetValue<bool>(out var f) && !f) is { } superseded)
            kept.Remove(superseded);
        if (!Fits()) {
            Clip(result, "summary", 2000);
            foreach (var check in kept.OfType<JsonObject>()) { Clip(check, "notes", 300); Clip(check, "command", 200); Clip(check, "check", 120); }
            foreach (var finding in ((JsonArray)result["findings"]!).OfType<JsonObject>()) {
                Clip(finding, "detail", 600); Clip(finding, "recommendation", 300); Clip(finding, "title", 160); Clip(finding, "file", 200);
            }
        }
        var order = new[] { "low", "medium", "high", "critical" };
        var list = (JsonArray)result["findings"]!;
        while (!Fits() && list.Count > 0) list.Remove(list.OrderBy(f => Array.IndexOf(order, Str(f?["severity"]) ?? "low")).First());
        return Fits() ? result.ToJsonString() : CompactReview(result, threadId, source);
    }

    private static void Clip(JsonObject node, string name, int length) {
        if (Str(node[name]) is { } text && text.Length > length) node[name] = text[..length] + "...";
    }

    /// <summary>The smallest review result: the decision, the failed checks and a shortened summary, still valid JSON and
    /// within the byte limit as serialized (escaped non-ASCII text takes up to six bytes a character).</summary>
    private static string CompactReview(JsonObject result, string threadId, string source = "Codex thread") {
        var summary = Str(result["summary"]) ?? "";
        var failed = ((JsonArray)result["failedChecks"]!).Select(Str).OfType<string>().ToArray();
        for (int length = 1000, checks = 10; ; length /= 2, checks /= 2) {
            var json = new JsonObject {
                ["pass"] = result["pass"]?.DeepClone(),
                ["verdict"] = result["verdict"]?.DeepClone(),
                ["failedChecks"] = new JsonArray(failed.Take(checks).Select(c => (JsonNode?)JsonValue.Create(Shorten(c, 100))).ToArray()),
                ["summary"] = Shorten(summary, length),
                ["findings"] = new JsonArray(),
                ["validation"] = new JsonArray(),
                ["truncated"] = "The full review is in " + source + " " + threadId + "."
            }.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) <= MaximumResultBytes || length == 0 && checks == 0) return json;
        }
    }

    private static string Shorten(string text, int length) => text.Length <= length ? text : text[..length] + "...";

    /// <summary>A review that ended without a verdict (a question it couldn't ask, or a failure) still answers in the review
    /// shape, as a non-passing result whose summary says what happened.</summary>
    internal static string ReviewWithoutVerdict(string text, string threadId, string source = "Codex thread") => CompactReview(new JsonObject {
        ["pass"] = false, ["verdict"] = "needs-attention", ["failedChecks"] = new JsonArray(), ["summary"] = text
    }, threadId, source);

    /// <summary>Result content for a helper's own text: bounded, and in the review shape for a review or visual review ask.</summary>
    private static string TextResult(CoordinationWork work, string text, string threadId, string source = "Codex thread") =>
        IsReview(work) ? ReviewWithoutVerdict(text, threadId, source)
        : IsVisualReview(work) ? VisualReviewWithoutVerdict(text, threadId, source) : Bound(text, threadId, source);

    /// <summary>The structured result of a review or visual review answer, or null when the answer has none.</summary>
    private static string? StructuredResult(CoordinationWork work, string? finalText, string threadId, string source = "Codex thread") =>
        IsReview(work) ? ReviewResult(finalText, threadId, source) : IsVisualReview(work) ? VisualReviewResult(finalText, threadId, source) : null;

    /// <summary>Turns a visual review answer into the published result: the verdict as JSON, with pass true only for
    /// approve. When it would pass the Ledger's 8 KB, the lowest-severity findings go first and truncated is set. Null when
    /// the answer has no review.</summary>
    internal static string? VisualReviewResult(string? finalText, string threadId, string source = "Claude session") {
        if (string.IsNullOrWhiteSpace(finalText)) return null;
        JsonObject review;
        try {
            if (JsonNode.Parse(finalText) is not JsonObject root || root["review"] is not JsonObject found) return null;
            review = (JsonObject)found.DeepClone();
        } catch (JsonException) { return null; }
        var verdict = Str(review["verdict"]);
        if (verdict is not ("approve" or "changes" or "blocked")) return null;
        var findings = review["findings"] as JsonArray ?? new JsonArray();
        var ordered = findings.OfType<JsonObject>().OrderBy(f => Str(f["severity"]) switch { "high" => 0, "medium" => 1, _ => 2 })
            .Select(f => (JsonNode)f.DeepClone()).ToList();
        var result = new JsonObject {
            ["pass"] = verdict == "approve", ["verdict"] = verdict, ["summary"] = Str(review["summary"]) ?? "",
            ["instanceReviewed"] = review["instanceReviewed"] is JsonValue reviewed && reviewed.TryGetValue<bool>(out var used) && used,
            ["checked"] = review["checked"]?.DeepClone() ?? new JsonArray(),
            ["findings"] = new JsonArray(ordered.ToArray())
        };
        while (Encoding.UTF8.GetByteCount(result.ToJsonString()) > MaximumResultBytes - ImageReserve && ordered.Count > 0) {
            ordered.RemoveAt(ordered.Count - 1);
            result["findings"] = new JsonArray(ordered.Select(f => f.DeepClone()).ToArray());
            result["truncated"] = "Some findings were left out. The full review is in " + source + " " + threadId + ".";
        }
        if (Encoding.UTF8.GetByteCount(result.ToJsonString()) > MaximumResultBytes - ImageReserve) {
            result["summary"] = Shorten(Str(result["summary"]) ?? "", 1000);
            result["checked"] = new JsonArray();
        }
        return result.ToJsonString();
    }

    /// <summary>A visual review that ended without a verdict still answers in its shape, as blocked, saying what happened.</summary>
    internal static string VisualReviewWithoutVerdict(string text, string threadId, string source = "Claude session") {
        // Bounded by its serialized bytes: escaped non-ASCII text takes up to six bytes a character.
        for (var budget = 4000; ; budget /= 2) {
            var summary = TrimToBytes(text, budget);
            var json = new JsonObject {
                ["pass"] = false, ["verdict"] = "blocked", ["summary"] = summary, ["instanceReviewed"] = false,
                ["checked"] = new JsonArray(), ["findings"] = new JsonArray(),
                ["truncated"] = summary.Length < text.Length ? "The full answer is in " + source + " " + threadId + "." : null
            }.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) <= MaximumResultBytes - ImageReserve || budget < 16) return json;
        }
    }

    /// <summary>Bytes kept free in a structured result for the references to returned images.</summary>
    private const int ImageReserve = 1024;

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static string AnswerPrompt(CoordinationQuestion question, double waitMinutes) => question.State == "expired"
        ? "No answer to your question arrived within " + waitMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture) +
          " minutes. Continue with your best judgement and say in your final answer what you assumed. Finish with the same JSON final answer."
        : "The requester answered your question:\n\n" + question.Answer + "\n\nContinue the task and finish with the same JSON final answer.";

    private const string Closeout = "Before a final result, close your writers, remove only disposable checkouts you created " +
        "after verifying no unpublished changes, commits, stashes, other worktrees or remaining users. Queue your own finished " +
        "scratch tickets for deletion and verify removal. Preserve requested outputs, uncertain work and anything still needed. " +
        "Report retained items and reasons privately to the requester. Keep the workspace root and marker intact.";

    private const string ResumePrompt = "Your previous turn ended before you gave a final answer. Continue the task from where you were " +
        "and finish with the JSON final answer the output schema asks for. " + Closeout;

    internal static (string Outcome, string Text) ParseAnswer(string? text) {
        if (string.IsNullOrWhiteSpace(text)) return ("none", "");
        try {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.String &&
                root.TryGetProperty("text", out var body) && outcome.GetString() is "result" or "question" or GitHubAuthBlocked &&
                body.ValueKind == JsonValueKind.String)
                return (outcome.GetString()!, body.GetString()!);
        } catch (JsonException) { }
        return ("result", text);
    }

    /// <summary>Bounds result content to the Ledger's 8 KB, pointing at the helper thread for the rest.</summary>
    internal static string Bound(string text, string threadId, string source = "Codex thread") {
        if (Encoding.UTF8.GetByteCount(text) <= MaximumResultBytes) return text;
        var note = "\n\n[Truncated. The full answer is in " + source + " " + threadId + ".]";
        var budget = MaximumResultBytes - Encoding.UTF8.GetByteCount(note);
        var builder = new StringBuilder();
        foreach (var rune in text.EnumerateRunes()) {
            if (Encoding.UTF8.GetByteCount(builder.ToString()) + rune.Utf8SequenceLength > budget) break;
            builder.Append(rune.ToString());
        }
        return builder.Append(note).ToString();
    }

    private static string RunKey(string requestId, long generation) => "run:" + requestId + ":" + generation;

    /// <summary>The temporary worker a helper thread is enrolled as.</summary>
    private CoordinationWorker HelperWorker(CoordinationWork work, string threadId) => new(work.Provider + "-" + threadId, _machineId,
        work.Provider!, true, null, DateTimeOffset.UtcNow, threadId, WorkspaceId(work), work.Request.Checkpoint, _bootId, TemporaryWorker: true);

    /// <summary>The file in each workspace that names the request it was created for.</summary>
    internal const string WorkspaceMarker = ".ix-ledger-workspace.json";

    /// <summary>The folder name of one request's workspace.</summary>
    internal static string WorkspaceName(string requestId, long generation) => LocalFiles.Hash(requestId, generation)[..24];

    private static string WorkspaceId(CoordinationWork work) => "ledger-workspace-" + LocalFiles.Hash(work.Request.Id, work.Generation)[..40];

    internal static bool LiveCreation(CoordinationWork work, string bootId, DateTimeOffset now) =>
        work.State == "admitted" && work.Assignee is null && work.Reason == "worker-creation-required" &&
        work.GrantId is not null && work.BootId == bootId && work.RenewByUtc > now;

    internal static bool SameCreation(CoordinationWork assigned, CoordinationWork current, string bootId, DateTimeOffset now) =>
        LiveCreation(current, bootId, now) && assigned.Request.Id == current.Request.Id &&
        assigned.Generation == current.Generation && assigned.GrantId == current.GrantId &&
        assigned.Machine == current.Machine && assigned.Provider == current.Provider;

    private async Task<CoordinationWork?> ReadAssignmentAsync(CoordinationWork work, CancellationToken stop) {
        // The feed cursor is exclusive. This also handles IDs that match literal request routes.
        var page = await _ledger.AssignedAsync(stop, work.Order - 1).ConfigureAwait(false);
        return page.Items.FirstOrDefault();
    }

    /// <summary>Creates (once) and runs one helper thread for an admitted creation grant, through questions and answers,
    /// to a published result and terminal receipt. Every step is recorded locally first, so a restart continues the same
    /// thread and turn instead of starting new ones. The run stops when the service marks its grant for reconciliation
    /// or rejects a renewal; reconciliation then interrupts the turn and closes the grant.</summary>
    private async Task RunHelperAsync(CoordinationWork work, CancellationToken stop) {
        var id = work.Request.Id;
        var grant = work.GrantId!;
        var record = RunRecord.Load(_settings.StateDirectory, id, work.Generation);
        if (record is not null && (record.GrantId != grant || record.Phase == "done")) return;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var key = RunKey(id, work.Generation);
        _runs[key] = run;
        try {
            stop = run.Token;
            var held = new CoordinationActiveGrant(id, work.Generation, grant);
            if (record?.ThreadId is null) {
                // A heartbeat can return an untaken grant while a feed page is in flight.
                if (!LiveCreation(work, _bootId, DateTimeOffset.UtcNow)) return;
                var current = await ReadAssignmentAsync(work, stop).ConfigureAwait(false);
                // Check the deadline and publish possession atomically with respect to the heartbeat snapshot.
                // A snapshot missing this grant must predate its deadline. Never hold the lock across disk or network I/O.
                lock (_running) {
                    if (current is null || !SameCreation(work, current, _bootId, DateTimeOffset.UtcNow)) return;
                    _running[key] = held;
                }
                work = current;
            } else {
                lock (_running) _running[key] = held;
            }
            record ??= new RunRecord {
                RequestId = id, Generation = work.Generation, GrantId = grant,
                Workspace = Path.Combine(_settings.WorkspaceRoot, WorkspaceName(id, work.Generation))
            }.Save(_settings.StateDirectory);
            Directory.CreateDirectory(record.Workspace);
            var marker = Path.Combine(record.Workspace, WorkspaceMarker);
            if (!File.Exists(marker)) LocalFiles.WriteAtomic(marker, JsonSerializer.Serialize(new { requestId = id, generation = work.Generation, grantId = grant }));
            var claude = work.Provider == "claude";
            var receipt = new ExecutionReceipt(grant, work.Generation, _bootId, work.Provider + "-" + LocalFiles.Hash(id, work.Generation, grant)[..40]);
            // A heartbeat may have extended the same grant while the workspace was being prepared.
            if (record.ThreadId is null && !LiveCreation(work, _bootId, DateTimeOffset.UtcNow)) {
                var renewed = await ReadAssignmentAsync(work, stop).ConfigureAwait(false);
                if (renewed is null || !SameCreation(work, renewed, _bootId, DateTimeOffset.UtcNow)) return;
                work = renewed;
            }
            if (record.ThreadId is null && claude) {
                // A Claude session is created by its first turn, under an id chosen here and saved first.
                record = (record with { ThreadId = Guid.NewGuid().ToString() }).Save(_settings.StateDirectory);
            } else if (record.ThreadId is null) {
                var task = work.Request.TaskBrief ?? id;
                var title = "Ledger " + id + ": " + (task.Length > 60 ? task[..60] : task).ReplaceLineEndings(" ");
                var thread = work.Request.Helper?.ForkSessionId is { } source
                    ? await _codex.ForkThreadAsync(source, record.Workspace, Model(work), title, stop).ConfigureAwait(false)
                    : await _codex.StartThreadAsync(record.Workspace, Model(work), title, stop,
                        readOnly: WatchedReviewSource.BaseCommit(work.Request) is not null).ConfigureAwait(false);
                record = record with { ThreadId = thread };
                record.Save(_settings.StateDirectory);
            }
            var threadId = record.ThreadId!;
            if (!record.Bound) {
                var worker = HelperWorker(work, threadId);
                await _ledger.WorkerAsync(worker, stop).ConfigureAwait(false);
                await _ledger.BindSessionAsync(new CoordinationSessionBinding(id, work.Generation, grant, worker.Id, _machineId, work.Provider!, threadId,
                    WorkspaceId(work), work.Request.Checkpoint), stop).ConfigureAwait(false);
                record = (record with { Bound = true }).Save(_settings.StateDirectory);
            }
            if (!record.Submitted) {
                await _ledger.ReceiptAsync(id, "submitted", receipt, stop).ConfigureAwait(false);
                record = (record with { Submitted = true }).Save(_settings.StateDirectory);
            }
            using var renewal = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var renewing = RenewAsync(id, receipt, run, renewal.Token);
            try {
                // Images arrive while the grant is being renewed, so a slow download cannot let it lapse.
                if (record.ResultRef is null) await FetchImagesAsync(work, record.Workspace, stop).ConfigureAwait(false);
                if (record.ResultRef is null) record = claude
                    ? await ConverseClaudeAsync(work, record, receipt, stop).ConfigureAwait(false)
                    : await ConverseAsync(work, record, receipt, stop,
                        await PrepareWatchedReviewSourceAsync(work, stop).ConfigureAwait(false)).ConfigureAwait(false);
                if (record.Phase == "done") return;
                await _ledger.ReceiptAsync(id, "terminal", receipt with {
                    ResultRef = record.ResultRef, Succeeded = record.Phase == "succeeded", ExclusionVerified = true,
                    FailureCode = record.PendingFailureCode
                }, stop).ConfigureAwait(false);
                record.With(r => r with { Phase = "done" }).Save(_settings.StateDirectory);
                Log("helper-finished", id + " " + record.Phase);
            } finally {
                renewal.Cancel();
                try { await renewing.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        } finally {
            lock (_running) _running.Remove(key);
            _runs.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, run));
        }
    }

    /// <summary>Runs helper turns until a result: raises questions, waits for their answers (plain reads), feeds each
    /// answer back as the next turn, and resumes a failed turn as often as policy allows.</summary>
    private async Task<RunRecord> ConverseAsync(CoordinationWork work, RunRecord record, ExecutionReceipt receipt, CancellationToken stop,
        WatchedReviewGitSource? watchedSource = null) {
        var id = work.Request.Id;
        var readOnly = WatchedReviewSource.BaseCommit(work.Request) is not null;
        var threadId = record.ThreadId!;
        var limit = TimeSpan.FromMinutes(_policy.TurnMinutes);
        var tokensFile = RunRecord.TokensFile(_settings.StateDirectory, id, work.Generation);
        while (true) {
            if (record.PendingResult is { } pending)
                return await PublishAsync(work, record, pending, record.PendingSucceeded, stop).ConfigureAwait(false);
            var watch = new TurnWatch(threadId, RunRecord.LoadTokens(_settings.StateDirectory, id, work.Generation),
                tokens => LocalFiles.WriteAtomic(tokensFile, JsonSerializer.Serialize(tokens)));
            long? signInRevisionAtSubmit = null;
            Task Submitting(int turns) {
                lock (_signInGate) signInRevisionAtSubmit = _codexRefresh.Revision;
                // The previous turn's usage is recorded by now; its checkpoint goes before a new turn adds to it.
                if (record.KnownTurns is null) {
                    File.Delete(tokensFile);
                    watch.Reset();
                }
                record = (record with { KnownTurns = turns }).Save(_settings.StateDirectory);
                return Task.CompletedTask;
            }
            async Task Started(string turnId) {
                record = (record with { Phase = "turn", TurnId = turnId, KnownTurns = null }).Save(_settings.StateDirectory);
                // These run while the turn is live; on Windows a failure here would close the private app server and the
                // turn with it, so a passing Ledger outage is waited out instead.
                if (!record.Started) {
                    await PersistAsync(() => _ledger.ReceiptAsync(id, "started", receipt, stop), stop).ConfigureAwait(false);
                    record = (record with { Started = true }).Save(_settings.StateDirectory);
                }
                await PersistAsync(() => AnswerSubmittedAsync(turnId), stop).ConfigureAwait(false);
            }
            // The answer's delivery is recorded as submitted once its turn exists, including after a restart in between.
            async Task AnswerSubmittedAsync(string turnId) {
                if (record.AnswerAttempt is not { } attempt) return;
                await _ledger.QuestionDeliveryAsync(id, record.QuestionNumber!.Value, new("answer", attempt, "submitted", "codex-turn-" + turnId), stop).ConfigureAwait(false);
                record = (record with { AnswerAttempt = null, AnswerPrompt = null }).Save(_settings.StateDirectory);
            }
            TurnOutcome outcome;
            if (record.TurnId is { } running) {
                await AnswerSubmittedAsync(running).ConfigureAwait(false);
                outcome = await _codex.FollowTurnAsync(threadId, running, record.Workspace, limit, watch, stop, readOnly).ConfigureAwait(false);
            } else if (record.Phase == "question") {
                if (record.AnswerAttempt is null) {
                    var question = await WaitForAnswerAsync(id, record.QuestionNumber!.Value, stop).ConfigureAwait(false);
                    if (question is null) return record with { Phase = "done" };
                    var attempt = "answer-" + LocalFiles.Hash(id, question.Number, question.AnswerDelivery?.AttemptId)[..32];
                    record = (record with { AnswerAttempt = attempt, AnswerPrompt = AnswerPrompt(question, _policy.QuestionWaitMinutes), KnownTurns = null })
                        .Save(_settings.StateDirectory);
                }
                // Repeating the same sending attempt is accepted, so a restart right after recording it locally is safe.
                await _ledger.QuestionDeliveryAsync(id, record.QuestionNumber!.Value, new("answer", record.AnswerAttempt!, "sending"), stop).ConfigureAwait(false);
                try {
                    outcome = await _codex.RunTurnAsync(threadId, record.Workspace, record.AnswerPrompt!, OutputSchema(work), Model(work),
                        Effort(work), limit, record.KnownTurns, Submitting, Started, watch, stop, readOnly).ConfigureAwait(false);
                } catch (Exception error) when (record.KnownTurns is null && record.TurnId is null && record.AnswerAttempt is { } attempt &&
                    error is IOException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception or
                        System.Net.WebSockets.WebSocketException) {
                    // Nothing was submitted to the thread: the answer goes back to pending and is delivered on the next try.
                    await _ledger.QuestionDeliveryAsync(id, record.QuestionNumber!.Value, new("answer", attempt, "not-submitted", "codex-thread-unreachable"),
                        CancellationToken.None).ConfigureAwait(false);
                    record = (record with { AnswerAttempt = null, AnswerPrompt = null }).Save(_settings.StateDirectory);
                    throw;
                }
            } else {
                if (record.LimitRetryAtUtc is { } retry && retry > DateTimeOffset.UtcNow)
                    await Task.Delay(retry - DateTimeOffset.UtcNow, stop).ConfigureAwait(false);
                var prompt = record.Resumes > 0 || record.LimitWaits > 0 ? ResumePrompt : HelperPrompt(work, record.Workspace, watchedSource);
                outcome = await _codex.RunTurnAsync(threadId, record.Workspace, prompt, OutputSchema(work), Model(work),
                    Effort(work), limit, record.KnownTurns, Submitting, Started, watch, stop, readOnly).ConfigureAwait(false);
            }
            var refreshFailed = ObserveCodexRefreshFailure(outcome);
            if (outcome.Status == "rejected" && !refreshFailed) {
                // Nothing reached the thread, so the same input (task, resume prompt or answer) is sent again unchanged, a
                // bounded number of times; then the requester gets a failure result naming the reason.
                if (record.Rejections < _policy.ResumeAttempts) {
                    record = (record with { Rejections = record.Rejections + 1, KnownTurns = null }).Save(_settings.StateDirectory);
                    Log("helper-turn-rejected", id + " " + outcome.Error);
                    await Task.Delay(TimeSpan.FromSeconds(30), stop).ConfigureAwait(false);
                    continue;
                }
                return await PublishAsync(work, record, TextResult(work, "The helper on " + _machineId + " could not start a turn: " +
                    outcome.Error + ". Codex thread " + threadId + " has the details.", threadId), succeeded: false, stop).ConfigureAwait(false);
            }
            // A turn stopped at the usage limit before spending anything isn't recorded, so long waits don't fill the usage log.
            if (outcome.Status != "rejected" && !(outcome.UsageLimited && outcome.Tokens.Total == 0)) {
                if (record.UsageTurn != outcome.TurnId)
                    record = (record with { UsageTurn = outcome.TurnId, UsageAtUtc = DateTimeOffset.UtcNow }).Save(_settings.StateDirectory);
                await RecordUsageAsync(id, "worker", "codex", outcome.Model, outcome.Tokens, null, threadId, stop, record.UsageAtUtc).ConfigureAwait(false);
            }
            if (refreshFailed)
                return await PublishAsync(work, record, TextResult(work,
                    "Codex could not refresh its sign-in on " + _machineId + ". The helper stopped retrying. " +
                    "Confirm the intended account in the owning Codex client. Before starting a continuation, check the retained " +
                    "workspace for any local changes.\n\n" + RecoveryLocation(record, "Codex thread", threadId), threadId),
                    succeeded: false, stop,
                    failureCode: ExecutionReceipt.CodexRefreshFailed).ConfigureAwait(false);
            if (outcome.UsageLimited) {
                // The account ran out of Codex usage. Renew the grant and retry the same thread each probe interval
                // without using up a resume. Save the next try so a restart waits out the rest of the interval.
                Observe("codex", false, "usage-limit");
                record = (record.PauseCodexTurn() with { LimitWaits = record.LimitWaits + 1, Phase = "turn",
                    LimitRetryAtUtc = DateTimeOffset.UtcNow.AddMinutes(_policy.UsageLimitProbeMinutes) }).Save(_settings.StateDirectory);
                Log("helper-usage-limit", id + " " + outcome.Error);
                continue;
            }
            // Re-attaching to a historical turn does not prove that the current account could start it.
            if (outcome.Status == "completed" && signInRevisionAtSubmit is { } startRevision)
                ObserveCodexTurnSuccess(startRevision);
            if (outcome.Status == "completed" && readOnly && watchedSource is null)
                return await PublishAsync(work, record, ReviewWithoutVerdict("The host could not verify both requested Git commits.", threadId),
                    succeeded: false, stop).ConfigureAwait(false);
            var (kind, text) = ParseAnswer(outcome.FinalText);
            if (outcome.Status == "completed" && kind == GitHubAuthBlocked && OutputSchema(work) == HelperOutputSchema)
                return await PublishGitHubAuthBlockedAsync(work, record, text, threadId, "Codex thread", stop).ConfigureAwait(false);
            if (kind == "question" && (string.IsNullOrWhiteSpace(text) || System.Text.Encoding.UTF8.GetByteCount(text) > MaximumResultBytes)) kind = "none";
            if (outcome.Status == "completed" && kind == "question") {
                try {
                    var question = await _ledger.RaiseQuestionAsync(id, new(work.Generation, record.GrantId, _bootId, text), stop).ConfigureAwait(false);
                    record = (record.PauseCodexTurn() with { Phase = "question", QuestionNumber = question.Number }).Save(_settings.StateDirectory);
                    Log("helper-question", id + "#" + question.Number);
                    continue;
                } catch (CoordinationCommandRejectedException error) when (error.ErrorCode == "question-limit-reached") {
                    return await PublishAsync(work, record, TextResult(work, "The helper reached the question limit and stopped with " +
                        "this open question:\n\n" + text, threadId), succeeded: true, stop).ConfigureAwait(false);
                }
            }
            // A review is judged by its structured verdict, which the schema allows next to an empty text.
            if (outcome.Status == "completed" && kind == "result" && StructuredResult(work, outcome.FinalText, threadId) is { } review)
                return await PublishAsync(work, record, review, succeeded: true, stop).ConfigureAwait(false);
            if (outcome.Status == "completed" && kind == "result" && !string.IsNullOrWhiteSpace(text))
                return await PublishAsync(work, record, TextResult(work, text, threadId),
                    succeeded: true, stop).ConfigureAwait(false);
            if (record.Resumes < _policy.ResumeAttempts) {
                record = (record.PauseCodexTurn() with { Resumes = record.Resumes + 1, Phase = "turn" }).Save(_settings.StateDirectory);
                Log("helper-resumed", id + " " + outcome.Status);
                continue;
            }
            var failure = "The helper on " + _machineId + " stopped without an answer (turn " + outcome.Status +
                (outcome.Error is null ? "" : ": " + outcome.Error) + "). Codex thread " + threadId + " has the details." +
                (string.IsNullOrWhiteSpace(outcome.FinalText) ? "" : "\n\nIts last message:\n" + outcome.FinalText);
            return await PublishAsync(work, record, TextResult(work, failure, threadId), succeeded: false, stop).ConfigureAwait(false);
        }
    }

    private Task<RunRecord> PublishGitHubAuthBlockedAsync(CoordinationWork work, RunRecord record, string text,
        string session, string source, CancellationToken stop) =>
        PublishAsync(work, record, TextResult(work,
            "GitHub authentication blocked publication on " + _machineId + ". " +
            "Check GitHub access in the publishing session or recover the work on an authorized machine.\n\n" +
            RecoveryLocation(record, source, session) + "\n\n" +
            (string.IsNullOrWhiteSpace(text) ? "No commit was reported. Check the workspace before retrying." : text),
            session, source), succeeded: false, stop, failureCode: GitHubAuthBlocked);

    private static string RecoveryLocation(RunRecord record, string source, string session) =>
        source + " " + session + ". Workspace: " + record.Workspace + ".";

    /// <summary>Retries a Ledger write through transient failures (network, timeout, a restarting service) for up to five
    /// minutes. A rejection is not transient and is thrown at once.</summary>
    private static async Task PersistAsync(Func<Task> write, CancellationToken stop) {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(5);
        while (true) {
            try { await write().ConfigureAwait(false); return; }
            catch (Exception error) when (error is HttpRequestException or IOException ||
                error is TaskCanceledException && !stop.IsCancellationRequested) {
                if (DateTimeOffset.UtcNow > deadline) throw;
                Log("ledger-write-retry", error.Message);
                await Task.Delay(TimeSpan.FromSeconds(10), stop).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Publishes the result content, recording it first: the service binds each assignment to one immutable
    /// content, so a retry or reconciliation must publish exactly the same text.</summary>
    private async Task<RunRecord> PublishAsync(CoordinationWork work, RunRecord record, string content, bool succeeded,
        CancellationToken stop, string? failureCode = null) {
        // Images are attached once, before the content is recorded; a retry publishes the recorded content as it is.
        if (record.PendingResult is null) {
            content = await AttachImagesAsync(work, record, content, stop).ConfigureAwait(false);
            if (failureCode is null)
                (record, content) = await PostToPullRequestAsync(work, record, content, stop).ConfigureAwait(false);
        }
        var cause = record.PendingFailureCode ?? failureCode;
        succeeded &= cause is null;
        record = (record with { PendingResult = content, PendingSucceeded = succeeded,
            PendingFailureCode = cause }).Save(_settings.StateDirectory);
        var artifact = await _ledger.PublishResultAsync(work.Request.Id, new CoordinationArtifactCommand(work.Generation, record.GrantId,
            _bootId, content), stop).ConfigureAwait(false);
        return (record with { ResultRef = artifact.ResultRef, Phase = succeeded ? "succeeded" : "failed" }).Save(_settings.StateDirectory);
    }

    /// <summary>Puts the asker's images, and those the earlier round's result names, in the helper's working directory. An
    /// image the Ledger no longer has is logged and skipped rather than failing the ask; the prompt lists what arrived.</summary>
    private async Task FetchImagesAsync(CoordinationWork work, string workspace, CancellationToken stop) {
        var ids = (work.Request.Helper?.Images ?? []).Concat(CoordinationImage.References(work.Request.Helper?.PreviousResult))
            .Distinct(StringComparer.Ordinal).ToArray();
        var folder = Path.Combine(workspace, ImagesIn);
        foreach (var (image, index) in ids.Select((image, index) => (image, index))) {
            try {
                await _ledger.DownloadImageAsync(image, folder, stop,
                    (index + 1).ToString("00", System.Globalization.CultureInfo.InvariantCulture) + "-").ConfigureAwait(false);
            } catch (Exception error) when (error is FileNotFoundException or HttpRequestException or InvalidDataException or IOException ||
                error is OperationCanceledException && !stop.IsCancellationRequested) {
                Log("helper-image-unavailable", work.Request.Id + " " + image + " " + error.GetType().Name);
            }
        }
    }

    /// <summary>Uploads the images the helper left in its output folder and names them in the result. A file that is not
    /// an image, too large or refused is left out and logged.</summary>
    private async Task<string> AttachImagesAsync(CoordinationWork work, RunRecord record, string content, CancellationToken stop) {
        var references = new List<string>();
        foreach (var file in OutputImages(Path.Combine(record.Workspace, ImagesOut))) {
            try {
                var bytes = await File.ReadAllBytesAsync(file, stop).ConfigureAwait(false);
                var image = await _ledger.UploadImageAsync(bytes, stop).ConfigureAwait(false);
                references.Add(CoordinationImage.ReferencePrefix + image.Id + " (" + Shorten(Path.GetFileName(file), 60) + ")");
            } catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or
                CoordinationCommandRejectedException or TaskCanceledException && !stop.IsCancellationRequested) {
                Log("helper-image-not-sent", work.Request.Id + " " + Path.GetFileName(file) + " " + error.GetType().Name);
            }
        }
        // A visual review that posts to a pull request keeps room for the outcome of that post.
        return WithImages(content, references, IsVisualReview(work) && work.Request.Helper?.PullRequest is not null ? 512 : 0);
    }

    /// <summary>
    /// Posts a visual review on the pull request its ask names, with the helper's output images attached, and adds the
    /// comment's address to the result. The attempt is recorded before gh runs: a restart that finds it unfinished does not
    /// post again, since the first attempt may have gone through. A failed post is noted in the result instead.
    /// </summary>
    private async Task<(RunRecord Record, string Content)> PostToPullRequestAsync(CoordinationWork work, RunRecord record, string content,
        CancellationToken stop) {
        if (!IsVisualReview(work) || work.Request.Helper?.PullRequest is not { } pullRequest) return (record, content);
        if (record.PullRequestComment == "posting") {
            Log("helper-pr-comment-uncertain", work.Request.Id + " " + pullRequest);
            return (record, WithNote(content, "pullRequestComment", "uncertain: an earlier attempt to post on " + pullRequest + " may have gone through"));
        }
        if (record.PullRequestComment is { } posted) return (record, WithNote(content, "pullRequestComment", posted));
        var hash = pullRequest.LastIndexOf('#');
        var (repo, number) = (pullRequest[..hash], pullRequest[(hash + 1)..]);
        var folder = Path.Combine(record.Workspace, ImagesOut);
        var images = OutputImages(folder);
        var bodyFile = Path.Combine(record.Workspace, ".ledger", "pull-request-comment.md");
        Directory.CreateDirectory(Path.GetDirectoryName(bodyFile)!);
        await File.WriteAllTextAsync(bodyFile, PullRequestComment(content, images.Select(Path.GetFileName).OfType<string>().ToArray()), stop)
            .ConfigureAwait(false);
        record = (record with { PullRequestComment = "posting" }).Save(_settings.StateDirectory);
        var arguments = new List<string> { "pr", "comment", number, "--repo", repo, "--body-file", bodyFile };
        foreach (var image in images) { arguments.Add("--attach"); arguments.Add(Path.GetFileName(image)); }
        var (exit, output) = await GhAsync(arguments, Directory.Exists(folder) ? folder : record.Workspace, stop).ConfigureAwait(false);
        var url = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(line => line.StartsWith("https://github.com/", StringComparison.Ordinal));
        if (exit == 0 && url is not null) {
            record = (record with { PullRequestComment = url }).Save(_settings.StateDirectory);
            Log("helper-pr-comment", work.Request.Id + " " + url);
            return (record, WithNote(content, "pullRequestComment", url));
        }
        if (exit == 0 || exit == -1 && output.StartsWith("gh timed out", StringComparison.Ordinal)) {
            // gh that succeeded without printing the address, or timed out, may have posted, so the attempt stays recorded
            // and is never repeated.
            Log("helper-pr-comment-uncertain", work.Request.Id + " " + pullRequest);
            return (record, WithNote(content, "pullRequestComment", "uncertain: posting on " + pullRequest + (exit == 0 ? " returned no address" : " timed out") +
                "; check the pull request"));
        }
        if (GitHubRejectedCredentials(output)) {
            var note = "GitHub rejected the publishing session's credentials for " + pullRequest +
                ". Check the PR before retrying. Review files are in " + record.Workspace + ".";
            record = (record with { PullRequestComment = note, PendingFailureCode = GitHubAuthBlocked }).Save(_settings.StateDirectory);
            Log("helper-pr-comment-auth-blocked", work.Request.Id + " " + pullRequest);
            return (record, WithNote(content, "pullRequestComment", note));
        }
        // gh said it failed, so nothing was posted that a retry could duplicate.
        record = (record with { PullRequestComment = null }).Save(_settings.StateDirectory);
        Log("helper-pr-comment-failed", work.Request.Id + " " + exit + " " + Shorten(output.ReplaceLineEndings(" "), 200));
        return (record, WithNote(content, "pullRequestComment", "not posted on " + pullRequest + ": " + Shorten(output.ReplaceLineEndings(" ").Trim(), 300)));
    }

    /// <summary>The comment a visual review leaves on its pull request: the verdict, the summary, findings by severity, what
    /// was checked, and the screenshots inline. The images are attached by gh, which turns each reference into its upload.</summary>
    internal static string PullRequestComment(string content, IReadOnlyList<string> imageNames) {
        JsonObject result;
        try { result = JsonNode.Parse(content) as JsonObject ?? new JsonObject { ["summary"] = content }; }
        catch (JsonException) { result = new JsonObject { ["summary"] = content }; }
        var verdict = Str(result["verdict"]) switch {
            "approve" => "approved", "changes" => "changes needed", "blocked" => "could not be completed", _ => "notes"
        };
        var body = new StringBuilder().Append("**Design review: ").Append(verdict).AppendLine("**").AppendLine();
        if (Str(result["summary"]) is { Length: > 0 } summary) body.AppendLine(summary).AppendLine();
        foreach (var finding in (result["findings"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()) {
            var severity = Str(finding["severity"]) is { Length: > 0 } level ? char.ToUpperInvariant(level[0]) + level[1..] : "Note";
            body.Append("- **").Append(severity).Append("**, ").Append(Str(finding["area"]) ?? "General").Append(": ")
                .Append(Str(finding["issue"])).Append(Str(finding["suggestion"]) is { Length: > 0 } fix ? " " + fix : "");
            if (Str(finding["image"]) is { Length: > 0 } image && imageNames.Contains(image)) body.Append(" (").Append(image).Append(')');
            body.AppendLine();
        }
        if (result["checked"] is JsonArray { Count: > 0 } checkedItems)
            body.AppendLine().Append("Checked: ").Append(string.Join(", ", checkedItems.Select(Str).OfType<string>())).AppendLine(".");
        if (result["instanceReviewed"] is JsonValue used && used.TryGetValue<bool>(out var live))
            body.AppendLine(live ? "Reviewed on the running product." : "Reviewed from screenshots only.");
        if (imageNames.Count > 0) {
            body.AppendLine();
            foreach (var name in imageNames) body.Append("![").Append(name).Append("](").Append(name).AppendLine(")");
        }
        var text = body.ToString();
        return text.Length <= 60000 ? text : text[..60000] + "\n\n...";
    }

    /// <summary>The image files a helper left to return, in name order, within the per-message limit.</summary>
    private static string[] OutputImages(string folder) => !Directory.Exists(folder) ? [] : Directory.GetFiles(folder)
        .Where(IsOutputImage)
        .Order(StringComparer.Ordinal).Take(CoordinationImage.MaximumPerMessage).ToArray();

    // A file that can't be read is left out rather than failing the result.
    private static bool IsOutputImage(string file) {
        try { return new FileInfo(file).Length is > 0 and <= CoordinationImage.MaximumBytes && CoordinationImage.Sniff(Head(file)) is not null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static byte[] Head(string file) {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var head = new byte[Math.Min(16, stream.Length)];
        stream.ReadExactly(head);
        return head;
    }

    /// <summary>Adds one named note to result content: a property of a JSON result, a closing line after text.</summary>
    internal static string WithNote(string content, string name, string note) {
        try {
            if (JsonNode.Parse(content) is JsonObject json) {
                json[name] = Shorten(note, 400);
                var serialized = json.ToJsonString();
                if (Encoding.UTF8.GetByteCount(serialized) <= MaximumResultBytes) return serialized;
                return content;
            }
        } catch (JsonException) { }
        var line = "\n\n" + Shorten(note, 400);
        return TrimToBytes(content, MaximumResultBytes - Encoding.UTF8.GetByteCount(line)) + line;
    }

    private static async Task<(int Exit, string Output)> GhAsync(IEnumerable<string> arguments, string directory, CancellationToken stop) {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var process = new System.Diagnostics.Process { StartInfo = new("gh") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = directory } };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.StartInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        var started = false;
        try {
            started = process.Start();
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false) + "\n" + await error.ConfigureAwait(false));
        } catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException ||
            error is OperationCanceledException && !stop.IsCancellationRequested) {
            return (-1, error is OperationCanceledException ? "gh timed out" : "gh could not be started: " + error.Message);
        } finally {
            // Also on the run being stopped: a gh left running could still post after the record says it did not.
            try { if (started && !process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }

    /// <summary>Adds image references to result content within the Ledger's 8 KB: an images list in a JSON result, an
    /// Images section after text. Text gives way to the references; a JSON result keeps as many references as fit.</summary>
    internal static string WithImages(string content, IReadOnlyList<string> references, int reserve = 0) {
        if (references.Count == 0) return content;
        try {
            if (JsonNode.Parse(content) is JsonObject json) {
                for (var count = references.Count; count > 0; count--) {
                    json["images"] = new JsonArray(references.Take(count).Select(r => (JsonNode?)JsonValue.Create(r)).ToArray());
                    var serialized = json.ToJsonString();
                    if (Encoding.UTF8.GetByteCount(serialized) <= MaximumResultBytes - reserve) return serialized;
                }
                return content;
            }
        } catch (JsonException) { }
        var section = "\n\nImages:\n" + string.Join("\n", references.Select(r => "- " + r));
        return TrimToBytes(content, MaximumResultBytes - reserve - Encoding.UTF8.GetByteCount(section)) + section;
    }

    private static string TrimToBytes(string text, int budget) {
        if (Encoding.UTF8.GetByteCount(text) <= budget) return text;
        var builder = new StringBuilder();
        var used = 0;
        foreach (var rune in text.EnumerateRunes()) {
            if (used + rune.Utf8SequenceLength > budget - 3) break;
            builder.Append(rune.ToString());
            used += rune.Utf8SequenceLength;
        }
        return builder.Append("...").ToString();
    }

    /// <summary>Waits for the answer to one question with plain Ledger reads at the sweep interval. Returns null when the
    /// request left the question state some other way (cancelled or reconciled).</summary>
    private async Task<CoordinationQuestion?> WaitForAnswerAsync(string id, int number, CancellationToken stop) {
        while (true) {
            var view = await _ledger.RequestAsync(id, stop).ConfigureAwait(false);
            var question = view.Questions.FirstOrDefault(q => q.Number == number);
            if (question is null || view.Work.State is not ("question" or "started")) return null;
            if (question.State is "answered" or "expired" && question.AnswerDelivery is null or { Stage: "held" }) return question;
            if (question.State == "resumed") return null;
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _settings.SweepSeconds)), stop).ConfigureAwait(false);
        }
    }

    /// <summary>Keeps the grant alive while the helper works or waits for an answer, beside the heartbeat that lists every
    /// running grant. A renewal that could not reach the service is retried within a minute, so a slow Ledger does not let
    /// a working helper's grant lapse. A renewal the service rejects means the grant is gone, so the run stops and
    /// reconciliation takes over.</summary>
    private async Task RenewAsync(string id, ExecutionReceipt receipt, CancellationTokenSource run, CancellationToken token) {
        var delay = TimeSpan.FromSeconds(Math.Max(5, _grantSeconds / 3.0));
        while (!token.IsCancellationRequested) {
            await Task.Delay(delay, token).ConfigureAwait(false);
            delay = TimeSpan.FromSeconds(Math.Max(5, _grantSeconds / 3.0));
            try { await _ledger.ReceiptAsync(id, "renew", receipt, token).ConfigureAwait(false); }
            catch (CoordinationCommandRejectedException error) {
                Log("renew-rejected", id + " " + error.Message);
                await run.CancelAsync().ConfigureAwait(false);
                return;
            } catch (Exception error) when (error is HttpRequestException or IOException ||
                error is TaskCanceledException && !token.IsCancellationRequested) {
                Log("renew-unavailable", id + " " + error.Message);
                delay = TimeSpan.FromSeconds(Math.Clamp(_grantSeconds / 10.0, 5, 60));
            }
        }
    }

    /// <summary>Closes a grant the service marked for reconciliation (lapsed, stopped or from an earlier boot). A running
    /// helper is stopped first; its turn is interrupted and confirmed stopped, what it had is published as the result (the
    /// content it already chose, if any), and the requester is told.</summary>
    private async Task ReconcileAsync(CoordinationWork work, RunRecord? record, CancellationToken stop) {
        if (_runs.TryGetValue(RunKey(work.Request.Id, work.Generation), out var run)) {
            await run.CancelAsync().ConfigureAwait(false);
            return;
        }
        if (_active.ContainsKey(RunKey(work.Request.Id, work.Generation))) return;
        var view = await _ledger.RequestAsync(work.Request.Id, stop).ConfigureAwait(false);
        var binding = view.Attempt;
        string content, disposition;
        if (record?.ThreadId is null && binding is null) {
            disposition = "never-created";
            content = "Request " + work.Request.Id + " was not started on " + _machineId + " (" + (work.Reason ?? "reconcile") +
                "). Ask again if it is still needed.";
        } else {
            var threadId = binding?.SessionId ?? record!.ThreadId!;
            // A Claude turn is a process. This service's own run was stopped above; one left by an earlier run of the service
            // is found by its recorded id and start time and stopped before execution is declared excluded.
            if (work.Provider == "claude" && record is { ProcessId: { } leftover, ProcessStartedUtc: { } started } &&
                !ClaudeRunner.StopLeftover(leftover, started))
                throw new InvalidOperationException("Claude process " + leftover + " did not stop; reconciliation waits for it.");
            if (work.Provider == "claude" && !_claudeApp.Stop(threadId, DateTimeOffset.UtcNow))
                throw new InvalidOperationException("The Claude chat hasn't confirmed that " + threadId + " stopped; reconciliation waits for it.");
            var workspace = record?.ThreadId == threadId ? record?.Workspace : null;
            var last = work.Provider == "claude" ? null : await _codex.CloseAsync(threadId, workspace, stop).ConfigureAwait(false);
            disposition = "execution-excluded";
            if (binding is null) {
                // Stopped between the thread's creation and its binding: enroll its worker again so the binding can be recovered.
                var worker = HelperWorker(work, threadId);
                await _ledger.WorkerAsync(worker, stop).ConfigureAwait(false);
                binding = new CoordinationSessionBinding(work.Request.Id, work.Generation, work.GrantId!, worker.Id, _machineId,
                    work.Provider!, threadId, WorkspaceId(work), work.Request.Checkpoint);
            }
            var source = work.Provider == "claude" ? ClaudeSource : "Codex thread";
            content = record?.PendingResult ?? Bound("The helper on " + _machineId + " was stopped before it finished (" + (work.Reason ?? "reconcile") +
                "). " + source + " " + threadId + " has its work so far." + (string.IsNullOrWhiteSpace(last) ? "" : "\n\nIts last message:\n" + last),
                threadId, source);
        }
        record = record?.With(r => r with { PendingResult = content }).Save(_settings.StateDirectory);
        var artifact = await _ledger.PublishResultAsync(work.Request.Id, new CoordinationArtifactCommand(work.Generation, work.GrantId!,
            _bootId, content), stop).ConfigureAwait(false);
        await _ledger.ReconcileAsync(new CoordinationReconciliation(work.Request.Id, work.Generation, work.GrantId!, work.BootId!, _bootId,
            DateTimeOffset.UtcNow, disposition, "agent-" + disposition + "-" + LocalFiles.Hash(work.Request.Id, work.Generation)[..24],
            artifact.ResultRef, true, disposition == "never-created" ? null : binding, work.ExecutionId), stop).ConfigureAwait(false);
        record?.With(r => r with { Phase = "done", ResultRef = artifact.ResultRef }).Save(_settings.StateDirectory);
        Log("helper-reconciled", work.Request.Id + " " + disposition);
    }
}

internal static class RecordExtensions {
    public static RunRecord With(this RunRecord record, Func<RunRecord, RunRecord> change) => change(record);
}
