using System.IO.Compression;
using IntelligenceX.Desktop.Chat;
using Xunit;

namespace IntelligenceX.Desktop.Tests;

public sealed class ChatExportTests : IDisposable {
    private readonly string _folder = Directory.CreateTempSubdirectory("ix-export-").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private static SavedChat Chat(params SavedTurn[] turns) => new("a", "DC04 [branch]", null, DateTimeOffset.UtcNow, turns);
    private static SavedTurn Turn(string question, string answer, AnswerState state = AnswerState.Done, string? error = null) =>
        new(question, answer, state, error, [new("1", "Event log query", StepState.Done, 1, null)], [], 2);

    [Fact]
    public void Answers_sit_under_their_question_and_code_is_left_alone() {
        var text = ChatExport.Markdown(Chat(Turn("Is it healthy?", "# Yes\n\n```powershell\n# a comment\n```\n\n## Details")));
        Assert.Equal("# DC04 \\[branch\\]\n\n## Is it healthy?\n\n*Tools: Event log query*\n\n### Yes\n\n```powershell\n# a comment\n```\n\n#### Details\n", text);
    }

    [Fact]
    public void A_long_question_is_there_in_full_and_a_missing_answer_is_named() {
        var question = "First line\nsecond line " + new string('x', 80);
        var text = ChatExport.Markdown(Chat(Turn(question, "Half", AnswerState.Stopped), Turn("Next", "", AnswerState.Failed, "The server is off.")));
        Assert.Contains("\n> First line\n> second line xxx", text);
        Assert.Contains("*Stopped before the answer was complete.*", text);
        Assert.Contains("*No answer: The server is off.*", text);
    }

    [Fact]
    public async Task Word_gets_the_text_and_nothing_is_fetched_from_the_web() {
        using var web = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        web.Start();
        var picture = "http://127.0.0.1:" + ((System.Net.IPEndPoint)web.LocalEndpoint).Port + "/a.png";
        var path = Path.Combine(_folder, "chat.docx");
        await ChatExport.SaveAsync(Chat(Turn("Healthy?", "**Two** servers\n\n| A | B |\n| --- | --- |\n| DC01 | OK |\n\n![x](" + picture + ")")), path);
        using var word = ZipFile.OpenRead(path);
        using var reader = new StreamReader(word.GetEntry("word/document.xml")!.Open());
        var xml = await reader.ReadToEndAsync();
        foreach (var part in new[] { "Healthy?", "servers", "DC01", "w:tbl" }) Assert.Contains(part, xml);
        Assert.False(web.Pending());
    }

    [Fact]
    public async Task A_table_becomes_a_workbook_whatever_its_headings_are() {
        var path = Path.Combine(_folder, "table.xlsx");
        await File.WriteAllTextAsync(path, "old");
        await ChatExport.SaveTableAsync("Which servers need a restart, and which don't?", ["Server", "", "Server"], [["DC01", "Łódź", "=1+1"], ["DC02", "", "OK"]], path);
        using var book = ZipFile.OpenRead(path);
        string Read(string part) { using var reader = new StreamReader(book.GetEntry(part)!.Open()); return reader.ReadToEnd(); }
        var text = string.Concat(book.Entries.Where(entry => entry.FullName.EndsWith(".xml", StringComparison.Ordinal)).Select(entry => Read(entry.FullName)));
        foreach (var value in new[] { "DC01", "DC02", "Łódź", "=1+1" }) Assert.Contains(value, text);
        // The headings are the ones on screen, not names Excel makes up for its tables.
        foreach (var renamed in new[] { "Column2", "Server (2)", "Server2" }) Assert.DoesNotContain(renamed, text);
        // What a model wrote stays text and never runs as a formula.
        Assert.DoesNotContain("<x:f>", text);
        Assert.DoesNotContain("<f>", text);
        Assert.Equal([path], Directory.GetFiles(_folder));
    }

    [Fact]
    public async Task What_is_there_stays_when_saving_fails() {
        // A folder with that name can't be replaced by a file on any system.
        var path = Path.Combine(_folder, "chat.md");
        Directory.CreateDirectory(path);
        await File.WriteAllTextAsync(Path.Combine(path, "old.txt"), "old");
        await Assert.ThrowsAnyAsync<Exception>(() => ChatExport.SaveAsync(Chat(Turn("Q", "A")), path));
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(path, "old.txt")));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("Status\n======\n\nText", "### Status\n\nText")]
    [InlineData("Two\nlines\n---", "#### Two lines")]
    [InlineData("1. Item\n\n   ### Nested\n\n   More\n   ===", "1. Item\n\n   ##### Nested\n\n   ### More")]
    // A line across the page, and one after a list, isn't a heading.
    [InlineData("Text\n\n---\n\n- Item\n---", "Text\n\n---\n\n- Item\n---")]
    [InlineData("Intro\n- One\n---", "Intro\n- One\n---")]
    [InlineData("In\n2019. A year\n===", "### In 2019. A year")]
    [InlineData("See\n<https://example.com/>\n===", "### See <https://example.com/>")]
    [InlineData("See\n<div>\nText\n===", "See\n<div>\nText\n===")]
    [InlineData("<span>\nStatus\n===\n</span>", "<span>\nStatus\n===\n</span>")]
    [InlineData("<b>All</b> fine\n===", "### <b>All</b> fine")]
    [InlineData("See\n<b>\n===", "### See <b>")]
    [InlineData("```a`b```", "```a`b```")]
    // A stopped answer can end inside a code block.
    [InlineData("- Run:\n\n  ```powershell\n  Get-Date", "- Run:\n\n  ```powershell\n  Get-Date\n  ```")]
    [InlineData("```\nStatus\n======\n```\n\n    Code\n    ====", "```\nStatus\n======\n```\n\n    Code\n    ====")]
    public void Every_kind_of_heading_goes_under_the_question(string answer, string expected) =>
        Assert.EndsWith("*Tools: Event log query*\n\n" + expected + "\n", ChatExport.Markdown(Chat(Turn("Q", answer))));

    [Theory]
    [InlineData("Is DC04: up/down?", "Is DC04 up down")]
    [InlineData("???", "Chat")]
    [InlineData("con", "Chat con")]
    [InlineData("LPT1.txt", "Chat LPT1.txt")]
    [InlineData("Console", "Console")]
    public void A_title_becomes_a_name_every_system_takes(string title, string name) => Assert.Equal(name, ChatExport.FileName(title));
}
