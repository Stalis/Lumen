using Lumen.Compiler.CLI;
using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using Spectre.Console;
using Lumen.Parser;
using Lumen.Parser.Syntax;
using Lumen.Semantics;
using Lumen.VM;
using Lumen.VM.Interpreter;
using Lumen.VM.Ir;
using Lumen.VM.Lowering;
using Lumen.VM.Native;

var buildFile = new Argument<string>("file") { Description = "The Lumen source file to build" };
var includeDirs = new Option<string[]>("-I", "--include") { Description = "Add a C/C++ include search directory", AllowMultipleArgumentsPerToken = false };
var libDirs = new Option<string[]>("-L", "--lib-dir") { Description = "Add a library search directory", AllowMultipleArgumentsPerToken = false };
var linkLibs = new Option<string[]>("-l", "--link") { Description = "Link against a native library", AllowMultipleArgumentsPerToken = false };
var build = new Command("build", "Builds a Lumen source file using the experimental C++ backend.");
build.Arguments.Add(buildFile);
build.Options.Add(includeDirs);
build.Options.Add(libDirs);
build.Options.Add(linkLibs);
build.SetAction(result => BuildCommand.Execute(
    result.GetRequiredValue(buildFile),
    result.GetValue(includeDirs),
    result.GetValue(libDirs),
    result.GetValue(linkLibs)));

var runFile = new Argument<string>("file") { Description = "The Lumen source file to run" };
var dump = new Option<string?>("--dump") { Description = "Print 'ast', 'ownership', or 'ir' instead of running the program" };
var run = new Command("run", "Runs the specified Lumen file in the IR interpreter.");
run.Arguments.Add(runFile);
run.Options.Add(dump);
run.SetAction(result => RunCommand.Execute(result.GetRequiredValue(runFile), result.GetValue(dump)));

var testPath = new Argument<string?>("path") { Description = "A test file, module file, or directory", Arity = ArgumentArity.ZeroOrOne };
var test = new Command("test", "Runs unit tests from '*.test.lumen' files.");
test.Arguments.Add(testPath);
test.SetAction(result => TestCommand.Execute(result.GetValue(testPath)));

var root = new RootCommand("Lumen compiler and interpreter") { HelpName = "lumen" };
root.Subcommands.Add(build);
root.Subcommands.Add(run);
root.Subcommands.Add(test);
return await root.Parse(args).InvokeAsync();

namespace Lumen.Compiler.CLI
{
internal static class CliConsole
{
    public static IAnsiConsole CreateErrorConsole() =>
        AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(Console.Error),
        });
}

public static class BuildCommand
{
    public static int Execute(
        string filePath,
        IReadOnlyList<string>? includeDirs = null,
        IReadOnlyList<string>? libDirs = null,
        IReadOnlyList<string>? linkLibs = null) =>
        Execute(filePath, Path.GetFullPath("build"), Environment.GetEnvironmentVariable("CXX"), RunCompiler,
            includeDirs: includeDirs, libDirs: libDirs, linkLibs: linkLibs);

    internal static int Execute(
        string filePath,
        string outputDirectory,
        string? compilerName,
        Func<ProcessStartInfo, int> runCompiler,
        IAnsiConsole? errorConsole = null,
        IReadOnlyList<string>? includeDirs = null,
        IReadOnlyList<string>? libDirs = null,
        IReadOnlyList<string>? linkLibs = null)
    {
        var err = errorConsole ?? CliConsole.CreateErrorConsole();
        if (!File.Exists(filePath))
        {
            err.MarkupLine($"[red]error:[/] file not found: {Markup.Escape(filePath)}");
            return 1;
        }

        if (ModuleLoader.IsTestFile(filePath))
        {
            err.MarkupLine($"[red]error:[/] '{Markup.Escape(filePath)}' is a test file.");
            err.MarkupLine($"  [cyan]=[/] [bold]help:[/] run tests with: lumen test {Markup.Escape(filePath)}");
            return 1;
        }

        var source = new SourceText(filePath, File.ReadAllText(filePath));
        var loaded = ModuleLoader.Load(source);
        if (loaded.Program is not { } program)
        {
            DiagnosticRenderer.WriteAll(loaded.Sources, source, loaded.Diagnostics);
            return 1;
        }
        var analyzed = SemanticAnalyzer.Analyze(program, IrComptimeExecutor.Instance, loaded.ModuleFilePaths);
        if (analyzed.Program is not { } typed)
        {
            DiagnosticRenderer.WriteAll(loaded.Sources, source, analyzed.Diagnostics);
            return 1;
        }
        var emitted = CppEmitter.Emit(IrLowerer.Lower(typed));
        if (emitted.Source is not { } cpp)
        {
            DiagnosticRenderer.WriteAll(loaded.Sources, source, emitted.Diagnostics);
            return 1;
        }

        Directory.CreateDirectory(outputDirectory);
        var name = Path.GetFileNameWithoutExtension(filePath);
        var cppPath = Path.Combine(outputDirectory, name + ".cpp");
        var executable = Path.Combine(outputDirectory, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
        var temporaryExecutable = Path.Combine(outputDirectory, $".{name}-{Guid.NewGuid():N}.tmp" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        File.WriteAllText(cppPath, cpp);
        var buildOptions = emitted.BuildOptions ?? new NativeBuildOptions();
        if (includeDirs is not null)
            foreach (var dir in includeDirs) buildOptions.AddIncludeDir(dir);
        if (libDirs is not null)
            foreach (var dir in libDirs) buildOptions.AddLibDir(dir);
        if (linkLibs is not null)
            foreach (var lib in linkLibs) buildOptions.AddLibrary(lib);

        var resolvedCompiler = string.IsNullOrWhiteSpace(compilerName) ? "c++" : compilerName;
        var start = new ProcessStartInfo(resolvedCompiler) { UseShellExecute = false };
        start.ArgumentList.Add($"-std={buildOptions.CppStandard}");
        foreach (var dir in buildOptions.IncludeDirs)
        {
            start.ArgumentList.Add("-I");
            start.ArgumentList.Add(dir);
        }
        foreach (var flag in buildOptions.ExtraFlags)
            start.ArgumentList.Add(flag);
        start.ArgumentList.Add(cppPath);
        foreach (var dir in buildOptions.LibDirs)
        {
            start.ArgumentList.Add("-L");
            start.ArgumentList.Add(dir);
        }
        foreach (var lib in buildOptions.Libraries)
            start.ArgumentList.Add($"-l{lib}");
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add(temporaryExecutable);
        try
        {
            if (runCompiler(start) != 0)
                return 1;
            File.Move(temporaryExecutable, executable, overwrite: true);
        }
        catch (Win32Exception ex)
        {
            err.MarkupLine($"[red]error:[/] cannot start C++ compiler: {Markup.Escape(ex.Message)}");
            return 1;
        }
        finally
        {
            if (File.Exists(temporaryExecutable))
                File.Delete(temporaryExecutable);
        }
        AnsiConsole.MarkupLine($"Built [green]{Markup.Escape(executable)}[/]");
        return 0;
    }
    internal static int RunCompiler(ProcessStartInfo start)
    {
        using var compiler = Process.Start(start);
        if (compiler is null)
        {
            CliConsole.CreateErrorConsole().MarkupLine("[red]error:[/] could not start C++ compiler.");
            return 1;
        }
        compiler.WaitForExit();
        return compiler.ExitCode;
    }

}

public static class RunCommand
{
    public static int Execute(string filePath, string? dump)
    {
        var err = CliConsole.CreateErrorConsole();
        if (dump is not (null or "ast" or "ownership" or "ir"))
        {
            err.MarkupLine("[red]error:[/] --dump must be 'ast', 'ownership', or 'ir'.");
            return 1;
        }

        if (!File.Exists(filePath))
        {
            err.MarkupLine($"[red]error:[/] file not found: {Markup.Escape(filePath)}");
            return 1;
        }

        if (dump is null && ModuleLoader.IsTestFile(filePath))
        {
            err.MarkupLine($"[red]error:[/] '{Markup.Escape(filePath)}' is a test file.");
            err.MarkupLine($"  [cyan]=[/] [bold]help:[/] run tests with: lumen test {Markup.Escape(filePath)}");
            return 1;
        }

        var source = new SourceText(filePath, File.ReadAllText(filePath));

        var loaded = ModuleLoader.Load(source);
        if (loaded.Program is not { } program)
            return Report(loaded.Sources, source, loaded.Diagnostics);

        if (dump == "ast")
        {
            Console.WriteLine(AstPrinter.Print(program));
            return 0;
        }

        var analyzed = SemanticAnalyzer.Analyze(program, IrComptimeExecutor.Instance, loaded.ModuleFilePaths);
        if (analyzed.Program is not { } typed)
            return Report(loaded.Sources, source, analyzed.Diagnostics);

        if (dump == "ownership")
        {
            Console.Write(OwnershipPrinter.Print(typed.OwnershipDecisions ?? []));
            return 0;
        }

        var ir = IrLowerer.Lower(typed);

        if (dump == "ir")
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

public static class TestCommand
{
    private static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", "Library", "node_modules",
    };

    public static int Execute(string? path)
    {
        var err = CliConsole.CreateErrorConsole();
        var target = path ?? ".";
        var testFiles = DiscoverTestFiles(target, out var error);
        if (error is not null)
        {
            err.MarkupLine($"[red]error:[/] {Markup.Escape(error)}");
            return 1;
        }
        if (testFiles.Count == 0)
        {
            err.MarkupLine($"[yellow]No '*.test.lumen' files found in '{Markup.Escape(target)}'.[/]");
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

            var analyzed = SemanticAnalyzer.Analyze(program, IrComptimeExecutor.Instance, loaded.ModuleFilePaths);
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
                    if (r.Result.UnhandledError is { } unhandledError)
                        AnsiConsole.MarkupLine($"        [red]unhandled error:[/] {Markup.Escape(unhandledError)}");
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

}
