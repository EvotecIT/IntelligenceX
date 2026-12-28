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

    /// <summary>A change could not be made: what, and why. Settings that weren't saved still count until the app ends.</summary>
    public event Action<string, string>? Failed;

    /// <summary>Whether the app starts at sign-in. The system keeps this, and it can be switched off there too.</summary>
    public bool StartsAtSignIn => Paths.SignIn.IsEnabled;

    /// <summary>Switches starting at sign-in on or off.</summary>
    public bool StartAtSignIn(bool on) {
        var item = Paths.SignIn;
        return item.Set(on) || Fail("Starting at sign-in could not be changed", item.Problem);
    }

    /// <summary>Changes settings, saves them and tells everything that shows them.</summary>
    public void Change(Func<DeskSettings, DeskSettings> change) {
        var before = Value;
        Keep(change);
        Changed?.Invoke(before, Value);
    }

    /// <summary>Saves something nothing on screen has to follow, such as the window's place.</summary>
    public void Keep(Func<DeskSettings, DeskSettings> change) {
        Value = change(Value).Bounded();
        if (!_file.Save(Value)) Fail("Your settings could not be saved", _file.Problem);
    }

    private bool Fail(string what, Exception? problem) {
        DeskLog.Write(what + ": " + problem?.Message);
        Failed?.Invoke(what, problem?.Message ?? "");
        return false;
    }
}
