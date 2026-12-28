using System.Text;
using IntelligenceX.Chat.ExportArtifacts;

namespace IntelligenceX.Desktop.Chat;

/// <summary>A whole chat as a document someone can keep, print or send.</summary>
internal static class ChatExport {
    /// <summary>Word when the name ends in .docx, Markdown otherwise. A file that is there stays as it was when this fails.</summary>
    public static Task SaveAsync(SavedChat chat, string path) => Task.Run(() => {
        var markdown = Markdown(chat);
        var draft = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "." + Guid.NewGuid().ToString("N") + Path.GetExtension(path));
        try {
            if (Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase)) OfficeImoArtifactWriter.WriteDocxTranscript(chat.Title, markdown, draft);
            else File.WriteAllText(draft, markdown);
            File.Move(draft, path, overwrite: true);
        } finally { File.Delete(draft); }
    });

    /// <summary>A name every system accepts, from the chat's title.</summary>
    public static string FileName(string title) {
        var name = string.Concat(title.Select(letter => char.IsControl(letter) || "<>:\"/\\|?*".Contains(letter) ? ' ' : letter)).Trim(' ', '.', '…');
        name = string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return name.Length > 0 ? name : "Chat";
    }

    public static string Markdown(SavedChat chat) {
        var text = new StringBuilder("# " + OneLine(chat.Title) + "\n");
        foreach (var turn in chat.Turns) {
            var question = turn.Question.ReplaceLineEndings("\n").Trim();
            text.Append("\n## ").Append(OneLine(ChatWords.Title(question))).Append('\n');
            // The heading has only the beginning of a long question, and it is one line.
            if (ChatWords.Title(question) != question) text.Append('\n').Append("> " + question.Replace("\n", "\n> ")).Append('\n');
            if (turn.Steps is { Length: > 0 } steps) text.Append("\n*Tools: ").Append(OneLine(string.Join(", ", steps.Select(step => step.Name).Distinct()))).Append("*\n");
            if (!string.IsNullOrWhiteSpace(turn.Answer)) text.Append('\n').Append(Lower(turn.Answer).Trim('\n')).Append('\n');
            foreach (var action in turn.Actions ?? []) text.Append("\n*Suggested, not run: ").Append(OneLine(action.Title)).Append("*\n");
            if (turn.State is AnswerState.Stopped) text.Append("\n*Stopped before the answer was complete.*\n");
            if (turn.Error is { Length: > 0 } error) text.Append("\n*No answer: ").Append(OneLine(error)).Append("*\n");
        }
        return text.ToString();
    }

    /// <summary>Text a person or a tool wrote, on one line and without anything Markdown would act on.</summary>
    private static string OneLine(string text) {
        var line = new StringBuilder();
        foreach (var letter in string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))) {
            if ("\\`*_[]<>#|~".Contains(letter)) line.Append('\\');
            line.Append(letter);
        }
        return line.ToString();
    }

    /// <summary>Moves the answer's headings under the question's. Lines inside a code block stay as they are.</summary>
    private static string Lower(string markdown) {
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var fence = "";
        for (var index = 0; index < lines.Length; index++) {
            var line = lines[index].TrimStart(' ');
            if (lines[index].Length - line.Length > 3) continue;
            var marks = line.Length > 0 && line[0] is '`' or '~' ? line[..(line.Length - line.TrimStart(line[0]).Length)] : "";
            if (fence.Length > 0) { if (marks.StartsWith(fence, StringComparison.Ordinal) && line.Trim().Length == marks.Length) fence = ""; continue; }
            if (marks.Length >= 3) { fence = marks; continue; }
            var level = line.Length - line.TrimStart('#').Length;
            if (level is > 0 and <= 6 && (line.Length == level || line[level] is ' ' or '\t')) lines[index] = new string('#', Math.Min(6, level + 2)) + line[level..];
        }
        return string.Join('\n', lines);
    }
}
