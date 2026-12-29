using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Coordination;
using IntelligenceX.Telemetry.Agents;

namespace IntelligenceX.Ledger.Reporting;

internal sealed partial class ScratchCleanupStore {
    private static readonly TimeSpan ReviewAge = TimeSpan.FromDays(7);
    private const int PageSize = 25;
    private const int MaximumEntries = 100_000;

    internal static ScratchOwner? NativeOwner() => NativeOwner(Environment.GetEnvironmentVariable("CODEX_THREAD_ID"),
        Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID"));

    internal static ScratchOwner? NativeOwner(string? codex, string? claude) {
        if (codex == "") codex = null;
        if (claude == "") claude = null;
        return (codex is null) != (claude is null) && Guid.TryParseExact(codex ?? claude, "D", out var id) && id != Guid.Empty
            ? new(codex is null ? "claude" : "codex", id) : null;
    }

    private static Guid AllocationId(ScratchOwner owner, Guid operation) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"scratch:{owner.Provider}:{owner.SessionId:N}:{operation:N}")).AsSpan(0, 16));

    private static ScratchCleanupReceipt Owned(ScratchCleanupReceipt ticket, ScratchOwner? owner) =>
        owner is null || ticket.Owner == owner ? ticket : throw new InvalidDataException("cleanup-ticket-not-found");

    internal IResult Execute(ScratchCommand command, CoordinationPrincipal caller, CancellationToken token) {
        if (caller.Role != "client" || caller.RequesterId != null || caller.MachineId != settings.MachineId)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (command.Owner is not { Provider: "codex" or "claude" } owner || owner.SessionId == Guid.Empty)
            return Results.BadRequest();
        try {
            if (command is { Action: "list", Id: null, OperationId: null }) {
                return Results.Ok(Page(owner, command.After, token));
            }
            if (command.After != null) return Results.BadRequest();
            ScratchCleanupReceipt receipt;
            if (command is { Action: "allocate", OperationId: Guid operation, Id: null } && operation != Guid.Empty)
                receipt = Allocate(owner, operation);
            else if (command is { Action: "status" or "delete" or "cancel", Id: Guid id, OperationId: null } && id != Guid.Empty) {
                if (!File.Exists(Ticket(id))) return Results.NotFound();
                receipt = Apply(id, command.Action, owner);
            } else return Results.BadRequest();
            return Results.Ok(new ScratchResult([TicketView(receipt)]));
        } catch (InvalidDataException) {
            return Results.Conflict(new { error = "scratch-ticket-unavailable" });
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) {
            return Results.Conflict(new { error = "scratch-storage-unavailable" });
        }
    }

    private static string Guidance(string? reason, string fallback) => reason switch {
        "path-identity-unconfirmed" or "scratch-identity-changed" or "claim-not-confirmed" or "removal-unconfirmed" =>
            "Preserve both the original and .retiring paths. Verify ownership and the allocation marker before retrying.",
        "git-checkout-present" => "Keep the checkout. Run cleanup inspect with the ticket ID and verify ownership and unpublished work before deletion.",
        "linked-content" => "Inspect links without following them. Preserve their targets and verify ownership before retrying.",
        "measurement-limit" => "The inventory scan reached its entry limit. Check this ticket separately before cleanup.",
        "measurement-denied" => "Check access to the allocated directory before relying on its contents.",
        "measurement-unavailable" => "Inspect the allocated directory and its marker before using it or requesting removal.",
        _ => fallback
    };

    private static ScratchTicket TicketView(ScratchCleanupReceipt receipt) => new(receipt.Id, receipt.Machine, receipt.Path,
        receipt.State, receipt.Next, receipt.Reason, receipt.Owner, receipt.CreatedUtc);

    // Page current receipt metadata. Never walk scratch trees on the MCP request path.
    internal ScratchResult Page(ScratchOwner owner, Guid? after, CancellationToken token) {
        var snapshot = settings.Scratch.Latest;
        if (snapshot?.Summary is { } sample && DateTimeOffset.UtcNow - sample.ObservedAtUtc >= TimeSpan.FromMinutes(15))
            snapshot = null;
        var items = new List<ScratchTicket>();
        var state = ArchiveCleanupStore.PathState(_jobs);
        if (state == "absent") return new([], snapshot?.Summary);
        if (state != "directory-present") throw new InvalidDataException("unsafe-cleanup-root");
        var ids = Directory.EnumerateFiles(_jobs, "*.json")
            .Select(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f), "N", out var id) ? id : Guid.Empty)
            .Where(id => id.CompareTo(after ?? Guid.Empty) > 0).Order();
        foreach (var id in ids) {
            token.ThrowIfCancellationRequested();
            var ticket = Read(id);
            if (ticket.Owner != owner || ticket.State == "deleted") continue;
            if (items.Count == PageSize) return new(items.ToArray(), snapshot?.Summary, items[^1].Id);
            var prior = snapshot?.Items.FirstOrDefault(t => t.Id == id && t.State == ticket.State && t.Owner == owner);
            items.Add(TicketView(ticket) with {
                Bytes = prior?.Bytes, LastWriteUtc = prior?.LastWriteUtc, Review = prior?.Review ?? false,
                MeasurementIssue = prior?.MeasurementIssue, Next = Guidance(ticket.Reason ?? prior?.MeasurementIssue, ticket.Next)
            });
        }
        return new(items.ToArray(), snapshot?.Summary);
    }

    internal ScratchResult Inventory(DateTimeOffset now, CancellationToken token) {
        var items = new List<ScratchTicket>();
        int incomplete = 0, remaining = MaximumEntries;
        var state = ArchiveCleanupStore.PathState(_jobs);
        if (state == "directory-present") {
            foreach (var file in Directory.EnumerateFiles(_jobs, "*.json")) {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
                try {
                    var ticket = TicketView(Read(id));
                    if (ticket.State == "deleted") continue;
                    if (ticket.State is "allocated" or "cancelled") {
                        try {
                            var budget = remaining;
                            using var scan = CancellationTokenSource.CreateLinkedTokenSource(token);
                            var readToken = scan.Token;
                            var current = ticket;
                            (long, DateTimeOffset)? measured;
                            try {
                                measured = MacVolumeScan.Read<(long, DateTimeOffset)?>(ticket.Path,
                                    () => Measure(current, ref budget, readToken), null, TimeSpan.FromSeconds(15));
                            } finally {
                                scan.Cancel();
                                remaining = Volatile.Read(ref budget);
                            }
                            if (measured is null) throw new IOException(MacVolumeScan.Unresponsive(current.Path)
                                ? "drive-not-responding" : "measurement-unavailable");
                            var (bytes, last) = measured.Value;
                            ticket = ticket with { Bytes = bytes, LastWriteUtc = last, Review = ticket.State == "allocated" && now - last >= ReviewAge };
                        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException) {
                            incomplete++;
                            var reason = e switch {
                                InvalidDataException { Message: "git-checkout-present" or "linked-content" or
                                    "path-identity-unconfirmed" or "scratch-identity-changed" or "measurement-limit" } => e.Message,
                                IOException { Message: "drive-not-responding" } => e.Message,
                                UnauthorizedAccessException => "measurement-denied",
                                _ => "measurement-unavailable"
                            };
                            ticket = ticket with { MeasurementIssue = reason, Next = Guidance(reason, ticket.Next) };
                        }
                    }
                    items.Add(ticket);
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) {
                    incomplete++;
                }
            }
        } else if (state != "absent") incomplete++;
        var review = items.Where(t => t.Review).ToArray();
        return new(items.ToArray(), new(now, items.Count(t => t.State == "allocated"),
            items.Count(t => t.State is "temporary" or "temporary-claim" or "queued" or "claiming" or "deleting" or "finalizing"),
            items.Count(t => t.State == "allocating" || t.State.StartsWith("held", StringComparison.Ordinal)), items.Count(t => t.State == "cancelled"),
            review.Length, review.Aggregate(0L, (total, t) => total + Math.Min(long.MaxValue - total, t.Bytes ?? 0)), incomplete));
    }

    internal ScratchCleanupReceipt ReleaseTemporary(Guid id, ScratchOwner owner) {
        using var locked = Lock(id);
        var job = Owned(Read(id), owner);
        if (job.State != "allocated") return job;
        try {
            var stamp = TemporaryStamp(job, job.Path, CancellationToken.None);
            return Save(job with { State = "temporary", TemporaryStamp = stamp, Next = "Check cleanup status after the next sweep." });
        } catch (Exception error) when (Unreadable(error) || error is OverflowException) {
            var reason = error is InvalidDataException ? error.Message : "measurement-unavailable";
            return Save(job with { State = "held", Reason = reason, Next = Guidance(reason, "Inspect this ticket before cleanup.") });
        }
    }

    private static string TemporaryStamp(ScratchCleanupReceipt job, string path, CancellationToken token) {
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(token);
        var readToken = scan.Token;
        try {
            return MacVolumeScan.Read<string?>(path, () => {
                var budget = MaximumEntries;
                var entries = new List<string>();
                Measure(TicketView(job) with { Path = path }, ref budget, readToken, entries);
                entries.Sort(StringComparer.Ordinal);
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\0", entries))));
            }, null, TimeSpan.FromSeconds(15)) ?? throw new InvalidDataException("temporary-scan-unavailable");
        } catch (Exception e) when (Unreadable(e) && e is not InvalidDataException || e is OverflowException) {
            throw new InvalidDataException("temporary-scan-unavailable", e);
        } finally { scan.Cancel(); }
    }

    private static (long Bytes, DateTimeOffset Latest) Measure(ScratchTicket ticket, ref int remaining, CancellationToken token, List<string>? stamp = null) {
        CheckDirectory(ticket.Path, background: true);
        VerifyMarker(ticket.Path, ticket.Id, background: true);
        long bytes = 0;
        var last = ticket.CreatedUtc ?? DateTimeOffset.MinValue;
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((ticket.Path, 0));
        while (pending.TryPop(out var dir)) {
            token.ThrowIfCancellationRequested();
            CheckDirectory(dir.Path, background: true);
            var folder = new DirectoryInfo(dir.Path);
            if (folder.LastWriteTimeUtc > last) last = folder.LastWriteTimeUtc;
            foreach (var entry in folder.EnumerateFileSystemInfos()) {
                token.ThrowIfCancellationRequested();
                if (--remaining < 0) throw new InvalidDataException("measurement-limit");
                if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("git-checkout-present");
                if (stamp != null) {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("linked-content");
                    var size = entry is FileInfo file ? file.Length : -1;
                    stamp.Add($"{size}:{entry.LastWriteTimeUtc.Ticks}:{Path.GetRelativePath(ticket.Path, entry.FullName)}");
                }
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) {
                    if (!InternalLink(entry, ticket.Path, background: true)) throw new InvalidDataException("linked-content");
                    if (entry.LastWriteTimeUtc > last) last = entry.LastWriteTimeUtc;
                    continue;
                }
                if (entry.LastWriteTimeUtc > last) last = entry.LastWriteTimeUtc;
                if (entry is DirectoryInfo) pending.Push((entry.FullName, dir.Depth + 1));
                else if (dir.Depth != 0 || entry.Name != Marker) bytes = checked(bytes + ((FileInfo)entry).Length);
            }
        }
        VerifyMarker(ticket.Path, ticket.Id, background: true);
        return (bytes, last);
    }
}
