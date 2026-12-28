using DesktopForgeX;
using DesktopForgeX.Shell;
using DesktopForgeX.Theming;
using IntelligenceX.Desktop.Chat;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public sealed class PreferencesTests : IDisposable {
    private readonly DeskPaths _paths = new(Path.Combine(Path.GetTempPath(), "ix-desk-" + Guid.NewGuid().ToString("N")));

    public PreferencesTests() => Directory.CreateDirectory(_paths.Directory);
    public void Dispose() => Directory.Delete(_paths.Directory, recursive: true);

    [Fact]
    public void Settings_from_an_earlier_version_keep_their_values_and_get_the_new_defaults() {
        File.WriteAllText(_paths.Settings, """
            { "Off": ["windows"], "Edge": "Left", "Style": "Rings", "MaxRings": 40, "ReadProviderLimits": true, "LimitProviders": ["codex"], "ChatProvider": "Copilot", "ChatModel": "one" }
            """);
        var read = new Preferences(_paths);
        Assert.False(read.WasUnreadable);
        Assert.Equal((NotchEdge.Left, NotchStyle.Rings, 8, true), (read.Value.Edge, read.Value.Style, read.Value.MaxRings, read.Value.ReadProviderLimits));
        Assert.Equal(new ChatChoice(ChatProvider.Copilot, null, "one"), read.Value.Choice());
        Assert.Equal(["windows"], read.Value.Off);
        // Not in the file, so they keep their defaults.
        Assert.Equal((true, 4, 90d, ThemeMode.Auto, Density.Comfortable), (read.Value.ShowNotch, read.Value.GlanceLimits, read.Value.BadPercent, read.Value.Theme, read.Value.Size));
        Assert.Null(read.Value.Window);
    }

    [Fact]
    public void Changes_are_told_and_come_back_after_a_restart() {
        var place = new WindowPlacement { Width = 900, Height = 700, X = 10, Y = 20, IsMaximized = true };
        var first = new Preferences(_paths);
        var told = new List<(ThemeMode Before, ThemeMode After)>();
        first.Changed += (before, after) => told.Add((before.Theme, after.Theme));
        first.Change(settings => settings with { Theme = ThemeMode.Dark, Size = Density.Compact });
        first.Keep(settings => settings with { Window = place, Recent = ["New chat"] });
        Assert.Equal([(ThemeMode.Auto, ThemeMode.Dark)], told);
        var second = new Preferences(_paths).Value;
        Assert.Equal((ThemeMode.Dark, Density.Compact, place), (second.Theme, second.Size, second.Window));
        Assert.Equal(["New chat"], second.Recent);
    }

    [Theory]
    [InlineData("{ nope")]
    [InlineData("""{ "Edge": "Bottom" }""")]
    public void A_file_that_cannot_be_read_is_kept_beside_the_new_one(string damaged) {
        File.WriteAllText(_paths.Settings, damaged);
        var read = new Preferences(_paths);
        Assert.True(read.WasUnreadable);
        Assert.True(read.Value.ShowNotch);
        Assert.Equal(damaged, File.ReadAllText(_paths.Settings));
        read.Change(settings => settings with { ShowNotch = false });
        Assert.Equal(damaged, File.ReadAllText(_paths.Settings + ".damaged"));
        var next = new Preferences(_paths);
        Assert.Equal((false, false), (next.WasUnreadable, next.Value.ShowNotch));
    }

    [Fact]
    public void A_save_that_fails_is_told_and_the_change_still_counts() {
        var preferences = new Preferences(_paths);
        // A folder in the file's place can't be written over.
        Directory.CreateDirectory(_paths.Settings);
        var told = 0;
        preferences.Failed += (_, _) => told++;
        preferences.Change(settings => settings with { ShowNotch = false });
        Assert.Equal((1, false), (told, preferences.Value.ShowNotch));
    }

    [Fact]
    public void A_use_is_switched_off_once_and_on_again_whatever_its_case() {
        var use = UseCase.All[^1];
        var off = new DeskSettings().With(use, false).With(use, false);
        Assert.Equal([use.Id], off.Off);
        Assert.Empty((off with { Off = [use.Id.ToUpperInvariant()] }).With(use, true).Off);
    }
}
