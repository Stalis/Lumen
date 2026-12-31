using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Interpreter;
using Lumen.VM.Lowering;

namespace Lumen.VM.Tests;

public class ExamplesTests
{
    private static string ExamplesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(dir.FullName, "examples")))
            dir = dir.Parent ?? throw new DirectoryNotFoundException("examples/");
        return Path.Combine(dir.FullName, "examples");
    }

    [Fact]
    public void AllExampleCompanionTestsPass()
    {
        var testFiles = Directory.EnumerateFiles(ExamplesDir(), "*.test.lumen")
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(testFiles);

        foreach (var file in testFiles)
        {
            var source = new SourceText(file, File.ReadAllText(file));
            var loaded = ModuleLoader.Load(source);
            Assert.True(loaded.Succeeded,
                $"{Path.GetFileName(file)}: " + string.Join("; ", loaded.Diagnostics.Select(d => $"{d.FilePath}: {d.Code} {d.Message}")));

            var analyzed = SemanticAnalyzer.Analyze(loaded.Program!, IrComptimeExecutor.Instance, loaded.ModuleFilePaths);
            Assert.True(analyzed.Succeeded,
                $"{Path.GetFileName(file)}: " + string.Join("; ", analyzed.Diagnostics.Select(d => $"{d.Code} {d.Message}")));

            var ir = IrLowerer.Lower(analyzed.Program!);
            var results = IrInterpreter.RunTests(ir);
            Assert.NotEmpty(results);

            foreach (var r in results)
            {
                Assert.True(r.Result.Succeeded,
                    $"{Path.GetFileName(file)} :: {r.Name} failed: "
                    + (r.Result.UnhandledError is { } e ? $"unhandled {e}; " : "")
                    + string.Join("; ", r.Result.Diagnostics.Select(d => $"{d.Code} {d.Message}")));
            }
        }
    }
}
