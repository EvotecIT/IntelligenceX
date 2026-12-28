using Avalonia.Controls;
using IntelligenceX.Desktop.Sources;
using IntelligenceX.Desktop.Views;

namespace IntelligenceX.Desktop;

/// <summary>
/// A page in the sidebar. <paramref name="Name"/> also identifies it, and <paramref name="Icon"/> is one of the names in DesktopForgeX's
/// icon catalog. Without <paramref name="Create"/> the page is planned and says so.
/// </summary>
internal sealed record PageInfo(string Name, string Icon, Func<Control>? Create = null) {
    /// <summary>Shows how many things wait for the person next to the name.</summary>
    public bool CountsNeeds { get; init; }
}

/// <summary>What a use adds to chat: the tool packs it works with, by id, and questions people start with.</summary>
internal sealed record ChatUse(IReadOnlyList<string> Packs, IReadOnlyList<string> Starters);

/// <summary>
/// Something a person uses IX for. It brings its own pages and its own data, and the window, the notch and the tray know
/// nothing about it. One that is switched off has no page and runs nothing.
/// </summary>
internal sealed record UseCase(string Id, string Name, IReadOnlyList<PageInfo> Pages, Func<DeskSettings, DeskPaths, IReadOnlyList<IDeskSource>> Sources, ChatUse? Chat = null) {
    /// <summary>Whether it has something for the notch and the tray panel to report.</summary>
    public bool Reports { get; init; }

    /// <summary>What it is for, in Settings.</summary>
    public string? About { get; init; }

    public static readonly IReadOnlyList<UseCase> All = [
        new("active-directory", "Active Directory", [], NoSources, new(["active_directory", "testimox", "testimox_analytics", "eventlog"],
            ["Is replication healthy?", "Which admin accounts have old passwords?", "Which security rules should we run first?"])) { About = "Replication, accounts, policies and security checks." },
        new("windows", "Windows servers and PCs", [], NoSources, new(["system", "eventlog", "powershell"],
            ["Why did this PC restart?", "What is filling up the disk?", "Which updates were installed last?"])) { About = "Restarts, disks, updates and event logs." },
        new("domains-email", "Domains and email", [], NoSources, new(["dnsclientx", "domaindetective", "email"],
            ["Check the email setup of a domain", "Is this DNS change live everywhere?", "Which certificate does this site use?"])) { About = "DNS, mail security and certificates." },
        new("coding-agents", "Coding agents",
            [new("Agents", "activity", () => new AgentsView()) { CountsNeeds = true }, new("GitHub", "git-merge")], AgentSources.Create) { Reports = true, About = "What your agents work on, what they ask you and how much of their limits is left." }
    ];

    /// <summary>The pages the app itself opens.</summary>
    public const string ChatPage = "Chat", SettingsPage = "Settings";

    private static IReadOnlyList<IDeskSource> NoSources(DeskSettings settings, DeskPaths paths) => [];

    public static IReadOnlyList<UseCase> On(DeskSettings settings) => All.Where(settings.Uses).ToArray();

    /// <summary>The sidebar: chat first, then what the uses add, then what every use shares.</summary>
    public static IReadOnlyList<PageInfo> Sidebar(IEnumerable<UseCase> uses) =>
        [new(ChatPage, "message", () => new ChatView()), .. uses.SelectMany(use => use.Pages), new("Usage", "chart-bar"), new(SettingsPage, "settings", () => new SettingsView())];
}
