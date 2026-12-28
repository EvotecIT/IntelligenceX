using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Tests;

/// <summary>.NET runs this in the MCP server that a test starts, before the server's own code. The name and the missing
/// namespace are fixed by .NET. Only the time limits change, so a slow computer can't fail a test of what a tool does.</summary>
internal static class StartupHook {
    public static void Initialize() => LedgerTransportLimits.Default = LedgerTestLimits.Unhurried;
}
