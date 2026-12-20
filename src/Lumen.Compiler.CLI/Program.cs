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

        var source = new SourceText(settings.FilePath, File.ReadAllText(settings.FilePath));

        var parsed = LumenParser.ParseProgram(source.Content);
        if (parsed.Program is not { } program)
            return Report(source, parsed.Diagnostics);

        if (settings.Dump == "ast")
        {
            Console.WriteLine(AstPrinter.Print(program));
            return 0;
        }

        var analyzed = SemanticAnalyzer.Analyze(program, IrComptimeExecutor.Instance);
        if (analyzed.Program is not { } typed)
            return Report(source, analyzed.Diagnostics);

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
        return result.Succeeded ? 0 : Report(source, result.Diagnostics);
    }

    private static int Report(SourceText source, IReadOnlyList<Diagnostic> diagnostics)
    {
        foreach (var d in diagnostics)
        {
            var (line, column) = LineAndColumn(source.Content, d.Span.Start);
            AnsiConsole.MarkupLine(
                $"{Markup.Escape(source.FilePath)}:{line}:{column}: [red]{d.Code}[/] {Markup.Escape(d.Message)}");
        }

        return 1;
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
