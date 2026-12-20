using Lumen.Parser;
using Spectre.Console;

namespace Lumen.Compiler.CLI;

internal static class DiagnosticRenderer
{
    public static void WriteAll(SourceText source, IReadOnlyList<Diagnostic> diagnostics) =>
        WriteAll(new Dictionary<string, SourceText>(StringComparer.Ordinal) { [source.FilePath] = source }, source, diagnostics);

    public static void WriteAll(
        IReadOnlyDictionary<string, SourceText> sources,
        SourceText fallbackSource,
        IReadOnlyList<Diagnostic> diagnostics)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(Console.Error),
        });
        foreach (var d in diagnostics)
        {
            var src = d.FilePath is not null && sources.TryGetValue(d.FilePath, out var found)
                ? found
                : fallbackSource;
            Write(console, src, d);
        }
    }

    private static void Write(IAnsiConsole console, SourceText source, Diagnostic diagnostic)
    {
        var (severityText, color) = diagnostic.Severity switch
        {
            DiagnosticSeverity.Warning => ("warning", "yellow"),
            DiagnosticSeverity.Info => ("info", "blue"),
            _ => ("error", "red"),
        };

        console.MarkupLine($"[bold {color}]{severityText}[[{Markup.Escape(diagnostic.Code)}]][/]: [bold]{Markup.Escape(diagnostic.Message)}[/]");

        var text = source.Content;
        var hasLocation = diagnostic.Span.Start >= 0 && diagnostic.Span.Start <= text.Length && text.Length > 0 && diagnostic.Span.Length > 0;
        if (!hasLocation && (diagnostic.Labels is null || diagnostic.Labels.Count == 0))
        {
            if (diagnostic.Hint is { } standaloneHint)
                console.MarkupLine($"  [cyan]=[/] [bold]help:[/] {Markup.Escape(standaloneHint)}");
            console.WriteLine();
            return;
        }

        var lines = SplitLines(text);
        var (primaryLine, primaryCol) = LineAndColumn(text, diagnostic.Span.Start);
        var annotations = new List<(int Line, int StartCol, int Length, string Message, bool IsPrimary)>();

        if (diagnostic.Labels is { Count: > 0 } labels)
        {
            foreach (var label in labels)
            {
                if (label.Span.Start < 0 || label.Span.Start > text.Length || label.Span.Length <= 0)
                    continue;
                var (l, c) = LineAndColumn(text, label.Span.Start);
                var len = SpanLengthOnLine(lines, l, c, label.Span.Length);
                annotations.Add((l, c, len, label.Message, IsPrimary: false));
            }
        }

        if (hasLocation)
        {
            var len = SpanLengthOnLine(lines, primaryLine, primaryCol, diagnostic.Span.Length);
            annotations.Add((primaryLine, primaryCol, len, "", IsPrimary: true));
        }

        var maxLineNum = annotations.Count > 0 ? annotations.Max(a => a.Line) : primaryLine;
        var gutterWidth = maxLineNum.ToString().Length;
        var pad = new string(' ', gutterWidth);

        console.MarkupLine($"{pad}[blue]-->[/] {Markup.Escape(source.FilePath)}:{primaryLine}:{primaryCol}");
        console.MarkupLine($"{pad} [blue]|[/]");

        var previousLine = -1;
        foreach (var group in annotations.GroupBy(a => a.Line).OrderBy(g => g.Key))
        {
            var lineNum = group.Key;
            if (previousLine >= 0 && lineNum > previousLine + 1)
                console.MarkupLine($"[blue]...[/]");
            previousLine = lineNum;

            var lineText = lineNum >= 1 && lineNum <= lines.Count ? lines[lineNum - 1] : "";
            console.MarkupLine($"[blue]{lineNum.ToString().PadLeft(gutterWidth)} |[/] {Markup.Escape(lineText)}");

            foreach (var ann in group.OrderBy(a => a.IsPrimary ? 1 : 0).ThenBy(a => a.StartCol))
            {
                var indent = BuildIndent(lineText, ann.StartCol);
                var markerChar = ann.IsPrimary ? '^' : '-';
                var markerColor = ann.IsPrimary ? color : "cyan";
                var underline = new string(markerChar, Math.Max(1, ann.Length));
                var suffix = string.IsNullOrEmpty(ann.Message) ? "" : " " + Markup.Escape(ann.Message);
                console.MarkupLine($"{pad} [blue]|[/] {indent}[bold {markerColor}]{underline}{suffix}[/]");
            }
        }

        if (diagnostic.Hint is { } hint)
        {
            console.MarkupLine($"{pad} [blue]|[/]");
            console.MarkupLine($"{pad} [cyan]=[/] [bold]help:[/] {Markup.Escape(hint)}");
        }
        console.WriteLine();
    }

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                var end = i > start && text[i - 1] == '\r' ? i - 1 : i;
                lines.Add(text[start..end]);
                start = i + 1;
            }
        }
        var finalEnd = text.Length > start && text[^1] == '\r' ? text.Length - 1 : text.Length;
        lines.Add(text[start..finalEnd]);
        return lines;
    }

    private static int SpanLengthOnLine(List<string> lines, int lineNum, int startCol, int totalLength)
    {
        if (lineNum < 1 || lineNum > lines.Count)
            return 1;
        var remaining = Math.Max(1, lines[lineNum - 1].Length - (startCol - 1));
        return Math.Clamp(totalLength, 1, remaining);
    }

    private static string BuildIndent(string lineText, int startCol)
    {
        var limit = Math.Clamp(startCol - 1, 0, lineText.Length);
        var chars = new char[limit];
        for (var i = 0; i < limit; i++)
            chars[i] = lineText[i] == '\t' ? '\t' : ' ';
        return new string(chars);
    }

    private static (int Line, int Column) LineAndColumn(string text, int offset)
    {
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < Math.Min(offset, text.Length); i++)
        {
            if (text[i] == '\n')
            {
                line++;
                lineStart = i + 1;
            }
        }
        return (line, offset - lineStart + 1);
    }
}
