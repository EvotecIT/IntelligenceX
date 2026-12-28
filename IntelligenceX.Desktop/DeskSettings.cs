using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DesktopForgeX;
using DesktopForgeX.Shell;
using DesktopForgeX.Theming;
using IntelligenceX.Desktop.Chat;

namespace IntelligenceX.Desktop;

internal enum NotchEdge { Top, Left, Right }
internal enum NotchStyle { Summary, Rings }

/// <summary>Everything a person can change. The file is optional: each missing value keeps its default.</summary>
internal sealed record DeskSettings {
    /// <summary>Uses that are switched off, by <see cref="UseCase.Id"/>.</summary>
    public string[] Off { get; init; } = [];
    public bool ShowNotch { get; init; } = true;
    public NotchEdge Edge { get; init; } = NotchEdge.Top;
    public NotchStyle Style { get; init; } = NotchStyle.Summary;
    /// <summary>Rings on the closed notch in <see cref="NotchStyle.Rings"/>; the rest become "+N".</summary>
    public int MaxRings { get; init; } = 4;
    /// <summary>Requests listed in the glance panel; the rest are counted.</summary>
    public int GlanceNeeds { get; init; } = 3;
    /// <summary>Limits shown in the glance panel and on the Agents page.</summary>
    public int GlanceLimits { get; init; } = 4;
    public double WarnPercent { get; init; } = 60;
    public double BadPercent { get; init; } = 90;
    /// <summary>Requests older than this are folded away.</summary>
    public int FreshDays { get; init; } = 7;
    /// <summary>Ask the providers for limits with the sign-ins on this PC.</summary>
    public bool ReadProviderLimits { get; init; }
    public string[] LimitProviders { get; init; } = ["codex", "claude", "copilot"];
    /// <summary>Ledger read settings; empty uses the installed ones when they exist.</summary>
    public string? LedgerConfig { get; init; }

    /// <summary>Where chat gets its answers. Empty until someone picks a provider.</summary>
    public ChatProvider? ChatProvider { get; init; }
    /// <summary>Model to ask for; empty picks one the provider offers.</summary>
    public string? ChatModel { get; init; }
    /// <summary>Address of a model server that speaks the OpenAI protocol, for <see cref="Chat.ChatProvider.Local"/>.</summary>
    public string? ChatServer { get; init; }

    /// <summary>Send system notifications while the window isn't in front.</summary>
    public bool Notify { get; init; } = true;

    /// <summary>Which of several ChatGPT accounts to use.</summary>
    public string? ChatAccount { get; init; }
    /// <summary>How long the model thinks before it answers; empty leaves it to the model.</summary>
    public string? ChatEffort { get; init; }
    /// <summary>Servers the chat service keeps a key for. The keys themselves are never in this file.</summary>
    public string[] ChatKeyServers { get; init; } = [];

    public ThemeMode Theme { get; init; }
    public Density Size { get; init; }
    /// <summary>Where the window was closed; empty before that.</summary>
    public WindowPlacement? Window { get; init; }
    /// <summary>The commands the palette was used for last.</summary>
    public string[] Recent { get; init; } = [];

    /// <summary>Reads through reflection: code generated for init-only properties would replace a default whenever the file doesn't name it.</summary>
    public static JsonTypeInfo<DeskSettings> TypeInfo { get; } = (JsonTypeInfo<DeskSettings>)new JsonSerializerOptions {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }, TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    }.GetTypeInfo(typeof(DeskSettings));

    /// <summary>Whether a use is on.</summary>
    public bool Uses(UseCase use) => !Off.Contains(use.Id, StringComparer.OrdinalIgnoreCase);

    public DeskSettings With(UseCase use, bool on) => on == Uses(use) ? this
        : this with { Off = on ? [.. Off.Where(id => !string.Equals(id, use.Id, StringComparison.OrdinalIgnoreCase))] : [.. Off, use.Id] };

    /// <summary>What was picked for chat, or null when nothing usable was.</summary>
    public ChatChoice? Choice() => (ChatProvider, ChatServer) switch {
        (Chat.ChatProvider.Local or null, { Length: > 0 } server) => ChatChoice.ReadAddress(server).Address is { } address ? new ChatChoice(Chat.ChatProvider.Local, address, ChatModel, Effort: ChatEffort) is var choice ? choice with { HasKey = HasKey(choice.Source) } : null : null,
        (Chat.ChatProvider.Local or null, _) => null,
        ({ } provider, _) => new(provider, null, ChatModel, provider is Chat.ChatProvider.ChatGpt ? ChatAccount : null, ChatEffort)
    };

    public bool HasKey(string server) => ChatKeyServers.Contains(server, StringComparer.Ordinal);

    public DeskSettings With(ChatChoice choice) => this with { ChatProvider = choice.Provider, ChatServer = choice.Server, ChatModel = choice.Model, ChatAccount = choice.Account, ChatEffort = choice.Effort,
        ChatKeyServers = !choice.IsLocal || choice.HasKey == HasKey(choice.Source) ? ChatKeyServers : choice.HasKey ? [.. ChatKeyServers, choice.Source] : ChatKeyServers.Where(server => server != choice.Source).ToArray() };

    /// <summary>Keeps a hand-edited file from producing a layout that can't be drawn.</summary>
    public DeskSettings Bounded() => this with {
        MaxRings = Math.Clamp(MaxRings, 1, 8), GlanceNeeds = Math.Clamp(GlanceNeeds, 1, 6), GlanceLimits = Math.Clamp(GlanceLimits, 1, 6),
        FreshDays = Math.Clamp(FreshDays, 1, 90), LimitProviders = LimitProviders ?? [], Off = Off ?? [], Recent = Recent ?? [], ChatKeyServers = ChatKeyServers ?? []
    };
}

/// <summary>The app's own folder and its files.</summary>
internal sealed record DeskPaths(string Directory) {
    public string Settings => Path.Combine(Directory, "settings.json");
    public string Log => Path.Combine(Directory, "desktop.log");
    public string WorkCache => Path.Combine(Directory, "work-cache.db");
    public string Chats => Path.Combine(Directory, "chats");

    /// <summary>The name under which the chat service keeps its own state. Another data folder gets another one, so two copies don't mix.</summary>
    public string ServiceState => Name(Directory) is var name && name == Name(Default().Directory) ? "desktop"
        : "desktop-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)))[..12].ToLowerInvariant();

    /// <summary>Starting at sign-in, without the window. A copy with another data folder has an entry of its own and opens that folder.</summary>
    public LoginItem SignIn => ServiceState == "desktop" ? new("com.evotec.intelligencex.desktop", "IntelligenceX Desktop", "--background")
        : new("com.evotec.intelligencex." + ServiceState, "IntelligenceX " + ServiceState, "--background", "--data", Directory);

    // On Windows a folder can be written in any case; elsewhere another case can be another folder.
    private static string Name(string folder) => Path.TrimEndingDirectorySeparator(folder) is var name && OperatingSystem.IsWindows() ? name.ToUpperInvariant() : name;

    public static DeskPaths Default() => new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IntelligenceX", "Desktop"));
}

internal static class DeskLog {
    private static readonly Lock Gate = new();
    public static string? FilePath { get; set; }

    public static void Write(string message) {
        if (FilePath is not { } path) return;
        lock (Gate) {
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 1_048_576) File.Move(path, path + ".previous", overwrite: true);
                File.AppendAllText(path, DateTimeOffset.UtcNow.ToString("O") + " " + message + Environment.NewLine);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Writes down errors nothing else dealt with. One on a thread still ends the app, as it would without this.</summary>
    public static void WatchForErrors() {
        AppDomain.CurrentDomain.UnhandledException += (_, error) => Write("Unhandled error: " + error.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, error) => { Write("Error in the background: " + error.Exception); error.SetObserved(); };
    }
}
