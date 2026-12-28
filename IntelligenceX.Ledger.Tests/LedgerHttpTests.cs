using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Context;
using IntelligenceX.Ledger.Hosting;
using IntelligenceX.Ledger.Mcp;
using IntelligenceX.Ledger.Reporting;
using Xunit;

namespace IntelligenceX.Ledger.Tests;

public sealed class LedgerHttpTests {
    [Fact]
    public async Task RealHostEnforcesTokenCapabilitiesAndRejectsPayloadFieldsBeforePersistence() {
        var directory = LedgerTestPaths.NewDirectory("http");
        Directory.CreateDirectory(directory);
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start(); var port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
        var source = Path.Combine(directory, "experiment.md");
        await File.WriteAllTextAsync(source, "# Rejected experiment\nBuffered encoding increased allocations and was rejected.");
        var catalog = Path.Combine(directory, "catalog.json");
        await File.WriteAllTextAsync(catalog, JsonSerializer.Serialize(new ProjectCatalog {
            ObservedAtUtc = DateTimeOffset.UtcNow,
            Projects = [new() { Id = "synthetic-project", Name = "Synthetic project", Repository = "example/project",
                Sources = [new() { Id = "synthetic-experiment", Title = "Synthetic experiment", Path = source,
                    SourceRef = "https://example.test/experiment", Outcome = "rejected" }] }]
        }, LedgerJson.Options));
        var settings = new LedgerSettings { DataDirectory = directory, Port = port,
            ProjectCatalogPath = catalog,
            ReadToken = new('r', 32), WriteToken = new('w', 32), ProjectEvidenceReporterId = "synthetic-reporter",
            ExpectedReporters = new() { ["synthetic-machine"] = ["synthetic-reporter"], ["synthetic-mac"] = ["synthetic-mac-reporter"] } };
        var config = Path.Combine(directory, "settings.json");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(settings, LedgerJson.Options));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(Program).Assembly.Location); start.ArgumentList.Add("serve");
        start.ArgumentList.Add("--config"); start.ArgumentList.Add(config);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        try {
            using var timeout = new CancellationTokenSource(LedgerTestLimits.Hang);
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/api/ledger/v1/"), Timeout = Timeout.InfiniteTimeSpan };
            HttpResponseMessage? ready = null;
            while (ready is null) {
                if (process.HasExited) throw new InvalidOperationException(await error);
                try { ready = await client.GetAsync("status", timeout.Token); }
                catch (HttpRequestException) { await Task.Delay(50, timeout.Token); }
            }
            using (ready) Assert.Equal(HttpStatusCode.Unauthorized, ready.StatusCode);
            client.DefaultRequestHeaders.Authorization = new("Bearer", settings.WriteToken);
            using (var denied = await client.GetAsync("status", timeout.Token)) Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            var observation = new LedgerEvent { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), Sequence = 1,
                ReporterId = "synthetic-reporter", MachineId = "synthetic-machine", ItemId = "synthetic-item", Provider = "codex",
                Source = "evidence", ObservedAtUtc = DateTimeOffset.UtcNow, Delivery = new("synthetic-delivery", "submitted", DateTimeOffset.UtcNow) };
            var serialized = JsonSerializer.Serialize(observation, LedgerJson.Options);
            var invalid = "[" + serialized[..^1] + ",\"secret\":\"synthetic-sentinel\"}]";
            using (var rejected = await client.PostAsync("events", new StringContent(invalid, Encoding.UTF8, "application/json"), timeout.Token))
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            var invalidWork = JsonSerializer.Serialize(new[] { observation with { Delivery = null, Work = new() { OpenPullRequests = null! } } }, LedgerJson.Options);
            using (var rejected = await client.PostAsync("events", new StringContent(invalidWork, Encoding.UTF8, "application/json"), timeout.Token))
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            using (var rejected = await client.PostAsJsonAsync("events", new[] { observation with { MachineId = null! } }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            var unbound = observation with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), Delivery = null, Declaration = new() {
                Id = "synthetic-declaration", EpisodeId = "synthetic-episode", Scope = new("synthetic-task", 1),
                Kind = "operation", CheckpointRef = "synthetic-checkpoint", ConditionRef = "synthetic-condition",
                NextActor = "worker", Blocking = true, RecordedAtUtc = observation.ObservedAtUtc, ReviewAfterUtc = observation.ObservedAtUtc.AddHours(1)
            } };
            using (var rejected = await client.PostAsJsonAsync("events", new[] { unbound }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            using (var accepted = await client.PostAsJsonAsync("events", new[] { observation }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            using (var replay = await client.PostAsJsonAsync("events", new[] { observation }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            using (var conflict = await client.PostAsJsonAsync("events", new[] { observation with { Sequence = 2 } }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ReadToken);
            using (var health = await client.GetAsync("health", timeout.Token)) {
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);
                using var body = JsonDocument.Parse(await health.Content.ReadAsStringAsync(timeout.Token));
                Assert.Equal("ok", body.RootElement.GetProperty("status").GetString());
            }
            using (var startup = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, StartupProgress.FileName), timeout.Token)))
                Assert.True(startup.RootElement.GetProperty("ready").GetBoolean());
            using var reader = new LedgerReadClient(new() { Endpoint = $"http://127.0.0.1:{port}/", ReadToken = settings.ReadToken }, LedgerTestLimits.Unhurried);
            Assert.Empty((await reader.WhoAsync("bench:synthetic", token: timeout.Token)).Leases);
            using (var denied = await client.PostAsJsonAsync("leases/acquire", new LeaseAcquire("bench:synthetic", "agent", "synthetic-machine", "benchmark", 600), timeout.Token))
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            using var leaseClient = LedgerReadClient.ForLeases(new() { Endpoint = $"http://127.0.0.1:{port}/", ReadToken = settings.ReadToken, WriteToken = settings.WriteToken }, LedgerTestLimits.Unhurried);
            var acquiredLease = await leaseClient.AcquireLeaseAsync(new("bench:synthetic", "agent", "synthetic-machine", "benchmark", 600), timeout.Token);
            Assert.True(acquiredLease.Ok);
            Assert.Equal(acquiredLease.Lease, Assert.Single((await reader.WhoAsync("bench:synthetic", token: timeout.Token)).Leases));
            var machineStatus = await reader.MachineStatusAsync("synthetic-machine", timeout.Token);
            Assert.Equal("not-enrolled", machineStatus.Reporter);
            Assert.Equal(1, machineStatus.TotalLeases);
            Assert.Empty((await reader.BudgetStatusAsync(timeout.Token)).Limits);
            Assert.True((await leaseClient.ReleaseLeaseAsync(new("bench:synthetic", acquiredLease.Lease!.LeaseId), timeout.Token)).Ok);
            Assert.Empty((await reader.WhoAsync("bench:synthetic", token: timeout.Token)).Leases);
            var project = await reader.ProjectAsync("synthetic-project", "buffered encoding", timeout.Token);
            var evidence = Assert.Single(project.Knowledge);
            Assert.Equal("rejected", evidence.Outcome);
            Assert.Equal("https://example.test/experiment", evidence.SourceRef);
            Assert.Contains("increased allocations", evidence.Excerpt);
            using (var denied = await client.PostAsJsonAsync("events", new[] { observation }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (var invalidQuery = await client.GetAsync("/api/coordination/v1/knowledge?project=synthetic-project&query=%3F%3F", timeout.Token))
                Assert.Equal(HttpStatusCode.BadRequest, invalidQuery.StatusCode);
            var work = await reader.WorkAsync(timeout.Token);
            Assert.Equal("synthetic-item", Assert.Single(work.Items).Item.Id);
            using var itemResponse = await client.GetAsync("items/synthetic-item", timeout.Token);
            itemResponse.EnsureSuccessStatusCode();
            using var item = JsonDocument.Parse(await itemResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal("stuck", item.RootElement.GetProperty("verdict").GetString());
            Assert.Equal("unknown", item.RootElement.GetProperty("deliveryStages").GetProperty("synthetic-delivery")
                .GetProperty("stages").GetProperty("started").GetProperty("knowledge").GetString());
            using var history = await client.GetAsync("items/synthetic-item/events", timeout.Token);
            using var events = JsonDocument.Parse(await history.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(1, events.RootElement.GetArrayLength());
            var large = observation with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), ItemId = "project-evidence", Delivery = null,
                GlobalWork = new(DateTimeOffset.UtcNow, Enumerable.Range(0, 10000).Select(i => "synthetic-" + i.ToString("D6") + new string('a', 48)).ToArray(), null, []) };
            var second = large with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid() };
            Assert.True(JsonSerializer.SerializeToUtf8Bytes(new[] { large, second }, LedgerJson.Options).Length > LedgerJson.MaximumBatchBytes);
            using var spool = new ReporterSpool(Path.Combine(directory, "outbox"), 3 * LedgerJson.MaximumBatchBytes);
            spool.Append(large); spool.Append(second);
            Assert.Single(spool.Pending());
            using var ingress = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            ingress.DefaultRequestHeaders.Authorization = new("Bearer", settings.WriteToken);
            await LocalReporter.DeliverAsync(ingress, spool, observation with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(),
                ItemId = "machine", Delivery = null, Heartbeat = true }, timeout.Token);
            Assert.Empty(spool.Pending());
            using var globalHistory = await client.GetAsync("items/project-evidence/events", timeout.Token);
            using var globalEvents = JsonDocument.Parse(await globalHistory.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(2, globalEvents.RootElement.GetArrayLength());
            var budgetScope = new TaskScope("synthetic-budget-task", 1);
            var budget = observation with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), ItemId = "synthetic-budget-item", Delivery = null,
                Control = new(budgetScope, "synthetic-budget", "budget", DateTimeOffset.UtcNow) };
            using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/events", new[] { budget }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            using (var status = await client.GetFromJsonAsync<JsonDocument>("status", timeout.Token))
                Assert.Equal(1, status!.RootElement.GetProperty("pausedCount").GetInt32());
            var refreshedWork = await FreshWorkAsync(reader, timeout.Token);
            Assert.Contains(refreshedWork.Items, row => row.Item.Id == "synthetic-budget-item");
            var workingOnly = await reader.WorkAsync(timeout.Token, "working", 1);
            Assert.Empty(workingOnly.Items);
            Assert.Equal(refreshedWork.Counts, workingOnly.Counts);
            var queued = budget with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), Control = null,
                Work = new() { Scope = budgetScope, QueuedInputs = 1, OldestQueuedAtUtc = DateTimeOffset.UtcNow } };
            using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/events", new[] { queued }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            using (var status = await client.GetFromJsonAsync<JsonDocument>("status", timeout.Token))
                Assert.Equal(1, status!.RootElement.GetProperty("pausedCount").GetInt32());
            var repositorySession = Guid.NewGuid();
            var repositoryEvent = observation with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), ItemId = "synthetic-repository-session", Delivery = null,
                Session = new() { SourceSessionId = repositorySession, TurnOpen = true, TurnId = "synthetic-repository-turn", LastActivityAtUtc = DateTimeOffset.UtcNow,
                    Repository = new("example/project", "feature/synthetic", directory, "Excel format performance", [], ["src/Cells.cs"], false, "main", "observed") } };
            using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/events", new[] { repositoryEvent }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            var repositoryActivity = await reader.RepoActivityAsync("example/project", timeout.Token);
            Assert.Equal(repositorySession.ToString(), Assert.Single(Assert.Single(repositoryActivity.Worktrees).Sessions).AgentId);
            var historicalSession = Guid.NewGuid();
            var historicalEvent = repositoryEvent with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), ItemId = "synthetic-historical-session",
                Session = repositoryEvent.Session! with { SourceSessionId = historicalSession, TurnOpen = false, LastActivityAtUtc = DateTimeOffset.UtcNow.AddHours(-3) } };
            using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/events", new[] { historicalEvent }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            Assert.Single(Assert.Single((await reader.RepoActivityAsync("example/project", timeout.Token)).Worktrees).Sessions);
            Assert.Equal(1, Assert.Single((await reader.RepoActivityAsync("example/project", timeout.Token, recent24h: true)).Worktrees).RecentSessionCount);
            Assert.Equal(2, Assert.Single((await reader.RepoActivityAsync("example/project", timeout.Token, recent24h: true, details: true)).Worktrees).Sessions.Length);
            Assert.Equal(2, Assert.Single((await reader.OverlapAsync("example/project", "feature/synthetic", token: timeout.Token, recent24h: true, details: true)).Matches).Worktree.Sessions.Length);
            var overlap = await reader.OverlapAsync("example/project", files: ["src/Cells.cs"], token: timeout.Token);
            Assert.Equal("conflict", overlap.Verdict);
            Assert.Contains("shared-changed-files", Assert.Single(overlap.Matches).Reasons);
            var uncovered = await reader.OverlapAsync("example/project", text: "unrelated workload", token: timeout.Token);
            Assert.Equal("possible", uncovered.Verdict);
            Assert.Contains("repository-metadata-unobserved:synthetic-mac", uncovered.Coverage);
            var macEvent = repositoryEvent with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), MachineId = "synthetic-mac",
                ReporterId = "synthetic-mac-reporter", ItemId = "synthetic-mac-session",
                Session = repositoryEvent.Session! with { SourceSessionId = Guid.NewGuid(), Repository = repositoryEvent.Session.Repository! with { Branch = "other" } } };
            using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/events", new[] { macEvent, macEvent with {
                EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), ItemId = "machine", Session = null, Heartbeat = true, ObservedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-20)
            } }, LedgerJson.Options, timeout.Token)) Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            var stale = await reader.OverlapAsync("example/project", text: "unrelated workload", token: timeout.Token);
            Assert.Equal("possible", stale.Verdict);
            Assert.Contains("reporter-silent:synthetic-mac", stale.Coverage);
            Assert.DoesNotContain("repository-metadata-unobserved:synthetic-mac", stale.Coverage);
            var probeAt = DateTimeOffset.UtcNow;
            var probeHealth = new ReporterHealth("synthetic-machine", "synthetic-reporter", "synthetic-probe", probeAt, [], Probe: new("available") {
                ObservedAtUtc = probeAt, SampledAtUtc = probeAt, CpuUse = .25, MemoryPressure = "warning", MemoryUsedBytes = 128,
                MemoryTotalBytes = 256, SwapUsedBytes = 64, Volumes = [new("/synthetic", 1024, 2048)], RunnerBusy = true, RunnerListening = true
            });
            var usageMinute = new DateTimeOffset(probeAt.Year, probeAt.Month, probeAt.Day, probeAt.Hour, probeAt.Minute, 0, TimeSpan.Zero);
            probeHealth = probeHealth with { GitHubUsage = [new("ledger-reporter", Guid.NewGuid(), [new(usageMinute, "core", 12, 40)],
                [new("core", 5000, 100, 4900, probeAt.AddMinutes(30), probeAt)])] };
            using (var rejected = await ingress.PostAsJsonAsync("api/ledger/v1/reporters/health", probeHealth with {
                GitHubUsage = [probeHealth.GitHubUsage[0] with { Component = "not a name" }] }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/reporters/health", probeHealth, LedgerJson.Options, timeout.Token)) Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            var auth = new AuthFact("github", "signed-in", probeAt) { Facts = new() { ["account"] = "synthetic", ["scopes"] = "repo, workflow" } };
            using (var rejected = await ingress.PostAsJsonAsync("api/ledger/v1/reporters/health", probeHealth with { Auth = [auth with { State = "maybe" }] },
                LedgerJson.Options, timeout.Token)) Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/reporters/health", probeHealth with { Auth = [auth] }, LedgerJson.Options, timeout.Token))
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            var authState = await reader.AuthStateAsync("synthetic-machine", token: timeout.Token);
            Assert.Equal("repo, workflow", Assert.Single(Assert.Single(authState.Machines).Providers).Facts!["scopes"]);
            var serviceHealth = await reader.HealthAsync(timeout.Token);
            Assert.Equal("ok", serviceHealth.Status);
            Assert.NotNull(serviceHealth.StartedAtUtc);
            var githubBudget = await reader.GitHubBudgetAsync(timeout.Token);
            Assert.Equal(("synthetic-machine", "ledger-reporter", 12), (githubBudget.Spenders[0].Machine, githubBudget.Spenders[0].Component, githubBudget.Spenders[0].ChargedLastHour));
            Assert.Equal(88, githubBudget.Windows.Single(w => w.ObservedBy == "synthetic-machine/ledger-reporter").Unattributed);
            var joined = await reader.MachineStatusAsync("synthetic-machine", timeout.Token);
            Assert.Equal("available", joined.Probe.State);
            Assert.Equal(.25, joined.Probe.CpuUse);
            Assert.Equal("warning", joined.Probe.MemoryPressure);
            Assert.True(joined.Probe.RunnerBusy);
            Assert.Equal("local-processes", joined.RunnerProbeScope);
            Assert.Equal(1024, Assert.Single(joined.Probe.Volumes!).FreeBytes);
            using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/reporters/health", probeHealth with { ObservedAtUtc = DateTimeOffset.UtcNow,
                Probe = new("unavailable", "pairing-pending") }, LedgerJson.Options, timeout.Token)) Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            var unpaired = await reader.MachineStatusAsync("synthetic-machine", timeout.Token);
            Assert.Equal("pairing-pending", unpaired.Probe.Reason);
            Assert.Equal(joined.LiveSessions, unpaired.LiveSessions);
            Assert.Null(unpaired.Probe.CpuUse);
            using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/reporters/health", probeHealth with { ObservedAtUtc = DateTimeOffset.UtcNow,
                Probe = new("available") { CpuUse = 2 } }, LedgerJson.Options, timeout.Token)) Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            var invalidSource = await reader.MachineStatusAsync("synthetic-machine", timeout.Token);
            Assert.Equal("healthy", invalidSource.Reporter);
            Assert.Equal("invalid-source-data", invalidSource.Probe.Reason);

            await VerifyOpenWorkAsync(client, ingress, reader, repositoryEvent, macEvent, timeout.Token);
        } finally {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            await Task.WhenAll(output, error);
            await LedgerTestPaths.DeleteServedDirectoryAsync(directory);
        }
    }

    /// <summary>The service answers with the previous view when a refresh is slow, and says so. Reads until a view was
    /// built after this call, even when a next refresh is already running.</summary>
    internal static async Task<LedgerWorkView> FreshWorkAsync(LedgerReadClient reader, CancellationToken token) {
        var started = DateTimeOffset.UtcNow;
        while (true) {
            var view = await reader.WorkAsync(token);
            if (view.AsOfUtc >= started || !view.Coverage.Contains("work-view-cache:previous-view-while-refreshing")) return view;
            await Task.Delay(50, token);
        }
    }

    private static async Task VerifyOpenWorkAsync(HttpClient client, HttpClient ingress, LedgerReadClient reader,
        LedgerEvent pc, LedgerEvent mac, CancellationToken token) {
        var now = DateTimeOffset.UtcNow;
        LedgerEvent Ended(LedgerEvent source, string id, int ageDays, bool archived = false, bool limited = false) =>
            source with { EventId = Guid.NewGuid(), Epoch = Guid.NewGuid(), ItemId = id, ObservedAtUtc = now,
                Session = new() { SourceSessionId = Guid.NewGuid(), TurnOpen = false, Outcome = limited ? "failed" : "completed",
                    Archived = archived, ArchiveObservedAtUtc = now, UsageLimit = limited,
                    TurnEndedAtUtc = now.AddDays(-ageDays), LastActivityAtUtc = now.AddDays(-ageDays) } };
        LedgerEvent NoFollowUp(LedgerEvent source) => source with { EventId = Guid.NewGuid(), Sequence = source.Sequence + 1,
            Session = null, Work = new() { ActiveClaim = false, PullRequestsKnown = true, ClaimsAtUtc = now, PullRequestsAtUtc = now } };
        var newest = Ended(mac, "open-newer", 1);
        var older = Ended(pc, "open-older", 6);
        var outsideWindow = Ended(pc, "open-too-old", 8);
        var archivedSession = Ended(mac, "completed-archived", 0, archived: true);
        var stopped = Ended(pc, "stopped-at-limit", 3, limited: true);
        using (var accepted = await ingress.PostAsJsonAsync("api/ledger/v1/events",
            new[] { newest, older, outsideWindow, archivedSession, stopped, NoFollowUp(newest), NoFollowUp(older) }, LedgerJson.Options, token))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        using var defaultView = await client.GetFromJsonAsync<JsonDocument>("work", token);
        Assert.False(defaultView!.RootElement.TryGetProperty("openCount", out _));
        var current = await FreshWorkAsync(reader, token);
        Assert.DoesNotContain(current.Items, row => row.Item.Id == newest.ItemId || row.Item.Id == older.ItemId);
        var limit = Assert.Single(current.Items, row => row.Item.Id == stopped.ItemId).Item;
        Assert.Equal(("stuck", "usage-limit", new UsageLimitView(stopped.Session!.TurnEndedAtUtc!.Value, null, false)),
            (limit.Verdict, limit.ReasonCode, limit.UsageLimit));
        Assert.False(limit.Availability!.UsageLimited);

        var combined = await reader.WorkAsync(token, verdict: null, limit: 200, includeOpen: true);
        Assert.Equal(current.Counts, combined.Counts);
        Assert.Equal(2, combined.OpenCount);
        Assert.Equal(new[] { newest.ItemId, older.ItemId }, combined.Items.Where(row => row.Open).Select(row => row.Item.Id));
        var bounded = await reader.WorkAsync(token, verdict: "done", limit: 1, includeOpen: true);
        Assert.Equal(2, bounded.OpenCount);
        Assert.True(bounded.Truncated);
        var idle = Assert.Single(bounded.Items, row => row.Open);
        Assert.Equal((newest.ItemId, "done", "idle", newest.Session!.LastActivityAtUtc),
            (idle.Item.Id, idle.Item.Verdict, idle.Item.ReasonCode, idle.Item.Session!.LastActivityAtUtc));

        var mcp = await new LedgerTools(reader).WorkStatus("done", token, includeOpen: true);
        Assert.Equal(2, mcp.OpenCount);
        Assert.Equal(newest.Session.LastActivityAtUtc, mcp.Items.First(row => row.Open).Session!.LastActivityAtUtc);
    }
}
