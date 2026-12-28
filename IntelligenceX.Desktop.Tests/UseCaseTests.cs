using Xunit;

namespace IntelligenceX.Desktop.Tests;

public class UseCaseTests {
    [Fact]
    public void Chat_comes_first_and_a_use_that_is_off_leaves_no_page() {
        var all = UseCase.Sidebar(UseCase.On(new())).Select(page => page.Name).ToArray();
        var none = UseCase.Sidebar(UseCase.On(new() { Off = ["Coding-Agents"] })).Select(page => page.Name);
        Assert.Equal("Chat", all[0]);
        Assert.Contains("Agents", all);
        Assert.Equal(["Chat", "Usage", "Settings"], none);
    }

    [Fact]
    public void A_new_use_brings_its_pages_without_changing_the_sidebar() {
        var directory = new UseCase("ad", "Active Directory", [new("Assessments", "activity", () => new Avalonia.Controls.Border())], (_, _) => []);
        Assert.Equal(["Chat", "Assessments", "Usage", "Settings"], UseCase.Sidebar([directory]).Select(page => page.Name));
    }
}
