using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net.Http;
using System.Text.Json;
using IntelligenceX.Ledger.Contracts;
using ModelContextProtocol.Server;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Reports problems with the Ledger itself, so they reach an issue instead of a workaround.</summary>
[McpServerToolType]
public sealed class ProblemTools(LedgerReadClient client) {
    [McpServerTool(Name = "ledger_report", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Report a problem with the Ledger itself, once, then carry on with the task another way. kind: failure (a Ledger tool " +
        "errored or crashed), wrong-answer (a result that contradicts GitHub or the machine), or missing (the task needed something no " +
        "Ledger tool offers). tool: the Ledger tool involved, or the closest one for missing. summary: one line saying what went wrong or " +
        "what is missing; detail: what you called with which arguments, what you expected and what came back. The writer files each " +
        "distinct problem as a public GitHub issue and counts repeats. The summary goes into that issue, so leave credentials, private " +
        "paths, machine names, session ids and customer names out of it; the detail stays in the Ledger. Failures of these tools are already reported automatically; use this for wrong answers, missing " +
        "capabilities and failures of the other Ledger tools.")]
    public Task<LedgerProblemView> LedgerReport(string tool, string kind, string summary, string? detail = null, CancellationToken token = default) =>
        client.ReportProblemAsync(new LedgerProblemReport(tool, kind, summary, detail), token);

    private static readonly ConcurrentDictionary<string, byte> Reported = new(StringComparer.Ordinal);

    /// <summary>Reports a tool failure that points at the Ledger rather than the caller: a server error or a response the
    /// client could not read. Only the tool and the kind of failure are sent, never its message or arguments, and each
    /// distinct failure only once per process. Reporting never changes what the failing call returns.</summary>
    internal static void ReportFailure(LedgerReadClient client, string tool, Exception error) {
        if (Describe(error) is not { } summary || !Reported.TryAdd(tool + "\n" + summary, 0)) return;
        _ = Task.Run(async () => {
            try {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await client.ReportProblemAsync(new LedgerProblemReport(tool, "failure", summary, Automatic: true), deadline.Token)
                    .ConfigureAwait(false);
            } catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException or JsonException or
                InvalidDataException or LedgerUnreachableException or CoordinationCommandRejectedException) {
                // The Ledger couldn't take the report either; the failing call already told the session.
            }
        });
    }

    internal static string? Describe(Exception error) => error switch {
        HttpRequestException { StatusCode: { } status } when (int)status >= 500 => "The Ledger answered HTTP " + (int)status + ".",
        JsonException => "The Ledger's answer could not be read.",
        InvalidDataException data when data.Data.Contains(LedgerReadClient.UnreadableResponseKey) => "The Ledger's answer could not be read.",
        _ => null
    };
}
