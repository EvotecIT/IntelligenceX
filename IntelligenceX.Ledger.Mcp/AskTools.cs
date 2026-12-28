using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Asks another agent for work in one call and answers its questions. Waiting happens in code: the result,
/// any question and any notice arrive in this session as a new message, so there is nothing to poll.</summary>
[McpServerToolType]
public sealed class AskTools(LedgerReadClient client, LocalRoute? localRoute = null) {
    private readonly LocalRoute _local = localRoute ?? LocalRoute.None;
    private static readonly string TaskLengthHint = $"Use up to {CoordinationAsk.MaximumTaskBytes} UTF-8 bytes. " +
        "Put longer examples in a file the target machine can read and include its path or repository and commit.";

    [McpServerTool(Name = "ask", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Get work done on another machine, or by another agent on this one: Codex or Claude on a named machine (or any machine " +
        "with the capability) does the task. Use this rather than SSH or opening a chat there; no connection between the machines is needed. " +
        "One call creates the goal and the request. " +
        "The answer, any question from the helper and any service notice arrive in this session as a new message; do not poll. " +
        "machine: use a machine ID from the Ledger policy. provider: codex or claude; omit to use policy routing for kind. " +
        "project: the repository the work is in, by name or owner/name; omit it for this session's Git checkout. For another repository, " +
        "branch defaults to its default branch and commit to its latest (pass commit to pin it; a review needs one). " +
        "Rejections name the field and carry a hint. Reuse the same id when retrying after an error. " +
        "outcome unreachable (sent: false) means this attempt could not connect to the Ledger. For a new ask the Ledger has " +
        "nothing: use the fallback it names, or retry with the id once the Ledger answers, never both. When you passed an id, " +
        "an earlier attempt may have arrived, so the result names no fallback: retry only with the same id. " +
        "outcome uncertain means the ask may have arrived: retry only with the same id. " +
        "sessionId is this session's own id, where the answer is delivered; pass it when the tool reports session-unknown. " +
        "Codex: the CODEX_THREAD_ID environment variable of your shell commands. Claude Code: CLAUDE_CODE_SESSION_ID, and also " +
        "sessionAddress: this session's own name and ref exactly as ListAgents shows it (\"This session is <name> [<ref>]\"). " +
        "continues: the id of an earlier Codex ask of yours; the helper carries on from that conversation (a forked copy) on the same machine. " +
        "The Ledger policy picks a model and effort for each kind of work and provider (for example Sonnet for reviews, Opus for " +
        "implementation and design reviews); model and effort (low, medium, high, xhigh, max; ultra and persistent are Codex only) override that " +
        "choice for this ask, for Codex or Claude, such as model \"opus\" for a risky review. model takes an exact id or a short name such as " +
        "\"sol\", \"astra 6.3\" or \"terra\", resolved to the exact id the target machine's client lists; a model or effort that machine " +
        "can't use is rejected before anything starts, with the valid choices. ask_preview shows what an ask would get, and the models tool " +
        "lists every machine's models and the policy defaults. kind: engine (default), review, visual, quick. " +
        "output: \"review\" for a merge-gate review of the branch at the commit, returned as JSON with pass, verdict, failedChecks, findings and validation. " +
        "output: \"visual-review\" asks Claude for a design verdict (approve, changes or blocked, with findings) on the images you attach and, " +
        "where the task says how to reach it, the running product; name a machine that renders the target natively. " +
        "images: up to 8 local PNG, JPEG, WebP or GIF files (screenshots, mock-ups), uploaded first; the helper gets them as files. " +
        "A result that carries images names them as ledger-image:<id>; ask_images fetches them. " +
        "continues with a Claude ask (or a visual review) gives the new helper the earlier result and its images, for the next review round. " +
        "pullRequest (\"owner/name#123\" or its URL) with a visual review: the verdict, findings and images are also posted there as a comment.")]
    public async Task<CoordinationWork> Ask([Description("Inline instructions, up to 64 KiB of UTF-8 text.")] string task,
        string? machine = null, string? provider = null, string? kind = null,
        string? capability = null, string? id = null, string? project = null, string? branch = null, string? commit = null,
        string? sessionId = null, string? sessionProvider = null, string? sessionAddress = null, string? continues = null,
        string? model = null, string? effort = null, string? output = null, CancellationToken token = default,
        [Description("Optional short title visible in the shared Ledger work view.")] string? displayTitle = null,
        [Description("Local image files to send with the task.")] string[]? images = null,
        [Description("Pull request where a visual review posts its verdict and images.")] string? pullRequest = null,
        [Description("Optional explicitly authorized alternative provider, model and effort for a named machine. Before first admission only, if the primary provider is unavailable. Omit for strict routing.")] ProviderFallback? fallback = null) {
        if (string.IsNullOrWhiteSpace(task))
            throw new McpException(JsonSerializer.Serialize(new { outcome = "rejected", error = "ask-task-required",
                hint = "Enter the task instructions." }));
        var actualBytes = Encoding.UTF8.GetByteCount(task);
        if (actualBytes > CoordinationAsk.MaximumTaskBytes)
            throw new McpException(JsonSerializer.Serialize(new { outcome = "rejected", error = "ask-task-too-large",
                actualBytes, maxBytes = CoordinationAsk.MaximumTaskBytes, hint = TaskLengthHint }));
        var (returnProvider, session) = CurrentSession(sessionId, sessionProvider);
        if (id is null) _local.RequireDistinctInbox((returnProvider, session));
        var checkout = GitSource();
        // An uncertain outcome names the id, so a retry with it returns the ask the service may already have taken.
        var askId = id ?? "ask-" + Guid.NewGuid().ToString("N");
        async Task<CoordinationWork> On(LedgerReadClient ledger, string? routedMachine) {
            var target = await SourceAsync(ledger, project, branch, commit, output, checkout, token).ConfigureAwait(false);
            var uploaded = images is { Length: > 0 } ? await UploadAsync(ledger, images, token).ConfigureAwait(false) : null;
            var command = new CoordinationAsk(askId, task, target.Project, target.Branch, target.Commit,
                returnProvider, session, routedMachine, provider, kind, capability, sessionAddress, continues, model, effort, output) {
                Fallback = fallback, DisplayTitle = displayTitle, Images = uploaded, PullRequest = pullRequest
            };
            return _local.SharedInbox((returnProvider, session))
                ? await ledger.RecoverAskAsync(command, token).ConfigureAwait(false)
                : await ledger.AskAsync(command, token).ConfigureAwait(false);
        }
        async Task<CoordinationWork> Checked() {
            try { return await RouteAsync(On, work => work with { Route = "local" }, id is null, machine, askId, token, continues).ConfigureAwait(false); }
            catch (CoordinationCommandRejectedException error) when (ModelRejection(error.ErrorCode) is not null) {
                throw new McpException(await ModelRejectionAsync(client, error.ErrorCode, machine, provider, model, effort, token, fallback).ConfigureAwait(false));
            }
        }
        return await Command(Checked(), askId, retried: id is not null).ConfigureAwait(false);
    }

    [McpServerTool(Name = "ask_preview", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Show what an ask with these options would get, without creating anything: the provider, machine, the exact model and " +
        "effort after policy routing and alias resolution, where each came from (ask, policy, policy-codex-default or client-default), " +
        "whether a reported model list confirmed them (check: verified or unverified) and the models the chosen provider offers on the machines " +
        "that could run it. Takes the same options as ask; task is optional, and images are not uploaded. An option the ask would reject is " +
        "rejected here the same way. request_status shows an ask already recorded.")]
    public async Task<CoordinationAskPreview> AskPreview(string? task = null, string? machine = null, string? provider = null,
        string? kind = null, string? capability = null, string? project = null, string? branch = null, string? commit = null,
        string? model = null, string? effort = null, string? output = null, string? continues = null,
        string? sessionId = null, string? sessionProvider = null, CancellationToken token = default,
        string? sessionAddress = null, string? displayTitle = null, string? pullRequest = null,
        [Description("Optional explicitly authorized alternative provider, model and effort for a named machine. Before first admission only, if the primary provider is unavailable. Omit for strict routing.")] ProviderFallback? fallback = null) {
        (string Provider, string SessionId) session;
        try { session = CurrentSession(sessionId, sessionProvider); }
        // A preview creates nothing, so it needs no return session; options that name one are still checked as ask checks them.
        catch (McpException error) when (error.Message.Contains("\"session-unknown\"", StringComparison.Ordinal)) {
            session = ("codex", "ask-preview");
        }
        var checkout = GitSource();
        var previewId = "preview-" + Guid.NewGuid().ToString("N");
        // Sent where the ask would go: the local store for a follow-up to a local ask, or when the Ledger can't be reached.
        async Task<CoordinationAskPreview> On(LedgerReadClient ledger, string? routedMachine) {
            var target = await SourceAsync(ledger, project, branch, commit, output, checkout, token).ConfigureAwait(false);
            return await ledger.PreviewAskAsync(new CoordinationAsk(previewId, string.IsNullOrWhiteSpace(task) ? "Preview." : task,
                target.Project, target.Branch, target.Commit, session.Provider, session.SessionId, routedMachine, provider, kind, capability,
                sessionAddress, continues, model, effort, output) { Fallback = fallback, DisplayTitle = displayTitle, PullRequest = pullRequest }, token).ConfigureAwait(false);
        }
        // A preview creates nothing, so an unreachable Ledger leaves nothing to retry or fall back to.
        try { return await RouteAsync(On, preview => preview, fresh: true, machine, previewId, token, continues, recoverable: false).ConfigureAwait(false); }
        catch (LedgerUnreachableException error) { throw Unreachable.Exception(error); }
        catch (CoordinationCommandRejectedException error) when (ModelRejection(error.ErrorCode) is not null) {
            throw new McpException(await ModelRejectionAsync(client, error.ErrorCode, machine, provider, model, effort, token, fallback).ConfigureAwait(false));
        } catch (CoordinationCommandRejectedException error) {
            throw new McpException(Hints.TryGetValue(error.ErrorCode, out var hint)
                ? JsonSerializer.Serialize(new { outcome = "rejected", error = error.ErrorCode, hint })
                : JsonSerializer.Serialize(new { outcome = "rejected", error = error.ErrorCode }));
        }
    }

    /// <summary>The project, branch and commit an ask is about. A bare project alias the Ledger confirms is this checkout's
    /// repository is read as this checkout, so its branch and commit fill in as for no project at all.</summary>
    private static async Task<(string Project, string Branch, string Commit)> SourceAsync(LedgerReadClient ledger, string? project,
        string? branch, string? commit, string? output, (string? Project, string? Branch, string? Commit) checkout, CancellationToken token) {
        if (project is not null && DeclarationValidation.Identifier(project) &&
            CoordinationProjects.RepositoryOwner(checkout.Project) is not null && (branch is null || commit is null)) {
            try {
                if (await ledger.IsCheckoutProjectAsync(project, checkout.Project!, token).ConfigureAwait(false)) project = checkout.Project;
            } catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound) {
                // Older writers cannot verify a bare alias. Keep the explicit-source rules for a different repository.
            }
        }
        return Source(project, branch, commit, output, () => checkout);
    }

    /// <summary>The field a model rejection is about, or null for any other rejection.</summary>
    internal static string? ModelRejection(string error) => error switch {
        "ask-model-unsupported" or "ask-fallback-model-unsupported" => "model",
        "ask-policy-model-unsupported" => "policy",
        "ask-effort-unsupported" or "ask-fallback-effort-unsupported" => "effort",
        _ => null
    };

    /// <summary>A model rejection with the models and efforts the machines that could run the ask offer, so the caller can
    /// pick one without another round trip. Without a catalog to read it falls back to the plain hint.</summary>
    internal static async Task<string> ModelRejectionAsync(LedgerReadClient ledger, string error, string? machine, string? provider,
        string? model, string? effort, CancellationToken token, ProviderFallback? fallback = null) {
        var field = ModelRejection(error)!;
        var alternate = error.StartsWith("ask-fallback-", StringComparison.Ordinal);
        if (alternate && fallback is not null)
            (provider, model, effort) = (fallback.Provider, fallback.Model, fallback.Effort);
        var rejectedField = alternate ? "fallback." + field : field == "policy" ? "model" : field;
        var hint = field switch {
            "model" when alternate => "Choose a fallback model from the alternative provider's choices.",
            "model" => "model is not one the target machine's client offers. Use an id or short name from choices, or omit model for the policy default.",
            "policy" => "The policy's default model for this kind of work is not one the target machine offers. Pass model from choices, " +
                "or change ask.models.<kind>.<provider>.model in the Ledger policy.",
            _ => "effort is not one the chosen model accepts on the target machine. Use one of the efforts listed with the model in choices."
        };
        try {
            var catalog = await ledger.AskModelsAsync(token).ConfigureAwait(false);
            var choices = catalog.Machines.Where(m => machine is null || m.Machine == machine)
                .SelectMany(m => m.Providers.Where(p => provider is null || p.Provider == provider)
                    .Select(p => new { machine = m.Machine, provider = p.Provider, defaultModel = p.DefaultModel,
                        models = p.Models.Select(x => new { id = x.Id, name = x.Name, efforts = x.Efforts }).ToArray() }))
                .ToArray();
            return JsonSerializer.Serialize(new { outcome = "rejected", error, field = rejectedField,
                requested = field == "effort" ? effort : model, hint, choices });
        } catch (Exception failure) when (failure is HttpRequestException or IOException or JsonException or
            InvalidDataException or TaskCanceledException or LedgerUnreachableException) {
            return JsonSerializer.Serialize(new { outcome = "rejected", error, field = rejectedField, requested = field == "effort" ? effort : model, hint });
        }
    }

    /// <summary>Sends an ask to the Ledger, or to this machine's local store: always when the local store already holds
    /// the id or the ask a follow-up continues, and for a new ask to this machine when the Ledger can't be reached. A retry whose id the local store
    /// doesn't hold goes only to the Ledger, because the Ledger may already have it, and one the local store can't say it
    /// doesn't hold goes nowhere: the error comes back for a later retry.</summary>
    /// <remarks>The local policy limits execution to this machine. Preserve the caller's selector for immutable retries after import.</remarks>
    internal async Task<T> RouteAsync<T>(Func<LedgerReadClient, string?, Task<T>> send, Func<T, T> local, bool fresh, string? machine,
        string askId, CancellationToken token, string? continues = null, bool recoverable = true) {
        // A retry goes where its id is; a new follow-up goes where the ask it continues is, since the Ledger can't continue
        // a local ask it hasn't imported.
        if ((fresh ? continues : askId) is { } owned && await _local.HolderAsync(owned, token).ConfigureAwait(false) is { } holder)
            return local(await send(holder.Client, machine).ConfigureAwait(false));
        try { return await send(client, machine).ConfigureAwait(false); }
        catch (LedgerUnreachableException error) when (fresh && _local.Current() is { } store && (machine is null || machine == store.MachineId)) {
            try { return local(await send(store.Client, machine).ConfigureAwait(false)); }
            // The agent isn't serving its store, or this machine can't run the ask: report the Ledger as unreachable.
            catch (LedgerUnreachableException) { throw Unreachable.Exception(error, recoverable ? askId : null, local: "local-store-unreachable"); }
            catch (CoordinationCommandRejectedException refused) { throw Unreachable.Exception(error, recoverable ? askId : null, local: refused.ErrorCode); }
        }
    }

    [McpServerTool(Name = "ask_images", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Download the images a result of your ask refers to (ledger-image:<id>) and return their local paths, to open or " +
        "view them. directory defaults to a ledger-images folder in the machine's task scratch (EVOTEC_SCRATCH_ROOT) or temp folder.")]
    public async Task<string[]> AskImages(string requestId, string? directory = null, CancellationToken token = default) {
        var ledger = await _local.ClientForAsync(requestId, client, token).ConfigureAwait(false);
        var result = await ledger.ResultContentAsync(requestId, token).ConfigureAwait(false);
        var ids = CoordinationImage.References(result.Content);
        if (ids.Length == 0) return [];
        var folder = directory ?? Path.Combine(Environment.GetEnvironmentVariable("EVOTEC_SCRATCH_ROOT") is { Length: > 0 } scratch
            ? scratch : Path.GetTempPath(), "ledger-images", requestId);
        var paths = new List<string>();
        foreach (var (image, index) in ids.Select((image, index) => (image, index)))
            paths.Add(await ledger.DownloadImageAsync(image, folder, token, (index + 1).ToString("00", System.Globalization.CultureInfo.InvariantCulture) + "-")
                .ConfigureAwait(false));
        return paths.ToArray();
    }

    /// <summary>Uploads the asker's image files and returns their ids. A missing, oversized or non-image file is rejected
    /// before anything is asked, naming the file.</summary>
    private static async Task<string[]> UploadAsync(LedgerReadClient client, string[] files, CancellationToken token) {
        static McpException Rejected(string error, string hint) => new(JsonSerializer.Serialize(new { outcome = "rejected", error, hint }));
        if (files.Length > CoordinationImage.MaximumPerMessage)
            throw Rejected("too-many-images", "Send at most " + CoordinationImage.MaximumPerMessage + " images with one ask.");
        var ids = new List<string>();
        foreach (var file in files) {
            var info = new FileInfo(file);
            if (!info.Exists) throw Rejected("image-not-found", file);
            if (info.Length is 0 or > CoordinationImage.MaximumBytes) throw Rejected("image-too-large", file + " is empty or larger than 8 MB.");
            var bytes = await File.ReadAllBytesAsync(info.FullName, token).ConfigureAwait(false);
            if (CoordinationImage.Sniff(bytes) is null) throw Rejected("image-type-unsupported", file + " is not a PNG, JPEG, WebP or GIF image.");
            var image = await client.UploadImageAsync(bytes, token).ConfigureAwait(false);
            if (!ids.Contains(image.Id)) ids.Add(image.Id);
        }
        return ids.ToArray();
    }

    /// <summary>Commit recorded when work in another repository isn't pinned: the helper uses the latest of the branch.</summary>
    internal const string Unpinned = "0000000000000000000000000000000000000000";

    /// <summary>Branch recorded when work in another repository names none: the helper uses its default branch.</summary>
    internal const string DefaultBranch = "HEAD";

    /// <summary>Where the work is. Without a project it's this session's checkout. A project names a repository by name,
    /// <c>owner/name</c> or URL; when that is another repository, this checkout's branch and commit don't apply, so the
    /// work runs on the given branch and commit or, unpinned, on the latest of its default branch. A review needs a commit.</summary>
    internal static (string Project, string Branch, string Commit) Source(string? project, string? branch, string? commit,
        string? output, Func<(string? Project, string? Branch, string? Commit)> checkout) {
        static McpException Rejected(string error, string hint) =>
            new(JsonSerializer.Serialize(new { outcome = "rejected", error, hint }));
        var named = project is null ? null : ProjectName(project);
        if (project is not null && named is null)
            throw Rejected("invalid-project", "Use an enrolled project ID or a GitHub owner/name.");
        var here = checkout();
        var current = here.Project;
        if (named is null || string.Equals(named, current, StringComparison.OrdinalIgnoreCase)) {
            current ??= named ?? throw Rejected("project-required",
                "This session isn't in a Git checkout with an origin remote. Pass project (and commit for a review).");
            return (current, branch ?? here.Branch ?? "main", commit ?? here.Commit ?? throw Rejected("commit-required",
                "This checkout has no commit. Pass commit."));
        }
        if (commit is null && output == "review")
            throw Rejected("commit-required", "A review of another repository needs the exact commit to review.");
        return (named, branch ?? DefaultBranch, commit ?? Unpinned);
    }

    internal static string? ProjectName(string value) {
        if (DeclarationValidation.Identifier(value)) return value;
        var name = value.Trim().TrimEnd('/');
        return CoordinationProjects.GitHubProject(name) ?? OriginProject(name);
    }

    internal static string? OriginProject(string? remote) => CoordinationProjects.GitHubOrigin(remote);

    [McpServerTool(Name = "wake", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Wake this session once, then end your turn; do not poll or watch. ci: \"owner/repo#123\" wakes it when the checks on that " +
        "pull request's current head pass, as soon as one of them fails, or when the pull request closes; afterMinutes wakes it after a delay. Give exactly one. " +
        "prompt is what you want to be told when it fires, such as the next step; the wake arrives as a new message with the reason first. " +
        "A newer ci wake for the same session and PR replaces an unsent one. Unsent check results follow new heads and retire on close. " +
        "A ci wake that waits past the policy's expiry " +
        "(72 hours by default) arrives saying it expired. Reuse the same id when retrying after an error. A Claude wake stays due " +
        "while its session is closed. An enrolled running Claude Code session can pick it up through its native hook. " +
        "A Claude app job shares its host inbox. Return follow-ups with the job result while it runs. " +
        "sessionId and the optional sessionAddress are as for ask.")]
    public Task<CoordinationWake> Wake(string prompt, string? ci = null, double? afterMinutes = null, string? id = null,
        string? sessionId = null, string? sessionProvider = null, string? sessionAddress = null, CancellationToken token = default) {
        var (provider, session) = CurrentSession(sessionId, sessionProvider);
        _local.RequireDistinctInbox((provider, session));
        string? repo = null;
        int? pr = null;
        if (ci is not null) {
            var hash = ci.LastIndexOf('#');
            if (hash <= 0 || !int.TryParse(ci[(hash + 1)..], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var number))
                throw new McpException("{\"outcome\":\"rejected\",\"error\":\"invalid-wake\"}");
            (repo, pr) = (ci[..hash], number);
        }
        var wakeId = id ?? "wake-" + Guid.NewGuid().ToString("N");
        return Command(client.WakeAsync(new CoordinationWakeRequest(wakeId, prompt, provider, session, sessionAddress, repo, pr, afterMinutes), token),
            wakeId, "wake", retried: id is not null);
    }

    [McpServerTool(Name = "wake_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one wake by id, including due time, a held or native-queue receipt, and evidence of turn start. A started turn can still be running.")]
    public async Task<object> WakeStatus(string id, CancellationToken token = default) {
        var wake = await Command(ReadLookup.FindAsync(client.WakeStatusAsync(id, token), "wake-not-found")).ConfigureAwait(false);
        if (wake is null) return ReadLookup.Missing(nameof(id), id);
        return new { wake.Id, wake.MachineId, wake.Provider, wake.SessionId, wake.State, wake.Repo, wake.Pr, wake.Outcome, wake.DueAtUtc, wake.ExpiresAtUtc, wake.ClosedAtUtc, wake.Delivery };
    }

    [McpServerTool(Name = "wake_cancel", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Cancel one of your wakes that has not been delivered yet.")]
    public Task<CoordinationWake> WakeCancel(string id, CancellationToken token = default) => Command(client.CancelWakeAsync(id, token));

    [McpServerTool(Name = "pr_watch", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Watch an enrolled project's PR. Action observe records decisions silently. Action attention wakes only for changed failures, conflicts or inline feedback. Both use fixed events. Action notify is the default. Action review schedules a local read-only review once per ready head and base. Reuse the same id after an uncertain registration.")]
    public Task<CoordinationPrWatch> WatchPullRequest(string id, string project, string repo, int number,
        string[]? events = null, string action = "notify", bool notifyOwnerOnBaseChange = false,
        string? sessionId = null, string? sessionProvider = null, string? sessionAddress = null, CancellationToken token = default) {
        if (action is not ("notify" or "review" or "attention" or "observe")) throw new ArgumentException("Use notify, observe, attention or review.");
        var (provider, session) = CurrentSession(sessionId, sessionProvider);
        if (action != "observe") _local.RequireDistinctInbox((provider, session));
        return Command(client.WatchPullRequestAsync(new(id, project, repo, number, provider, session, sessionAddress, events, action,
                NotifyOwnerOnBaseChange: notifyOwnerOnBaseChange), token),
            id, "pr_watch", retried: true);
    }

    [McpServerTool(Name = "pr_watch_merge", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description("Merge a pull request once it's ready, on a repository the writer is configured to merge. Use it only when the user asked for the merge. " +
        "expectedHead must be the full head you tested; the watch never retargets another commit, so a new push needs a new watch, which replaces this session's older ones for that pull request. The Ledger merges once " +
        "the checks pass, no review comment holds it and it has stayed so for the writer's quiet period. It replies to and resolves review comments " +
        "labelled P3, Minor, Trivial or Nitpick, and lists them in pr_watch_status as follow-ups; any other open comment holds the merge. Unless you " +
        "choose events, it wakes this session when a check fails, a conflict or a comment that holds the merge appears, or the pull request is merged or closed.")]
    public Task<CoordinationPrWatch> WatchPullRequestMerge(string id, string project, string repo, int number, string expectedHead,
        string? sessionId = null, string? sessionProvider = null, string? sessionAddress = null, CancellationToken token = default) {
        var (provider, session) = CurrentSession(sessionId, sessionProvider);
        _local.RequireDistinctInbox((provider, session));
        return Command(client.WatchPullRequestAsync(new(id, project, repo, number, provider, session, sessionAddress,
            Action: "merge", ExpectedHead: expectedHead), token), id, "pr_watch_merge", retried: true);
    }

    [McpServerTool(Name = "pr_watch_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read a PR subscription you registered and its latest observed head, base, and notification ID.")]
    public Task<object> PullRequestWatchStatus(string id, CancellationToken token = default) =>
        Command(ReadLookup.ReadAsync(client.PullRequestWatchStatusAsync(id, token), nameof(id), id, "pr-watch-not-found"));

    [McpServerTool(Name = "pr_watch_review", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Look up the review receipt recorded for an exact ready PR head and base. Any authorized project client can see the receipt; full result content follows the ask's visibility rules.")]
    public Task<PrWatchReviewLookup> PullRequestReviewStatus(string project, string repo, int number, string head, string baseCommit,
        CancellationToken token = default) =>
        Command(client.PullRequestReviewStatusAsync(project, repo, number, head, baseCommit, token));

    [McpServerTool(Name = "pr_watch_cancel", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Cancel a PR subscription you registered. A delivery that already started can still arrive.")]
    public Task<CoordinationPrWatch> CancelPullRequestWatch(string id, CancellationToken token = default) =>
        Command(client.CancelPullRequestWatchAsync(id, token));

    [McpServerTool(Name = "ask_answer", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Answer question number N of an ask you made. The answer goes back into the same helper session, which then continues.")]
    public Task<CoordinationQuestion> Answer(string requestId, int number, string answer, CancellationToken token = default) =>
        Command(AnswerAsync(requestId, number, answer, token));

    private async Task<CoordinationQuestion> AnswerAsync(string requestId, int number, string answer, CancellationToken token) =>
        await (await _local.ClientForAsync(requestId, client, token).ConfigureAwait(false))
            .AnswerAsync(requestId, number, new(answer), token).ConfigureAwait(false);

    [McpServerTool(Name = "ask_usage", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Tokens recorded for one ask (helper turns, wakes and deliveries), or totals for a UTC day (yyyy-MM-dd) when requestId is omitted.")]
    public async Task<object> Usage(string? requestId = null, string? date = null, CancellationToken token = default) =>
        requestId is not null ? await ReadLookup.ReadAsync(RequestUsageAsync(requestId, token), nameof(requestId), requestId).ConfigureAwait(false)
            : await client.UsageReportAsync(date is null ? DateOnly.FromDateTime(DateTime.UtcNow)
                : DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), token).ConfigureAwait(false);

    private async Task<CoordinationUsageView> RequestUsageAsync(string requestId, CancellationToken token) =>
        await (await _local.ClientForAsync(requestId, client, token).ConfigureAwait(false))
            .UsageAsync(requestId, token).ConfigureAwait(false);

    /// <summary>The session that launched this server: Codex sets CODEX_THREAD_ID and Claude Code CLAUDE_CODE_SESSION_ID.</summary>
    internal static (string Provider, string SessionId) CurrentSession(string? sessionId = null, string? sessionProvider = null,
        Func<string, string?>? environment = null) {
        environment ??= Environment.GetEnvironmentVariable;
        if (sessionId is { Length: > 0 }) {
            // The board and the working agreement write claude:<id> or codex:<id>; the prefix names the provider.
            var (named, bare) = CoordinationSessions.Split(sessionId);
            if (named is not null && sessionProvider is not null && !string.Equals(named, sessionProvider, StringComparison.OrdinalIgnoreCase))
                throw new McpException("{\"outcome\":\"rejected\",\"error\":\"session-provider-conflict\"}");
            sessionId = bare;
            var provider = named ?? sessionProvider ?? (environment("CLAUDECODE") is { Length: > 0 } ? "claude" : "codex");
            if (provider is not ("codex" or "claude")) throw new McpException("{\"outcome\":\"rejected\",\"error\":\"session-provider-unknown\"}");
            return (provider, provider == "codex" ? sessionId.ToLowerInvariant() : sessionId);
        }
        if (environment("CODEX_THREAD_ID") is { Length: > 0 } codex) return ("codex", codex.ToLowerInvariant());
        if (environment("CLAUDE_CODE_SESSION_ID") is { Length: > 0 } claude) return ("claude", claude);
        throw new McpException("{\"outcome\":\"rejected\",\"error\":\"session-unknown\"}");
    }

    private static (string? Project, string? Branch, string? Commit) GitSource() {
        var remote = Git("remote", "get-url", "origin");
        // Never infer an organization project from the name of a fork or a local remote.
        var project = OriginProject(remote);
        var branch = Git("rev-parse", "--abbrev-ref", "HEAD");
        return (project, branch is null or "HEAD" ? null : branch, Git("rev-parse", "HEAD"));
    }

    /// <summary>Runs git with its own stdin and both outputs drained, so it can neither read the MCP channel nor block on
    /// a full pipe; it is stopped after five seconds.</summary>
    private static string? Git(params string[] arguments) {
        try {
            var start = new ProcessStartInfo("git") {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null) return null;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000)) {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            var text = output.Wait(1000) ? output.Result.Trim() : "";
            return process.ExitCode == 0 && text.Length > 0 ? text : null;
        } catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    /// <summary>What to change for the rejections a caller can fix itself.</summary>
    private static readonly Dictionary<string, string> Hints = new(StringComparer.Ordinal) {
        ["ask-task-required"] = "Enter the task instructions.",
        ["ask-task-too-large"] = TaskLengthHint,
        ["long-task-brief-capacity"] = "Ledger is at its live long-brief storage limit. Retry when older work archives, or send a brief of up to 8,192 UTF-8 bytes with a file reference.",
        ["invalid-checkpoint-project"] = "project is a repository name such as CanopyX.",
        ["invalid-checkpoint-branch"] = "branch is a branch name of at most 200 characters.",
        ["invalid-checkpoint-commit"] = "commit is the full 40- or 64-character SHA, not a short one.",
        ["project-not-authorized"] = "This machine's sessions may not ask about that project. It has to be added to the Ledger's coordination configuration.",
        ["ask-model-unsupported"] = "model is not one the target machine's client offers. The models tool lists every machine's models.",
        ["ask-policy-model-unsupported"] = "The policy's default model for this kind of work is not offered on the target machine. Pass model, or change the policy.",
        ["ask-effort-unsupported"] = "effort is not one the chosen model accepts. The models tool lists each model's efforts.",
        ["ask-machine-unknown"] = "machine is one of the machines in the Ledger policy (the policy tool lists them).",
        ["ask-provider-unavailable"] = "No machine with that capability may start that provider. Omit provider or pick another machine.",
        ["ask-continues-running"] = "The earlier ask has not finished. request_status shows what it waits for: answer its question with " +
            "ask_answer, or wait for its result and continue it then.",
        ["ask-continues-unavailable"] = "continues names a finished ask made from this machine's sessions, and a follow-up that cannot " +
            "resume the same Codex helper needs that ask's result. Pick an ask with a result, or start a new ask."
    };

    private static async Task<T> Command<T>(Task<T> command, string? retryId = null, string tool = "ask", bool retried = false) {
        try { return await command.ConfigureAwait(false); }
        catch (LedgerUnreachableException error) { throw Unreachable.Exception(error, retryId, tool, retried); }
        catch (CoordinationCommandRejectedException error) {
            throw new McpException(Hints.TryGetValue(error.ErrorCode, out var hint)
                ? JsonSerializer.Serialize(new { outcome = "rejected", error = error.ErrorCode, hint })
                : JsonSerializer.Serialize(new { outcome = "rejected", error = error.ErrorCode }));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or HttpRequestException or TaskCanceledException) {
            throw new McpException(retryId is null ? "{\"outcome\":\"uncertain\"}"
                : JsonSerializer.Serialize(new { outcome = "uncertain", id = retryId, retry = "Call " + tool + " again with this id." }), error);
        }
    }
}
