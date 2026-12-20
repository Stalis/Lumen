using Lumen.Compiler.CLI;
using System.ComponentModel;
using Spectre.Console;
using Lumen.Parser;
using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;
using Lumen.Semantics;
using Lumen.VM;
using Lumen.VM.Interpreter;
using Lumen.VM.Ir;
using Lumen.VM.Lowering;
using Spectre.Console.Cli;

var app = new CommandApp();
app.Configure(config =>
{
    config.SetApplicationName("lumen");
    
    config.AddCommand<BuildCommand>("build")
          .WithDescription("Builds the specified file or folder.")
          .WithExample("build", ".")
          .WithExample("build", "main.lumen");

    config.AddCommand<RunCommand>("run")
          .WithDescription("Runs the specified Lumen file in the IR interpreter.")
          .WithExample("run", "main.lumen")
          .WithExample("run", "main.lumen", "--dump", "ir");

    config.AddCommand<TestCommand>("test")
          .WithDescription("Runs unit tests from '*.test.lumen' files.")
          .WithExample("test")
          .WithExample("test", "Vector3.lumen")
          .WithExample("test", "Vector3.test.lumen")
          .WithExample("test", "src");
});
return app.Run(args);

public class BuildSettings : CommandSettings
{
    [CommandArgument(0, "<FILE>")]
    [Description("The file or folder to build")]
    public required string FilePath { get; init; }
}

public class BuildCommand : Command<BuildSettings>
{
    public override int Execute(CommandContext context, BuildSettings settings, CancellationToken cancellationToken)
    {
        // Styled text with markup
        AnsiConsole.MarkupLine("[bold blue]Welcome[/] to [green]Spectre.Console[/]!");
  
        AnsiConsole.MarkupLine($"You tried to build [green]{settings.FilePath}[/]!");
        
        // A simple table
        var table = new Table()
                    .AddColumn("Feature")
                    .AddColumn("Description")
                    .AddRow("[green]Markup[/]", "Rich text with colors and styles")
                    .AddRow("[blue]Tables[/]", "Structured data display")
                    .AddRow("[yellow]Progress[/]", "Spinners and progress bars");
        AnsiConsole.Write(table);
  
        // Status spinner for work
        AnsiConsole.Status()
                   .Start("Processing...", ctx =>
                   {
                       Thread.Sleep(2500);
                   });
  
        AnsiConsole.MarkupLine("[green]Done![/]");
        
        return 0;
    }
}

public class RunSettings : CommandSettings
{
    [CommandArgument(0, "<FILE>")]
    [Description("The Lumen source file to run")]
    public required string FilePath { get; init; }

    [CommandOption("--dump <KIND>")]
    [Description("Print 'ast', 'ownership', or 'ir' instead of running the program")]
    public string? Dump { get; init; }
}

public class RunCommand : Command<RunSettings>
{
    public override int Execute(CommandContext context, RunSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Dump is not (null or "ast" or "ownership" or "ir"))
        {
            AnsiConsole.MarkupLine("[red]error:[/] --dump must be 'ast', 'ownership', or 'ir'.");
            return 1;
        }

        if (!File.Exists(settings.FilePath))
        {
            AnsiConsole.MarkupLine($"[red]error:[/] file not found: {Markup.Escape(settings.FilePath)}");
            return 1;
        }

        if (settings.Dump is null && ModuleLoader.IsTestFile(settings.FilePath))
        {
            AnsiConsole.MarkupLine($"[red]error:[/] '{Markup.Escape(settings.FilePath)}' is a test file.");
            AnsiConsole.MarkupLine($"  [cyan]=[/] [bold]help:[/] run tests with: lumen test {Markup.Escape(settings.FilePath)}");
            return 1;
        }

        var source = new SourceText(settings.FilePath, File.ReadAllText(settings.FilePath));

        var loaded = ModuleLoader.Load(source);
        if (loaded.Program is not { } program)
            return Report(loaded.Sources, source, loaded.Diagnostics);

        if (settings.Dump == "ast")
        {
            Console.WriteLine(AstPrinter.Print(program));
            return 0;
        }

        var analyzed = SemanticAnalyzer.Analyze(program, IrComptimeExecutor.Instance);
        if (analyzed.Program is not { } typed)
            return Report(loaded.Sources, source, analyzed.Diagnostics);

        if (settings.Dump == "ownership")
        {
            Console.Write(OwnershipPrinter.Print(typed.OwnershipDecisions ?? []));
            return 0;
        }

        var ir = IrLowerer.Lower(typed);

        if (settings.Dump == "ir")
        {
            Console.Write(IrPrinter.Print(ir));
            return 0;
        }

        Console.Out.Flush();
        var result = IrInterpreter.Run(ir, Console.Out);
        if (result.UnhandledError is not null)
            return 1;
        return result.Succeeded ? 0 : Report(loaded.Sources, source, result.Diagnostics);
    }

    private static int Report(IReadOnlyDictionary<string, SourceText> sources, SourceText fallback, IReadOnlyList<Diagnostic> diagnostics)
    {
        DiagnosticRenderer.WriteAll(sources, fallback, diagnostics);
        return 1;
    }
}

public class TestSettings : CommandSettings
{
    [CommandArgument(0, "[PATH]")]
    [Description("A '*.test.lumen' file, a module file (runs its companion '*.test.lumen'), or a directory")]
    public string? Path { get; init; }
}

public class TestCommand : Command<TestSettings>
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", "Library", "node_modules",
    };

    public override int Execute(CommandContext context, TestSettings settings, CancellationToken cancellationToken)
    {
        var target = settings.Path ?? ".";
        var testFiles = DiscoverTestFiles(target, out var error);
        if (error is not null)
        {
            AnsiConsole.MarkupLine($"[red]error:[/] {Markup.Escape(error)}");
            return 1;
        }
        if (testFiles.Count == 0)
        {
            AnsiConsole.MarkupLine($"[yellow]No '*.test.lumen' files found in '{Markup.Escape(target)}'.[/]");
            return 1;
        }

        var passed = 0;
        var failed = 0;
        var hadCompileError = false;

        foreach (var file in testFiles)
        {
            var displayPath = Path.GetRelativePath(Directory.GetCurrentDirectory(), file);
            if (displayPath.StartsWith("..", StringComparison.Ordinal))
                displayPath = file;
            AnsiConsole.MarkupLine($"[bold]{Markup.Escape(displayPath)}[/]");

            var source = new SourceText(file, File.ReadAllText(file));
            var loaded = ModuleLoader.Load(source);
            if (loaded.Program is not { } program)
            {
                DiagnosticRenderer.WriteAll(loaded.Sources, source, loaded.Diagnostics);
                hadCompileError = true;
                continue;
            }

            var analyzed = SemanticAnalyzer.Analyze(program, IrComptimeExecutor.Instance);
            if (analyzed.Program is not { } typed)
            {
                DiagnosticRenderer.WriteAll(loaded.Sources, source, analyzed.Diagnostics);
                hadCompileError = true;
                continue;
            }

            var ir = IrLowerer.Lower(typed);
            var results = IrInterpreter.RunTests(ir);
            if (results.Count == 0)
            {
                AnsiConsole.MarkupLine("  [yellow]SKIP[/]  (no tests declared)");
                continue;
            }

            foreach (var r in results)
            {
                var label = r.IsWhitebox ? $"[magenta][[whitebox]][/] {Markup.Escape(r.Name)}" : Markup.Escape(r.Name);
                if (r.Result.Succeeded)
                {
                    passed++;
                    AnsiConsole.MarkupLine($"  [green]PASS[/]  {label}");
                }
                else
                {
                    failed++;
                    AnsiConsole.MarkupLine($"  [red]FAIL[/]  {label}");
                    if (r.Result.UnhandledError is { } err)
                        AnsiConsole.MarkupLine($"        [red]unhandled error:[/] {Markup.Escape(err)}");
                    if (r.Result.Diagnostics.Count > 0)
                        DiagnosticRenderer.WriteAll(loaded.Sources, source, r.Result.Diagnostics);
                    if (!string.IsNullOrEmpty(r.Output))
                    {
                        foreach (var line in r.Output.TrimEnd('\n').Split('\n'))
                            AnsiConsole.MarkupLine($"        [grey]| {Markup.Escape(line)}[/]");
                    }
                }
            }
        }

        AnsiConsole.WriteLine();
        var total = passed + failed;
        var summaryColor = failed > 0 || hadCompileError ? "red" : "green";
        AnsiConsole.MarkupLine($"[{summaryColor}]{failed} failed, {passed} passed, {total} total[/]");
        return failed > 0 || hadCompileError ? 1 : 0;
    }

    private static List<string> DiscoverTestFiles(string target, out string? error)
    {
        error = null;
        if (File.Exists(target))
        {
            var full = Path.GetFullPath(target);
            if (ModuleLoader.IsTestFile(full))
                return [full];
            var companion = ModuleLoader.TestFilePathFor(full);
            if (!File.Exists(companion))
            {
                error = $"companion test file not found: '{companion}'";
                return [];
            }
            return [companion];
        }

        if (!Directory.Exists(target))
        {
            error = $"path not found: '{target}'";
            return [];
        }

        var found = new List<string>();
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(target));
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (!IgnoredDirs.Contains(name))
                    pending.Push(sub);
            }
            foreach (var file in Directory.EnumerateFiles(dir, "*.test.lumen"))
                found.Add(file);
        }
        found.Sort(StringComparer.Ordinal);
        return found;
    }
}
