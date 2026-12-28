using DesktopForgeX.Shell;

namespace IntelligenceX.Desktop;

/// <summary>The settings in use and the file they are kept in. The tray menu, the window and the settings page all change them here.</summary>
internal sealed class Preferences {
    private readonly SettingsFile<DeskSettings> _file;

    public Preferences(DeskPaths paths) {
        Paths = paths;
        _file = new(paths.Settings, DeskSettings.TypeInfo);
        Value = _file.Value.Bounded();
        if (_file.Problem is not { } problem) return;
        WasUnreadable = true;
        DeskLog.Write("Settings not read, using defaults: " + problem.Message);
    }

    public DeskPaths Paths { get; }
    public DeskSettings Value { get; private set; }

    /// <summary>There was a file at the start, but the defaults are in use. The first save keeps a copy of it with .damaged added to its name.</summary>
    public bool WasUnreadable { get; }

    /// <summary>Something was changed by a person: the settings before and after.</summary>
    public event Action<DeskSettings, DeskSettings>? Changed;

    /// <summary>The file could not be written. The settings still count until the app ends.</summary>
    public event Action<string>? NotSaved;

    /// <summary>Changes settings, saves them and tells everything that shows them.</summary>
    public void Change(Func<DeskSettings, DeskSettings> change) {
        var before = Value;
        Keep(change);
        Changed?.Invoke(before, Value);
    }

    /// <summary>Saves something nothing on screen has to follow, such as the window's place.</summary>
    public void Keep(Func<DeskSettings, DeskSettings> change) {
        Value = change(Value).Bounded();
        if (_file.Save(Value)) return;
        var reason = _file.Problem?.Message ?? "";
        DeskLog.Write("Settings not saved: " + reason);
        NotSaved?.Invoke(reason);
    }
}
