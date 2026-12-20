using Lumen.Parser;
using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;
using Lumen.Semantics;
using Lumen.VM.Interpreter;
using Lumen.VM.Lowering;

namespace Lumen.VM.Tests;

public class TestFrameworkTests
{
    private static IReadOnlyList<TestRunResult> RunTestModules(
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
        return IrInterpreter.RunTests(ir);
    }

    [Fact]
    public void TestKeywordRemainsContextualIdentifier()
    {
        var source = """
            fn test(x: i32): i32 => x + 1
            let result = test(41)
            print(result)
            """;
        var (output, diagnostics) = Pipeline.Run(source);
        Assert.Empty(diagnostics);
        Assert.Equal("42\n", output);
    }

    [Fact]
    public void AstPrinterFormatsTestDeclaration()
    {
        var parsed = LumenParser.ParseProgram("""
            test "simple" {
                assert(true)
            }
            """);
        Assert.True(parsed.Succeeded);
        Assert.Equal("(test \"simple\" (call assert true))", AstPrinter.Print(parsed.Program!));
    }

    [Fact]
    public void RejectsTestBlockInsideRegularModuleWithHint()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Vector3.lumen"] = """
                pub const Vector3 = struct {
                    x: i32
                }

                test "inline test is forbidden" {
                    assert(true)
                }
                """,
        };

        var loaded = ModuleLoader.Load(
            new SourceText("Vector3.lumen", files["Vector3.lumen"]),
            path => files.TryGetValue(path, out var content) ? content : null);

        Assert.False(loaded.Succeeded);
        var diag = Assert.Single(loaded.Diagnostics);
        Assert.Equal(SemanticAnalyzer.TestError, diag.Code);
        Assert.Contains("Vector3.test.lumen", diag.Hint);
    }

    [Fact]
    public void RejectsNestedTestImportingTestFileMainInTestFileAndDuplicateTestNames()
    {
        var nested = LumenParser.ParseProgram("""
            fn helper() {
                test "nested" {
                    assert(true)
                }
            }
            """);
        Assert.False(nested.Succeeded);
        Assert.Equal(LumenParser.SyntaxErrorCode, nested.Diagnostics[0].Code);

        var importTest = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Vector3.test.lumen"] = """
                test "ok" {
                    assert(true)
                }
                """,
            ["app.lumen"] = """
                import {} from "./Vector3.test"
                """,
        };
        var importLoaded = ModuleLoader.Load(
            new SourceText("app.lumen", importTest["app.lumen"]),
            path => importTest.TryGetValue(path, out var content) ? content : null);
        Assert.False(importLoaded.Succeeded);
        Assert.Contains(importLoaded.Diagnostics, d => d.Code == SemanticAnalyzer.InvalidImport);

        var mainInTest = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Vector3.test.lumen"] = """
                fn main() {
                }
                """,
        };
        var mainLoaded = ModuleLoader.Load(
            new SourceText("Vector3.test.lumen", mainInTest["Vector3.test.lumen"]),
            path => mainInTest.TryGetValue(path, out var content) ? content : null);
        Assert.False(mainLoaded.Succeeded);
        Assert.Contains(mainLoaded.Diagnostics, d => d.Code == SemanticAnalyzer.TestError);

        var dupParsed = LumenParser.ParseProgram("""
            test "dup" {
                assert(true)
            }
            test "dup" {
                assert(true)
            }
            """);
        Assert.True(dupParsed.Succeeded);
        var dupAnalyzed = SemanticAnalyzer.Analyze(dupParsed.Program!, IrComptimeExecutor.Instance);
        Assert.False(dupAnalyzed.Succeeded);
        Assert.Contains(dupAnalyzed.Diagnostics, d => d.Code == SemanticAnalyzer.TestError);
    }

    [Fact]
    public void CompanionTestFileRunsIsolatedTestsWithAssertAndTryErrors()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Vector3.lumen"] = """
                pub const VecError = error {
                    ZeroLength
                }

                pub const Vector3 = struct {
                    x: i32
                    y: i32
                    z: i32

                    pub fn add(other: Vector3): Vector3 {
                        return Vector3{self.x + other.x, self.y + other.y, self.z + other.z}
                    }

                    pub fn checkedScale(k: i32): VecError!Vector3 {
                        if (self.x == 0) {
                            if (self.y == 0) {
                                if (self.z == 0) {
                                    return VecError.ZeroLength
                                }
                            }
                        }
                        return Vector3{self.x * k, self.y * k, self.z * k}
                    }
                }
                """,
            ["Vector3.test.lumen"] = """
                import { Vector3 } from "./Vector3"

                test "adds vectors" {
                    let a = Vector3{1, 2, 3}
                    let b = Vector3{4, 5, 6}
                    let c = a.add(b)
                    assert(c.x == 5)
                    assert(c.y == 7)
                    assert(c.z == 9, "z mismatch")
                }

                test "fails assertion without stopping suite" {
                    print("debug note")
                    assert(1 == 2, "math broke")
                }

                test "propagates try error with clean name" {
                    let z = Vector3{0, 0, 0}
                    let _ = try z.checkedScale(2)
                }

                test "passes after previous failures" {
                    let a = Vector3{1, 2, 3}
                    let s = try a.checkedScale(3)
                    assert(s.x == 3)
                    assert(s.y == 6)
                    assert(s.z == 9)
                }
                """,
        };

        var results = RunTestModules("Vector3.test.lumen", files);
        Assert.Equal(4, results.Count);

        Assert.True(results[0].Result.Succeeded);
        Assert.Equal("adds vectors", results[0].Name);

        Assert.False(results[1].Result.Succeeded);
        Assert.Equal(IrInterpreter.AssertionFailed, results[1].Result.Diagnostics[0].Code);
        Assert.Equal("Assertion failed: math broke", results[1].Result.Diagnostics[0].Message);
        Assert.Equal("debug note\n", results[1].Output);

        Assert.False(results[2].Result.Succeeded);
        Assert.Equal("VecError.ZeroLength", results[2].Result.UnhandledError);

        Assert.True(results[3].Result.Succeeded);
        Assert.Equal("passes after previous failures", results[3].Name);
    }

    [Fact]
    public void TestsRunDestructorsAndCheckOwnershipPerTest()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["resource.test.lumen"] = """
                const Guard = struct {
                    id: i32

                    fn deinit() {
                        print(self.id)
                    }
                }

                fn peek(g: Guard): i32 {
                    return g.id
                }

                test "drops owning values cleanly and infers borrow" {
                    let g = Guard{7}
                    assert(peek(g) == 7)
                    assert(g.id == 7)
                }

                test "empty test passes implicitly" {
                }
                """,
        };

        var results = RunTestModules("resource.test.lumen", files);
        Assert.Equal(2, results.Count);
        Assert.True(results[0].Result.Succeeded);
        Assert.Equal("7\n", results[0].Output);
        Assert.True(results[1].Result.Succeeded);
    }

    [Fact]
    public void RejectsInvalidAssertCalls()
    {
        Assert.Contains(
            Pipeline.LowerResult("assert()").Diagnostics,
            d => d.Code == SemanticAnalyzer.WrongArgumentCount);

        Assert.Contains(
            Pipeline.LowerResult("assert(1)").Diagnostics,
            d => d.Code == SemanticAnalyzer.TypeMismatch);

        Assert.Contains(
            Pipeline.LowerResult("assert(true, 123)").Diagnostics,
            d => d.Code == SemanticAnalyzer.TypeMismatch);

        Assert.Contains(
            Pipeline.LowerResult("let x = assert(true)").Diagnostics,
            d => d.Code == SemanticAnalyzer.NoValue);

        Assert.Contains(
            Pipeline.LowerResult("""
                comptime fn bad(): i32 {
                    assert(true)
                    return 1
                }
                let x = bad()
                """).Diagnostics,
            d => d.Code == SemanticAnalyzer.ComptimeError);
    }
}
