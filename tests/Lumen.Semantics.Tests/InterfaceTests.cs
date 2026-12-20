namespace Lumen.Semantics.Tests;

public class InterfaceTests
{
    [Fact]
    public void ResolvesForwardAndSelfReferentialInterfaceSignatures()
    {
        Assert.Empty(Analyze.Codes("const A = interface {\n fn next(x: A): B\n}\nconst B = interface {}\nfn use(x: A) {}"));
    }

    [Theory]
    [InlineData("const fn get(): i32 => 1", true)]
    [InlineData("fn get(): i32 => 1", false)]
    [InlineData("static fn get(): i32 => 1", false)]
    [InlineData("const fn get(): u8 => 1", false)]
    [InlineData("const fn get(x: i32): i32 => x", false)]
    public void ChecksStructuralConformance(string method, bool accepted)
    {
        var result = Analyze.Run($"const I = interface {{\n const fn get(): i32\n}}\nconst S = struct {{\n {method}\n}}\nlet x: I = S{{}}");
        Assert.Equal(accepted, result.Succeeded);
        if (!accepted) Assert.Contains(result.Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch);
    }

    [Fact]
    public void EmptyInterfaceAcceptsValuesAndWidening()
    {
        Assert.Empty(Analyze.Codes("const E = interface {}\nconst I = interface {\n fn f()\n}\nconst S = struct {\n const fn f() {}\n}\nlet a: E = 1\nlet b: E = 1.5\nlet c: I = S{}\nlet d: E = c"));
    }

    [Fact]
    public void RejectsInterfaceNarrowing()
    {
        Assert.Contains(SemanticAnalyzer.TypeMismatch, Analyze.Codes("const E = interface {}\nconst I = interface {\n fn f()\n}\nlet a: E = 1\nlet b: I = a"));
    }

    [Theory]
    [InlineData("a.f()", SemanticAnalyzer.WrongArgumentCount)]
    [InlineData("a.f(1.5)", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let x = a.g()", SemanticAnalyzer.NoValue)]
    [InlineData("a.x", SemanticAnalyzer.UnknownField)]
    [InlineData("a.missing()", SemanticAnalyzer.UnknownMethod)]
    [InlineData("let x = -a", SemanticAnalyzer.StructNotSupported)]
    [InlineData("let x = a + 1", SemanticAnalyzer.StructNotSupported)]
    [InlineData("a += a", SemanticAnalyzer.StructNotSupported)]
    [InlineData("print(a)", SemanticAnalyzer.StructNotSupported)]
    public void InvalidInterfaceOperationsAreDiagnosed(string operation, string code)
    {
        var source = "const I = interface {\n fn f(x: i32): i32\n fn g()\n}\nconst S = struct {\n fn f(x: i32): i32 => x\n fn g() {}\n}\nlet a: I = S{}\n" + operation;
        var result = Analyze.Run(source);
        Assert.Contains(result.Diagnostics, d => d.Code == code && d.Span.Length > 0);
    }

    [Fact]
    public void InterfaceCallsAndForwardInferredReturnsWork()
    {
        Assert.Empty(Analyze.Codes("const I = interface {\n fn get(): i32\n}\nconst S = struct {\n fn get() => later()\n}\nfn later() => 1\nfn use(x: I): i32 {\n return x.get()\n}\nlet x: I = S{}\nlet y = use(x)"));
    }

    [Fact]
    public void ParameterNamesAndVisibilityDoNotAffectMatching()
    {
        Assert.Empty(Analyze.Codes("const I = interface {\n fn f(x: i32): i32\n}\nconst S = struct {\n pub const fn f(y: i32): i32 => y\n}\nlet x: I = S{}"));
    }

    [Theory]
    [InlineData("const S = struct {}", "fn f()")]
    [InlineData("const S = struct {\n fn f(x: u8) {}\n}", "fn f(x: i32)")]
    [InlineData("const S = struct {\n fn f() {}\n}", "fn f(): i32")]
    public void RejectsMissingOrIncompatibleMethods(string structure, string requirement)
    {
        var result = Analyze.Run($"const I = interface {{\n {requirement}\n}}\n{structure}\nlet x: I = S{{}}");
        Assert.Contains(result.Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch && d.Span.Length > 0);
    }

    [Fact]
    public void ResolvedInferredMethodCanSatisfyInterfaceDuringInference()
    {
        Assert.Empty(Analyze.Codes("const I = interface {\n fn get(): i32\n}\nconst S = struct {\n fn get() => later()\n}\nfn accept(x: I): i32 => x.get()\nfn first() => accept(S{})\nfn later() => 3\nlet x = first()"));
    }

    [Fact]
    public void InferenceCyclesRemainDiagnostics()
    {
        Assert.Contains(SemanticAnalyzer.InferenceCycle, Analyze.Codes("const S = struct {\n fn a() => self.b()\n fn b() => self.a()\n}"));
    }

    [Theory]
    [InlineData("const A = interface {}\nconst A = interface {}", SemanticAnalyzer.DuplicateName)]
    [InlineData("const A = struct {}\nconst A = interface {}", SemanticAnalyzer.DuplicateName)]
    [InlineData("const i32 = interface {}", SemanticAnalyzer.DuplicateName)]
    [InlineData("const A = interface {\n fn f()\n fn f()\n}", SemanticAnalyzer.DuplicateMember)]
    [InlineData("const A = interface {\n fn f(x: i32, x: i32)\n}", SemanticAnalyzer.DuplicateName)]
    [InlineData("const A = interface {\n fn f(x: Missing)\n}", SemanticAnalyzer.UnknownType)]
    [InlineData("const A = interface {\n fn f(): Missing\n}", SemanticAnalyzer.UnknownType)]
    [InlineData("fn f() {\n const A = interface {}\n}", SemanticAnalyzer.NestedFunction)]
    public void RejectsInvalidDeclarations(string source, string code) => Assert.Contains(code, Analyze.Codes(source));

    [Fact]
    public void AdvancedFixtureRejectsOnlyBall()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "testdata", "04_interfaces_advanced.lumen");
        var source = File.ReadAllText(path);
        var result = Analyze.Run(source);
        Assert.False(result.Succeeded);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(SemanticAnalyzer.TypeMismatch, diagnostic.Code);
        Assert.Contains("Ball", diagnostic.Message);
        Assert.Contains("Holdable", diagnostic.Message);
        Assert.Equal("Holdable", source.Substring(diagnostic.Span.Start, diagnostic.Span.Length));
    }

    [Theory]
    [InlineData("const I = interface {\n const fn f(): bool\n}\nconst S = struct implements I {\n const fn f(): bool => true\n}", null)]
    [InlineData("const I = interface {\n fn f()\n}\nconst S = struct implements I {\n fn f() {}\n}", null)]
    [InlineData("const I = interface {\n const fn f()\n}\nconst S = struct implements I {\n fn f() {}\n}", SemanticAnalyzer.TypeMismatch)]
    [InlineData("const I = interface {}\nconst S = struct implements I, I {}", SemanticAnalyzer.DuplicateName)]
    [InlineData("const S = struct implements Missing {}", SemanticAnalyzer.UnknownType)]
    [InlineData("const Other = struct {}\nconst S = struct implements Other {}", SemanticAnalyzer.TypeMismatch)]
    [InlineData("const S = struct implements i32 {}", SemanticAnalyzer.TypeMismatch)]
    public void ChecksImplementsClauses(string source, string? expectedCode)
    {
        var codes = Analyze.Codes(source);
        if (expectedCode is null)
            Assert.Empty(codes);
        else
            Assert.Contains(expectedCode, codes);
    }

    [Fact]
    public void EmptyInterfaceAcceptsBoolAndString()
    {
        Assert.Empty(Analyze.Codes("const Any = interface {}\nlet a: Any = true\nlet b: Any = \"rubber\""));
    }
}
