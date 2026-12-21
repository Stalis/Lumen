using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Interpreter;
using Lumen.VM.Ir;
using Lumen.VM.Lowering;

namespace Lumen.VM.Tests;

public class ModuleTests
{
    [Fact]
    public void SingleFileProgramUsesFastPath()
    {
        var result = ModuleLoader.Load(new SourceText("main.lumen", "print(42)\n"));

        Assert.True(result.Succeeded);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(0, result.ShakenDeclarationCount);
        Assert.Single(result.Program!.Statements);
    }

    [Fact]
    public void InvalidEntryStopsModuleLoadingWithDiagnostics()
    {
        var result = ModuleLoader.Load(new SourceText("main.lumen", "let x =\n"));

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Diagnostics);
    }

    [Fact]
    public void ReachableImportsRetainTransitiveMathDependencies()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["main.lumen"] = "import { root } from \"./math\"\nprint(root(9.0))\n",
            ["math.lumen"] = "import std:math\npub fn root(x: f64): f64 => sqrt(x)\n",
        };

        var (output, diagnostics, _, _, _) = RunModules("main.lumen", files);

        Assert.Empty(diagnostics);
        Assert.Equal("3.0\n", output);
    }

    private static (string Output, IReadOnlyList<Diagnostic> Diagnostics, string? UnhandledError, string Ir, int Shaken) RunModules(
        string entryName,
        IReadOnlyDictionary<string, string> files)
    {
        var loaded = ModuleLoader.Load(
            new SourceText(entryName, files[entryName]),
            path => files.TryGetValue(path, out var content) ? content : null);
        Assert.True(loaded.Succeeded, string.Join("; ", loaded.Diagnostics.Select(d => $"{d.FilePath}: {d.Code} {d.Message}")));

        var analyzed = SemanticAnalyzer.Analyze(loaded.Program!, IrComptimeExecutor.Instance);
        Assert.True(analyzed.Succeeded, string.Join("; ", analyzed.Diagnostics.Select(d => $"{d.Code} {d.Message}")));

        var ir = IrLowerer.Lower(analyzed.Program!);
        var writer = new StringWriter();
        var result = IrInterpreter.Run(ir, writer);
        return (writer.ToString(), result.Diagnostics, result.UnhandledError, IrPrinter.Print(ir), loaded.ShakenDeclarationCount);
    }

    [Fact]
    public void NamedNamespaceBarrelImportsAndTreeShakingWorkEndToEnd()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["math.lumen"] = """
                fn secret(x: i32): i32 => x * 2

                pub const MathError = error {
                    DivByZero
                }

                pub const Point = struct {
                    x: i32
                    y: i32

                    static fn origin(): Point {
                        return Point{0, 0}
                    }

                    const fn sum(): i32 => self.x + self.y
                }

                pub fn doubleAdd(a: i32, b: i32): i32 {
                    return secret(a + b)
                }

                pub fn safeDiv(a: i32, b: i32): MathError!i32 {
                    if (b == 0) {
                        return MathError.DivByZero
                    }
                    return a / b
                }

                pub fn unusedHelper(): i32 => 999

                pub const DeadStruct = struct {
                    z: i32
                }
                """,
            ["index.lumen"] = """
                pub import { doubleAdd as add2 } from "./math"
                pub import Math from "./math"
                """,
            ["main.lumen"] = """
                import { add2, Math } from "./index"

                print(add2(3, 4))
                let p: Math.Point = Math.Point{5, 6}
                print(p.sum())
                let o = Math.Point.origin()
                print(o.sum())
                print(Math.safeDiv(10, 2))
                print(Math.safeDiv(10, 0))
                """,
        };

        var (output, diagnostics, unhandled, ir, shaken) = RunModules("main.lumen", files);

        Assert.Empty(diagnostics);
        Assert.Null(unhandled);
        Assert.Equal("14\n11\n0\n5\nMathError.DivByZero\n", output);
        Assert.True(shaken >= 2);
        Assert.DoesNotContain("unusedHelper", ir);
        Assert.DoesNotContain("DeadStruct", ir);
    }

    [Fact]
    public void ImportedErrorSetPrintsCleanNameFromMain()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fs.lumen"] = """
                pub const FileError = error {
                    NotFound
                }

                pub fn open(): FileError!i32 {
                    return FileError.NotFound
                }
                """,
            ["main.lumen"] = """
                import { open } from "./fs"

                fn main(): !void {
                    let f = try open()
                    print(f)
                }
                """,
        };

        var (output, diagnostics, unhandled, _, _) = RunModules("main.lumen", files);

        Assert.Empty(diagnostics);
        Assert.Equal("FileError.NotFound", unhandled);
        Assert.Equal("FileError.NotFound\n", output);
    }

    [Fact]
    public void ImportedErrorSetMismatchDiagnosticStripsModulePrefix()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fs.lumen"] = """
                pub const FileError = error {
                    NotFound
                }
                """,
            ["main.lumen"] = """
                import { FileError } from "./fs"

                fn open(): FileError!i32 {
                    return error.Missing
                }
                """,
        };

        var loaded = ModuleLoader.Load(
            new SourceText("main.lumen", files["main.lumen"]),
            path => files.TryGetValue(path, out var content) ? content : null);
        Assert.True(loaded.Succeeded, string.Join("; ", loaded.Diagnostics.Select(d => $"{d.FilePath}: {d.Code} {d.Message}")));

        var analyzed = SemanticAnalyzer.Analyze(loaded.Program!, IrComptimeExecutor.Instance);
        Assert.False(analyzed.Succeeded);
        var diag = Assert.Single(analyzed.Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch);
        Assert.Contains("FileError", diag.Message);
        Assert.DoesNotContain("$m", diag.Message);
    }

    [Fact]
    public void CrossModuleOwnershipAndGenericsWorkTogether()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["res.lumen"] = """
                pub const Guard = struct {
                    id: i32
                    fn deinit() {
                        print(self.id)
                    }
                }

                pub fn inspect(g: Guard): i32 => g.id * 10
                """,
            ["main.lumen"] = """
                import { Guard, inspect } from "./res"

                let g = Guard{7}
                print(inspect(g))
                """,
        };

        var (output, diagnostics, unhandled, _, _) = RunModules("main.lumen", files);

        Assert.Empty(diagnostics);
        Assert.Null(unhandled);
        Assert.Equal("70\n7\n", output);
    }

    [Fact]
    public void RejectsPrivateMissingCircularAndDuplicateImports()
    {
        var privateFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lib.lumen"] = "fn hidden(): i32 => 1\n",
            ["main.lumen"] = "import { hidden } from \"./lib\"\n",
        };
        var privateResult = ModuleLoader.Load(
            new SourceText("main.lumen", privateFiles["main.lumen"]),
            p => privateFiles.GetValueOrDefault(p));
        var privateDiag = Assert.Single(privateResult.Diagnostics);
        Assert.Equal(SemanticAnalyzer.InvalidImport, privateDiag.Code);
        Assert.Contains("pub", privateDiag.Hint ?? "");

        var missingFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["main.lumen"] = "import { x } from \"./missing\"\n",
        };
        var missingResult = ModuleLoader.Load(
            new SourceText("main.lumen", missingFiles["main.lumen"]),
            p => missingFiles.GetValueOrDefault(p));
        Assert.Contains(missingResult.Diagnostics, d => d.Code == SemanticAnalyzer.InvalidImport);

        var cycleFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["a.lumen"] = "import { b } from \"./b\"\npub fn a(): i32 => 1\n",
            ["b.lumen"] = "import { a } from \"./a\"\npub fn b(): i32 => 2\n",
        };
        var cycleResult = ModuleLoader.Load(
            new SourceText("a.lumen", cycleFiles["a.lumen"]),
            p => cycleFiles.GetValueOrDefault(p));
        Assert.Contains(cycleResult.Diagnostics, d => d.Code == SemanticAnalyzer.InvalidImport && d.Message.Contains("Circular"));

        var dupFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lib.lumen"] = "pub fn f(): i32 => 1\n",
            ["main.lumen"] = "import { f, f } from \"./lib\"\n",
        };
        var dupResult = ModuleLoader.Load(
            new SourceText("main.lumen", dupFiles["main.lumen"]),
            p => dupFiles.GetValueOrDefault(p));
        Assert.Contains(dupResult.Diagnostics, d => d.Code == SemanticAnalyzer.DuplicateName);

        var syntaxErrFiles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bad.lumen"] = "pub fn broken( {\n}\n",
            ["main.lumen"] = "import { broken } from \"./bad\"\n",
        };
        var syntaxErrResult = ModuleLoader.Load(
            new SourceText("main.lumen", syntaxErrFiles["main.lumen"]),
            p => syntaxErrFiles.GetValueOrDefault(p));
        var syntaxDiag = Assert.Single(syntaxErrResult.Diagnostics);
        Assert.Equal("bad.lumen", syntaxDiag.FilePath);
    }
}
