namespace IntelligenceX.Ledger.Contracts;

/// <summary>How long a client waits for each step of a request. The product always uses <see cref="Default"/>. Tests pass
/// their own when a step's outcome matters and its speed on the computer running them does not, and replace the default in
/// a tool process they start.</summary>
internal sealed record LedgerTransportLimits {
    internal static LedgerTransportLimits Default { get; set; } = new();

    /// <summary>One request, from connecting to the end of its response.</summary>
    internal TimeSpan Request { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Opening the TCP connection to a writer with a single address. A host that is off often drops connection
    /// attempts silently, so this step fails as unreachable instead of running into the whole request's limit.</summary>
    internal TimeSpan Connect { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Opening the TCP connection to each address of a writer that has alternates.</summary>
    internal TimeSpan RouteConnect { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>TCP and TLS setup for each address of a writer that has alternates. Three attempts have to fit in
    /// <see cref="Request"/>, or the last address is never tried.</summary>
    internal TimeSpan RouteSetup { get; init; } = TimeSpan.FromSeconds(3);
}
