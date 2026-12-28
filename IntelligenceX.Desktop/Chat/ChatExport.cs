using System.Text;
using IntelligenceX.Chat.ExportArtifacts;

namespace IntelligenceX.Desktop.Chat;

/// <summary>A whole chat as a document someone can keep, print or send.</summary>
internal static class ChatExport {
    /// <summary>Word when the name ends in .docx, Markdown otherwise.</summary>
    public static Task SaveAsync(SavedChat chat, string path) => WriteAsync(path, draft => {
        var markdown = Markdown(chat);
        if (Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase)) OfficeImoArtifactWriter.WriteDocxTranscript(chat.Title, markdown, draft);
        else File.WriteAllText(draft, markdown);
    });

    /// <summary>A table from an answer as an Excel workbook.</summary>
    public static Task SaveTableAsync(string title, IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows, string path) =>
        WriteAsync(path, draft => OfficeImoArtifactWriter.WriteXlsx(title, [[.. headers], .. rows.Select(row => row.ToArray())], draft));

    /// <summary>Writes beside the file first, so one that is there stays as it was when this fails.</summary>
    private static Task WriteAsync(string path, Action<string> write) => Task.Run(() => {
        var draft = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "." + Guid.NewGuid().ToString("N") + Path.GetExtension(path));
        try {
            write(draft);
            File.Move(draft, path, overwrite: true);
        } finally { File.Delete(draft); }
    });

    /// <summary>A name every system accepts, from the chat's title.</summary>
    public static string FileName(string title) {
        var name = string.Concat(title.Select(letter => char.IsControl(letter) || "<>:\"/\\|?*".Contains(letter) ? ' ' : letter)).Trim(' ', '.', '…');
        name = string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // Windows takes these for a device, whatever follows the first dot.
        var stem = name.Split('.')[0].TrimEnd();
        var device = stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && stem[..3].ToUpperInvariant() is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]);
        return name.Length == 0 ? "Chat" : device ? "Chat " + name : name;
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
        var lines = new List<string>();
        var (fence, fenceIndent) = ("", "");
        // Where the paragraph begins that a line of "=" or "-" would turn into a heading, or -1.
        var start = -1;
        var inBlock = false;
        foreach (var full in markdown.ReplaceLineEndings("\n").Split('\n')) {
            lines.Add(full);
            var line = full.TrimStart(' ');
            var indent = full[..(full.Length - line.Length)];
            if (line.Trim().Length == 0) { (start, inBlock) = (-1, false); continue; }
            if (indent.Length > 3) continue;
            var marks = line.Length > 0 && line[0] is '`' or '~' ? line[..(line.Length - line.TrimStart(line[0]).Length)] : "";
            if (fence.Length > 0) { if (marks.StartsWith(fence, StringComparison.Ordinal) && line.Trim().Length == marks.Length) fence = ""; continue; }
            // With another backtick on the line it is code inside a sentence.
            if (marks.Length >= 3 && (marks[0] == '~' || !line[marks.Length..].Contains('`'))) { (fence, fenceIndent, start, inBlock) = (marks, indent, -1, false); continue; }
            if (start >= 0 && line.TrimEnd() is var under && (under.Trim('=').Length == 0 || under.Trim('-').Length == 0)) {
                var heading = lines[start][..(lines[start].Length - lines[start].TrimStart(' ').Length)] + (under[0] == '=' ? "### " : "#### ") + string.Join(' ', lines.Skip(start).Take(lines.Count - 1 - start).Select(part => part.Trim()));
                lines.RemoveRange(start, lines.Count - start);
                lines.Add(heading);
                start = -1;
                continue;
            }
            var level = line.Length - line.TrimStart('#').Length;
            if (level is > 0 and <= 6 && (line.Length == level || line[level] is ' ' or '\t')) { lines[^1] = indent + new string('#', Math.Min(6, level + 2)) + line[level..]; (start, inBlock) = (-1, false); }
            // A line right under a list item, a quote or a table row still belongs to that.
            else if (start >= 0 && Interrupts(line)) (start, inBlock) = (-1, true);
            else if (start < 0 && !inBlock) { if (StartsBlock(line)) inBlock = true; else start = lines.Count - 1; }
        }
        // A stopped answer can end inside a code block, and what follows it isn't code.
        if (fence.Length > 0) lines.Add(fenceIndent + fence);
        return string.Join('\n', lines);
    }

    /// <summary>Whether this line ends the paragraph above it. A number does so only when it is 1.</summary>
    private static bool Interrupts(string line) => line[0] != '|' && StartsBlock(line, interrupts: true) && (!char.IsAsciiDigit(line[0]) || line[0] == '1' && line[1] is '.' or ')');

    /// <summary>Whether the line begins an HTML block. A link in angle brackets doesn't, and a tag that is used inside a sentence does so only alone on the first line.</summary>
    private static bool StartsHtml(string line, bool interrupts) {
        if (line.Length > 1 && line[1] is '!' or '?') return true;
        var tag = line.TrimStart('<').TrimStart('/');
        var end = tag.IndexOfAny([' ', '\t', '>', '/']);
        var name = (end < 0 ? tag : tag[..end]).ToLowerInvariant();
        if (name.Length == 0 || !name.All(char.IsAsciiLetterOrDigit)) return false;
        return !interrupts && line.TrimEnd() is var alone && alone.IndexOf('>') == alone.Length - 1 || name is not ("a" or "b" or "i" or "u" or "s" or "em" or "strong" or "code" or "kbd" or "br" or "span" or "sub" or "sup" or "del" or "ins" or "mark" or "small" or "img");
    }

    private static bool StartsBlock(string line, bool interrupts = false) {
        var digits = line.Length - line.TrimStart("0123456789".ToCharArray()).Length;
        var mark = digits is > 0 and < 10 && digits < line.Length && line[digits] is '.' or ')' ? digits + 1 : line[0] is '-' or '*' or '+' ? 1 : 0;
        return line[0] is '>' or '|' || line[0] == '<' && StartsHtml(line, interrupts) || mark > 0 && (line.Length == mark || line[mark] is ' ' or '\t');
    }
}
