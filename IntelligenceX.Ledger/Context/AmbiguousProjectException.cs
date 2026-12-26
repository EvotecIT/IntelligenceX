namespace IntelligenceX.Ledger.Context;

/// <summary>Several catalog entries share the requested repository. Select one by its exact ID.</summary>
public sealed class AmbiguousProjectException : InvalidOperationException {
    public AmbiguousProjectException() : base("Multiple projects match this repository. Use a catalog ID.") { }
}
