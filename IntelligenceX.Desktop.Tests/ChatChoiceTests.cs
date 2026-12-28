using IntelligenceX.Desktop.Chat;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public sealed class ChatChoiceTests {
    [Fact]
    public void Another_data_folder_keeps_the_service_state_apart() {
        Assert.Equal("desktop", DeskPaths.Default().ServiceState);
        string one = new DeskPaths("/data/one").ServiceState, two = new DeskPaths("/data/two").ServiceState;
        Assert.NotEqual(one, two);
        Assert.Matches("^desktop-[0-9a-f]{12}$", one);
        Assert.Equal("desktop", new DeskPaths(DeskPaths.Default().Directory + Path.DirectorySeparatorChar).ServiceState);
        Assert.Equal(OperatingSystem.IsWindows(), one == new DeskPaths("/data/ONE").ServiceState);
    }

    [Theory]
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:8080")]
    [InlineData(" http://localhost:1234/v1/ ", "http://localhost:1234/v1")]
    [InlineData("https://models.example.com/v1", "https://models.example.com/v1")]
    [InlineData("http://models.example.com", null)]
    [InlineData("ftp://127.0.0.1", null)]
    [InlineData("https://me:secret@models.example.com", null)]
    [InlineData("", null)]
    public void Only_this_PC_is_reached_without_encryption(string typed, string? address) {
        var read = ChatChoice.ReadAddress(typed);
        Assert.Equal(address, read.Address);
        Assert.Equal(address is null, read.Problem.Length > 0);
    }

    [Fact]
    public void A_key_belongs_to_one_address_in_one_copy_of_the_app() {
        var choice = new ChatChoice(ChatProvider.Local, "https://models.example.com/v1", HasKey: true);
        var launch = choice.Launch("desktop");
        Assert.Equal(("bearer", launch.SaveProfileName), (launch.OpenAIAuthMode, launch.LoadProfileName));
        // A command line can be read by other programs.
        Assert.Null(launch.OpenAIApiKey);
        string? Profile(ChatChoice other, string scope = "desktop") => other.Launch(scope).LoadProfileName;
        Assert.Equal(launch.LoadProfileName, Profile(choice with { Server = "https://MODELS.example.com/v1/" }));
        Assert.NotEqual(launch.LoadProfileName, Profile(choice with { Server = "https://models.example.com/v2" }));
        Assert.NotEqual(launch.LoadProfileName, Profile(choice, "desktop-other"));
        Assert.Null(Profile(choice with { HasKey = false }));
        Assert.Equal("a", new ChatChoice(ChatProvider.ChatGpt, Account: "a").Launch().OpenAIAccountId);
    }

    [Fact]
    public void A_choice_survives_a_restart_and_starts_the_right_transport() {
        Assert.Null(new DeskSettings().Choice());
        Assert.Null(new DeskSettings { ChatProvider = ChatProvider.Local, ChatServer = "http://models.example.com" }.Choice());
        // Settings written before there was a choice only had the server.
        Assert.Equal(new(ChatProvider.Local, "http://127.0.0.1:9"), new DeskSettings { ChatServer = "http://127.0.0.1:9" }.Choice());
        var file = new DeskPaths(Path.Combine(Path.GetTempPath(), "ix-settings-" + Guid.NewGuid().ToString("N")));
        try {
            var local = new ChatChoice(ChatProvider.Local, "http://127.0.0.1:1234/v1", "one");
            new Preferences(file).Keep(settings => settings.With(local));
            Assert.Equal(local, new Preferences(file).Value.Choice());
            Assert.Equal(("LM Studio", "compatible-http", true, "none"), (local.Name, local.Launch().OpenAITransport, local.Launch().OpenAIAllowInsecureHttp, local.Launch().OpenAIAuthMode));
            new Preferences(file).Keep(settings => settings.With(new(ChatProvider.Copilot)));
            Assert.Equal(new(ChatProvider.Copilot), new Preferences(file).Value.Choice());
            Assert.Equal(("copilot-native", null), (new ChatChoice(ChatProvider.Copilot).Launch().OpenAITransport, new ChatChoice(ChatProvider.Copilot).Launch().OpenAIBaseUrl));
        } finally { Directory.Delete(file.Directory, recursive: true); }
    }
}
