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

        var analyzed = SemanticAnalyzer.Analyze(loaded.Program!, IrComptimeExecutor.Instance, loaded.ModuleFilePaths);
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

    [Fact]
    public void WhiteboxBlockAccessesCompanionPrivatesBothQualifiedAndUnqualified()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["other.lumen"] = """
                fn otherSecret(): i32 => 99
                pub fn otherPub(): i32 => otherSecret()
                """,
            ["Vector3.lumen"] = """
                fn doubleIt(x: i32): i32 => x * 2

                fn clamp(x: i32, lo: i32, hi: i32): i32 {
                    if (x < lo) {
                        return lo
                    }
                    if (x > hi) {
                        return hi
                    }
                    return x
                }

                const InternalBox = struct {
                    value: i32

                    fn doubled(): i32 {
                        return doubleIt(self.value)
                    }
                }

                pub const Vector3 = struct {
                    x: i32
                }
                """,
            ["Vector3.test.lumen"] = """
                import V from "./Vector3"
                import { otherPub } from "./other"

                test "public api only" {
                    let v = V.Vector3{10}
                    assert(v.x == 10)
                    assert(otherPub() == 99)
                }

                whitebox {
                    test "unqualified private helper" {
                        assert(clamp(12, 0, 5) == 5)
                        assert(clamp(-3, 0, 5) == 0)
                    }

                    test "qualified private symbol and internal struct" {
                        assert(V.clamp(3, 0, 5) == 3)
                        let b = V.InternalBox{21}
                        assert(b.doubled() == 42)
                    }
                }
                """,
        };

        var results = RunTestModules("Vector3.test.lumen", files);
        Assert.Equal(3, results.Count);

        Assert.True(results[0].Result.Succeeded);
        Assert.False(results[0].IsWhitebox);

        Assert.True(results[1].Result.Succeeded);
        Assert.True(results[1].IsWhitebox);

        Assert.True(results[2].Result.Succeeded);
        Assert.True(results[2].IsWhitebox);
    }

    [Fact]
    public void WhiteboxLoadsCompanionWithoutImportAndStaysStrictlyScoped()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["math.lumen"] = """
                fn secret(): i32 => 42
                """,
            ["math.test.lumen"] = """
                whitebox {
                    test "auto loads companion" {
                        assert(secret() == 42)
                    }
                }
                """,
        };

        var results = RunTestModules("math.test.lumen", files);
        var single = Assert.Single(results);
        Assert.True(single.Result.Succeeded);
        Assert.True(single.IsWhitebox);

        // Private companion symbol is NOT visible in a regular test outside whitebox.
        var leakOutside = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["math.lumen"] = "fn secret(): i32 => 42",
            ["math.test.lumen"] = """
                import {} from "./math"

                test "cannot see private outside whitebox" {
                    assert(secret() == 42)
                }
                """,
        };
        var outsideLoaded = ModuleLoader.Load(
            new SourceText("math.test.lumen", leakOutside["math.test.lumen"]),
            path => leakOutside.TryGetValue(path, out var content) ? content : null);
        Assert.True(outsideLoaded.Succeeded);
        var outsideAnalyzed = SemanticAnalyzer.Analyze(outsideLoaded.Program!, IrComptimeExecutor.Instance, outsideLoaded.ModuleFilePaths);
        Assert.False(outsideAnalyzed.Succeeded);
        Assert.Contains(outsideAnalyzed.Diagnostics, d => d.Code == SemanticAnalyzer.UnknownFunction);

        // Private symbol from another (non-companion) module is NOT visible even inside whitebox.
        var leakOther = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["other.lumen"] = "fn otherSecret(): i32 => 7",
            ["math.lumen"] = "fn secret(): i32 => 42",
            ["math.test.lumen"] = """
                import Other from "./other"

                whitebox {
                    test "cannot see other module private" {
                        assert(Other.otherSecret() == 7)
                    }
                }
                """,
        };
        var otherLoaded = ModuleLoader.Load(
            new SourceText("math.test.lumen", leakOther["math.test.lumen"]),
            path => leakOther.TryGetValue(path, out var content) ? content : null);
        Assert.True(otherLoaded.Succeeded);
        var otherAnalyzed = SemanticAnalyzer.Analyze(otherLoaded.Program!, IrComptimeExecutor.Instance, otherLoaded.ModuleFilePaths);
        Assert.False(otherAnalyzed.Succeeded);
        Assert.Contains(otherAnalyzed.Diagnostics, d => d.Code is SemanticAnalyzer.UnknownName or SemanticAnalyzer.UnknownFunction);
    }

    [Fact]
    public void RejectsInvalidWhiteboxPlacementAndKeepsIdentifierContextual()
    {
        var (output, diagnostics) = Pipeline.Run("""
            let whitebox = 123
            print(whitebox)
            """);
        Assert.Empty(diagnostics);
        Assert.Equal("123\n", output);

        var printed = LumenParser.ParseProgram("""
            whitebox {
                test "inside" {
                    assert(true)
                }
            }
            """);
        Assert.True(printed.Succeeded);
        Assert.Equal("(whitebox (test \"inside\" (call assert true)))", AstPrinter.Print(printed.Program!));

        var nested = LumenParser.ParseProgram("""
            fn helper() {
                whitebox {
                    test "bad" {
                        assert(true)
                    }
                }
            }
            """);
        Assert.False(nested.Succeeded);
        Assert.Equal(LumenParser.SyntaxErrorCode, nested.Diagnostics[0].Code);

        var inRegularFile = ModuleLoader.Load(
            new SourceText("Vector3.lumen", """
                whitebox {
                    test "bad" {
                        assert(true)
                    }
                }
                """),
            _ => null);
        Assert.False(inRegularFile.Succeeded);
        Assert.Contains(inRegularFile.Diagnostics, d => d.Code == SemanticAnalyzer.TestError && (d.Hint?.Contains("Vector3.test.lumen") ?? false));

        var missingCompanion = ModuleLoader.Load(
            new SourceText("Ghost.test.lumen", """
                whitebox {
                    test "missing" {
                        assert(true)
                    }
                }
                """),
            _ => null);
        Assert.False(missingCompanion.Succeeded);
        Assert.Contains(missingCompanion.Diagnostics, d => d.Code == SemanticAnalyzer.TestError);
    }

    [Fact]
    public void NonFatalChecksCollectMultipleFailuresAndRequireStopsImmediately()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["doctest.test.lumen"] = """
                test "collects all check failures" {
                    check(false, "first")
                    checkFalse(true)
                    checkEq(2 + 2, 5)
                    checkNe(7, 7)
                    checkEq("hi", "bye")
                }

                test "require aborts while keeping prior checks" {
                    checkEq(1, 2)
                    require(false, "stop here")
                    checkEq(3, 4)
                }
                """,
        };

        var results = RunTestModules("doctest.test.lumen", files);
        Assert.Equal(2, results.Count);

        var first = results[0].Result.Diagnostics;
        Assert.Equal(5, first.Count);
        Assert.Equal("Check failed: first", first[0].Message);
        Assert.Equal("Check failed: expected false, got true", first[1].Message);
        Assert.Equal("Check failed: expected 5, got 4", first[2].Message);
        Assert.Equal("Check failed: expected value different from 7, got 7", first[3].Message);
        Assert.Equal("Check failed: expected \"bye\", got \"hi\"", first[4].Message);

        var second = results[1].Result.Diagnostics;
        Assert.Equal(2, second.Count);
        Assert.Equal("Check failed: expected 2, got 1", second[0].Message);
        Assert.Equal("Assertion failed: stop here", second[1].Message);
    }

    [Fact]
    public void ApproxChecksSupportF32F64ToleranceAndNan()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["approx.test.lumen"] = """
                test "approx passing and failing cases" {
                    let a: f64 = 1.0005
                    checkApprox(a, 1.0, 0.001)
                    let b: f32 = 2.5
                    requireApprox(b, 2.52, 0.05)

                    checkApprox(5.02, 5.0, 0.001)
                    checkApprox(1.0, 1.0, -0.1)
                    let nan = 0.0 / 0.0
                    checkApprox(nan, 1.0, 0.1)
                }
                """,
        };

        var results = RunTestModules("approx.test.lumen", files);
        var diags = Assert.Single(results).Result.Diagnostics;
        Assert.Equal(3, diags.Count);
        Assert.Equal("Check failed: expected 5.0 ± 0.001, got 5.02", diags[0].Message);
        Assert.Contains("tolerance must be non-negative", diags[1].Message);
        Assert.Contains("got NaN", diags[2].Message);
    }

    [Fact]
    public void ErrorChecksCoverAnyExactNegatedListNoErrorAndOwningDrops()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["errors.test.lumen"] = """
                const E = error {
                    A,
                    B,
                    C,
                }

                const Guard = struct {
                    id: i32
                    fn deinit() {}
                }

                fn make(code: i32): E!Guard {
                    if (code == 1) {
                        return E.A
                    }
                    if (code == 2) {
                        return E.B
                    }
                    if (code == 3) {
                        return E.C
                    }
                    return Guard{code}
                }

                test "passing error checks with owning error unions" {
                    checkThrows(make(1))
                    checkThrowsAs(make(2), E.B)
                    checkThrowsNot(make(3), E.A)
                    checkThrowsNot(make(3), [E.A, E.B])
                    requireNothrow(make(10))
                }

                test "failing error checks report exact reasons" {
                    checkThrows(make(10))
                    checkThrowsAs(make(1), E.B)
                    checkThrowsNot(make(2), [E.A, E.B])
                    checkNothrow(make(3))
                }
                """,
        };

        var results = RunTestModules("errors.test.lumen", files);
        Assert.Equal(2, results.Count);
        Assert.True(results[0].Result.Succeeded);

        var diags = results[1].Result.Diagnostics;
        Assert.Equal(4, diags.Count);
        Assert.Equal("Check failed: expected an error, got ok", diags[0].Message);
        Assert.Equal("Check failed: expected error 'E.B', got 'E.A'", diags[1].Message);
        Assert.Equal("Check failed: expected an error other than [E.A, E.B], got 'E.B'", diags[2].Message);
        Assert.Equal("Check failed: expected ok, got error 'E.C'", diags[3].Message);
    }

    [Fact]
    public void RejectsInvalidErrorTagsAndEmptyExclusionLists()
    {
        const string badTag = """
            const E = error {
                A
            }
            fn f(): E!i32 => E.A
            test "bad" {
                checkThrowsAs(f(), E.Missing)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(badTag).Diagnostics, d => d.Code == SemanticAnalyzer.UnknownField);

        const string emptyList = """
            const E = error {
                A
            }
            fn f(): E!i32 => E.A
            test "empty" {
                checkThrowsNot(f(), [])
            }
            """;
        Assert.Contains(Pipeline.LowerResult(emptyList).Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch);

        const string nonUnion = """
            test "non union" {
                checkThrows(123)
            }
            """;
        Assert.Contains(Pipeline.LowerResult(nonUnion).Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch);
    }
}
