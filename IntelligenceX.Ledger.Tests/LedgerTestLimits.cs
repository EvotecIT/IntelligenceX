using System.Runtime.CompilerServices;
using IntelligenceX.Ledger.Contracts;
using IntelligenceX.Ledger.Reporting;

namespace IntelligenceX.Ledger.Tests;

internal static class LedgerTestLimits {
    [ModuleInitializer]
    internal static void LetGitTakeItsTime() => ArchiveCheckout.GitTimeout = Hang;

    /// <summary>Turns a test that would never finish into a failure. It says nothing about how fast anything should be, so
    /// it is far above what a slow computer needs. A test about a deadline sets that deadline itself.</summary>
    internal static readonly TimeSpan Hang = TimeSpan.FromMinutes(5);

    /// <summary>For tests about where a request goes. Connecting and TLS take as long as the computer needs, so only the
    /// address's own answer decides the route.</summary>
    internal static readonly LedgerTransportLimits Unhurried = new() {
        Request = Hang, Connect = Timeout.InfiniteTimeSpan, RouteConnect = Timeout.InfiniteTimeSpan, RouteSetup = Timeout.InfiniteTimeSpan
    };

    /// <summary>For tests about what the inbox hook collects, prints and records.</summary>
    internal static readonly LedgerInboxLimits UnhurriedInbox = new() {
        Collect = Hang, Stores = Hang, Wakes = Hang, Record = Hang, Transport = Unhurried
    };
}
