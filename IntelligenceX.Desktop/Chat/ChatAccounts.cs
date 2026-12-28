using IntelligenceX.Copilot.Native;
using IntelligenceX.OpenAI.Auth;

namespace IntelligenceX.Desktop.Chat;

/// <summary>The accounts that signed in on this PC. Only the service finds out whether a sign-in still works.</summary>
internal static class ChatAccounts {
    public static async Task<IReadOnlyList<ChatAccount>> ReadAsync(ChatProvider provider) {
        try {
            return (await new FileAuthBundleStore().ListAsync(provider is ChatProvider.Copilot ? CopilotNativeAuthentication.Provider : OpenAICodexDefaults.Provider)).Select(Read).ToArray();
        } catch (Exception error) when (error is not OutOfMemoryException) { DeskLog.Write("Saved sign-ins not read: " + error.Message); return []; }
    }

    private static ChatAccount Read(AuthBundle bundle) => bundle.Provider != OpenAICodexDefaults.Provider ? new(bundle.AccountId) : new(
        bundle.AccountId ?? JwtDecoder.TryGetAccountId(bundle.AccessToken),
        (bundle.IdToken is { } id ? JwtDecoder.TryGetEmail(id) : null) ?? JwtDecoder.TryGetEmail(bundle.AccessToken) ?? "",
        JwtDecoder.TryGetPlanType(bundle.AccessToken) ?? "");
}
