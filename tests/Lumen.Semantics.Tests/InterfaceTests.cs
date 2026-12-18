namespace Lumen.Semantics.Tests;

public class InterfaceTests
{
    [Fact]
    public void ResolvesForwardAndSelfReferentialInterfaceSignatures()
    {
        Assert.Empty(Analyze.Codes("type A interface {\n fn next(x: A): B\n}\ntype B interface {}\nfn use(x: A) {}"));
    }

    [Theory]
    [InlineData("const fn get(): i32 => 1", true)]
    [InlineData("fn get(): i32 => 1", false)]
    [InlineData("static fn get(): i32 => 1", false)]
    [InlineData("const fn get(): u8 => 1", false)]
    [InlineData("const fn get(x: i32): i32 => x", false)]
    public void ChecksStructuralConformance(string method, bool accepted)
    {
        var result = Analyze.Run($"type I interface {{\n const fn get(): i32\n}}\ntype S struct {{\n {method}\n}}\nlet x: I = S{{}}");
        Assert.Equal(accepted, result.Succeeded);
        if (!accepted) Assert.Contains(result.Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch);
    }

    [Fact]
    public void EmptyInterfaceAcceptsValuesAndWidening()
    {
        Assert.Empty(Analyze.Codes("type E interface {}\ntype I interface {\n fn f()\n}\ntype S struct {\n const fn f() {}\n}\nlet a: E = 1\nlet b: E = 1.5\nlet c: I = S{}\nlet d: E = c"));
    }

    [Fact]
    public void RejectsInterfaceNarrowing()
    {
        Assert.Contains(SemanticAnalyzer.TypeMismatch, Analyze.Codes("type E interface {}\ntype I interface {\n fn f()\n}\nlet a: E = 1\nlet b: I = a"));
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
        var source = "type I interface {\n fn f(x: i32): i32\n fn g()\n}\ntype S struct {\n fn f(x: i32): i32 => x\n fn g() {}\n}\nlet a: I = S{}\n" + operation;
        var result = Analyze.Run(source);
        Assert.Contains(result.Diagnostics, d => d.Code == code && d.Span.Length > 0);
    }

    [Fact]
    public void InterfaceCallsAndForwardInferredReturnsWork()
    {
        Assert.Empty(Analyze.Codes("type I interface {\n fn get(): i32\n}\ntype S struct {\n fn get() => later()\n}\nfn later() => 1\nfn use(x: I): i32 {\n return x.get()\n}\nlet x: I = S{}\nlet y = use(x)"));
    }

    [Fact]
    public void ParameterNamesAndVisibilityDoNotAffectMatching()
    {
        Assert.Empty(Analyze.Codes("type I interface {\n fn f(x: i32): i32\n}\ntype S struct {\n pub const fn f(y: i32): i32 => y\n}\nlet x: I = S{}"));
    }

    [Theory]
    [InlineData("type S struct {}", "fn f()")]
    [InlineData("type S struct {\n fn f(x: u8) {}\n}", "fn f(x: i32)")]
    [InlineData("type S struct {\n fn f() {}\n}", "fn f(): i32")]
    public void RejectsMissingOrIncompatibleMethods(string structure, string requirement)
    {
        var result = Analyze.Run($"type I interface {{\n {requirement}\n}}\n{structure}\nlet x: I = S{{}}");
        Assert.Contains(result.Diagnostics, d => d.Code == SemanticAnalyzer.TypeMismatch && d.Span.Length > 0);
    }

    [Fact]
    public void ResolvedInferredMethodCanSatisfyInterfaceDuringInference()
    {
        Assert.Empty(Analyze.Codes("type I interface {\n fn get(): i32\n}\ntype S struct {\n fn get() => later()\n}\nfn accept(x: I): i32 => x.get()\nfn first() => accept(S{})\nfn later() => 3\nlet x = first()"));
    }

    [Fact]
    public void InferenceCyclesRemainDiagnostics()
    {
        Assert.Contains(SemanticAnalyzer.InferenceCycle, Analyze.Codes("type S struct {\n fn a() => self.b()\n fn b() => self.a()\n}"));
    }

    [Theory]
    [InlineData("type A interface {}\ntype A interface {}", SemanticAnalyzer.DuplicateName)]
    [InlineData("type A struct {}\ntype A interface {}", SemanticAnalyzer.DuplicateName)]
    [InlineData("type i32 interface {}", SemanticAnalyzer.DuplicateName)]
    [InlineData("type A interface {\n fn f()\n fn f()\n}", SemanticAnalyzer.DuplicateMember)]
    [InlineData("type A interface {\n fn f(x: i32, x: i32)\n}", SemanticAnalyzer.DuplicateName)]
    [InlineData("type A interface {\n fn f(x: Missing)\n}", SemanticAnalyzer.UnknownType)]
    [InlineData("type A interface {\n fn f(): Missing\n}", SemanticAnalyzer.UnknownType)]
    [InlineData("fn f() {\n type A interface {}\n}", SemanticAnalyzer.NestedFunction)]
    public void RejectsInvalidDeclarations(string source, string code) => Assert.Contains(code, Analyze.Codes(source));
}
