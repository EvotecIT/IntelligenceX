namespace IntelligenceX.Ledger.Contracts;

public sealed partial class LedgerReadClient {
    /// <summary>Ask the local agent to confirm this signature belongs to the existing native session key.</summary>
    public Task<DiscussionProof> AttestDiscussionAsync(DiscussionCommand command, CancellationToken token = default) =>
        PostAsync("discussions/attest", command, LedgerReadJson.Default.DiscussionCommand, LedgerReadJson.Default.DiscussionProof, token);

    /// <summary>Send one signed proposal, response or participant lookup to the authoritative writer only.</summary>
    public Task<DiscussionResult> DiscussAsync(DiscussionCommand command, CancellationToken token = default) =>
        PostAsync("discussions", command, LedgerReadJson.Default.DiscussionCommand, LedgerReadJson.Default.DiscussionResult, token);
}
