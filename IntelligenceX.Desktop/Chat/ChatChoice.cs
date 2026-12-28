using System.Security.Cryptography;
using System.Text;
using IntelligenceX.Chat.Client;
using IntelligenceX.Chat.Client.Launch;

namespace IntelligenceX.Desktop.Chat;

/// <summary>Where the answers come from.</summary>
internal enum ChatProvider { ChatGpt, Copilot, Local }

/// <summary>What a person picked for chat: the provider, the address of a model server, and the model.</summary>
/// <param name="Account">Which of several signed-in ChatGPT accounts.</param>
/// <param name="Effort">How long the model thinks; empty leaves it to the model.</param>
/// <param name="HasKey">The chat service keeps a key for this server.</param>
internal sealed record ChatChoice(ChatProvider Provider, string? Server = null, string? Model = null, string? Account = null, string? Effort = null, bool HasKey = false) {
    public bool IsLocal => Provider is ChatProvider.Local;

    public string Name => Provider switch {
        ChatProvider.ChatGpt => "ChatGPT",
        ChatProvider.Copilot => "GitHub Copilot",
        _ => LocalModelServers.All.FirstOrDefault(known => SameServer(known.BaseUrl))?.Name ?? (Uri.TryCreate(Server, UriKind.Absolute, out var server) ? server.Authority : "Your server")
    };

    /// <summary>Names who gets the questions, as it is stored with each answer.</summary>
    public string Source => !IsLocal ? Account is null ? Provider.ToString() : Provider + ":" + Account
        // The name of a server is the same in any case, but its path isn't: two paths can lead to different places.
        : "server:" + (Uri.TryCreate(Server, UriKind.Absolute, out var server) ? server.AbsoluteUri : Server)?.TrimEnd('/');

    private bool IsOnThisPc => IsLocal && Uri.TryCreate(Server, UriKind.Absolute, out var server) && server.IsLoopback;

    /// <summary>Whether an earlier answer may be shown to this provider: it wrote it itself, or it runs on this PC.</summary>
    public bool MaySee(string? source) => IsOnThisPc || source == Source
        // Chats from before accounts were told apart only name the provider.
        || Provider is ChatProvider.ChatGpt && source == nameof(ChatProvider.ChatGpt);

    public bool SameServer(string address) => string.Equals(Server?.TrimEnd('/'), address.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What to start the chat service with. The service keeps a key encrypted in a profile of its own. That profile is named after
    /// the address, so a key can only go to the server it was typed for. <paramref name="scope"/> keeps two copies of the app apart.
    /// </summary>
    public ChatServiceLaunchProfileOptions Launch(string scope = "desktop") => new() {
        LoadProfileName = HasKey && IsLocal ? KeyProfile(scope) : null, SaveProfileName = HasKey && IsLocal ? KeyProfile(scope) : null,
        OpenAIAccountId = Provider is ChatProvider.ChatGpt ? Account : null,
        Model = Model, OpenAITransport = Provider switch { ChatProvider.ChatGpt => "native", ChatProvider.Copilot => "copilot-native", _ => "compatible-http" },
        OpenAIBaseUrl = IsLocal ? Server : null, OpenAIAuthMode = IsLocal ? HasKey ? "bearer" : "none" : null,
        OpenAIAllowInsecureHttp = IsLocal && Uri.TryCreate(Server, UriKind.Absolute, out var server) && server.Scheme == Uri.UriSchemeHttp ? true : null
    };

    private string KeyProfile(string scope) => scope + "-server-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Source)))[..16].ToLowerInvariant();

    /// <summary>
    /// Reads an address a person typed. Questions and answers go there, so only a server on this PC may be reached without encryption.
    /// </summary>
    public static (string? Address, string Problem) ReadAddress(string? typed) {
        var text = (typed ?? "").Trim();
        if (text.Length == 0) return (null, "Type the address of the server.");
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var server) || server.Scheme is not ("http" or "https") || server.UserInfo.Length > 0 || server.Query.Length > 0)
            return (null, "That isn't a server address. It looks like http://127.0.0.1:8080.");
        if (server.Scheme == Uri.UriSchemeHttp && !server.IsLoopback) return (null, "A server on another PC needs an https address, so your questions stay private on the way.");
        return (server.AbsoluteUri.TrimEnd('/'), "");
    }
}
