using System.Net;
using IntelligenceX.Ledger.Contracts;

namespace IntelligenceX.Ledger.Mcp;

/// <summary>Projects absent or caller-invisible records without hiding transport or authorization failures.</summary>
internal static class ReadLookup {
    internal static async Task<T?> FindAsync<T>(Task<T> read, string? missingCode = null) where T : class {
        try { return await read.ConfigureAwait(false); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound ||
            missingCode is not null && error is CoordinationCommandRejectedException rejected && rejected.ErrorCode == missingCode) {
            return null;
        }
    }

    internal static async Task<object> ReadAsync<T>(Task<T> read, string field, string id, string? missingCode = null) where T : class =>
        (object?)await FindAsync(read, missingCode).ConfigureAwait(false) ?? Missing(field, id);

    internal static object Missing(string field, string id) => new { state = "not-found", field, id };
}
