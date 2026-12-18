using Lumen.Semantics;
using Lumen.VM.Ir;
using Lumen.VM.Lowering;

namespace Lumen.VM.Tests;

public class LoweringTests
{
    [Fact]
    public void DumpFirstProgram()
    {
        const string source = "let a = 10\nlet b = 20\nlet result = a + b * 2\n\nprint(result)";

        const string expected =
            "main (registers: 8):\n" +
            "  r0: i32 = const 10\n" +
            "  r1: i32 = copy r0  ; a\n" +
            "  r2: i32 = const 20\n" +
            "  r3: i32 = copy r2  ; b\n" +
            "  r4: i32 = const 2\n" +
            "  r5: i32 = mul r3, r4\n" +
            "  r6: i32 = add r1, r5\n" +
            "  r7: i32 = copy r6  ; result\n" +
            "  print r7\n";

        Assert.Equal(expected, IrPrinter.Print(Pipeline.Lower(source)));
    }

    [Fact]
    public void LowerUnaryMinus()
    {
        Assert.Equal(
            "main (registers: 3):\n  r0: i32 = const 1\n  r1: i32 = copy r0  ; a\n  r2: i32 = neg r1\n",
            IrPrinter.Print(Pipeline.Lower("let a = 1\n-a")));
    }

    [Fact]
    public void NegativeLiteralIsFolded()
    {
        Assert.Equal(
            "main (registers: 1):\n  r0: i32 = const -1\n",
            IrPrinter.Print(Pipeline.Lower("-1")));
    }

    [Theory]
    [InlineData("a", SemanticAnalyzer.UnknownName)]
    [InlineData("let a = b", SemanticAnalyzer.UnknownName)]
    [InlineData("let a = a", SemanticAnalyzer.UnknownName)]
    [InlineData("let a = 1\nlet a = 2", SemanticAnalyzer.DuplicateName)]
    [InlineData("foo(1)", SemanticAnalyzer.UnknownFunction)]
    [InlineData("print()", SemanticAnalyzer.WrongArgumentCount)]
    [InlineData("print(1, 2)", SemanticAnalyzer.WrongArgumentCount)]
    [InlineData("99999999999999999999", SemanticAnalyzer.LiteralOutOfRange)]
    [InlineData("let print = 1", SemanticAnalyzer.BuiltinNameReserved)]
    [InlineData("print(print(1))", SemanticAnalyzer.NoValue)]
    [InlineData("let a = print(1)", SemanticAnalyzer.NoValue)]
    public void ReportsSemanticErrors(string source, string code)
    {
        var result = Pipeline.LowerResult(source);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == code);
    }

    [Fact]
    public void ReportsAllErrorsWithSpans()
    {
        var result = Pipeline.LowerResult("let a = x\nlet b = y");

        Assert.Equal(2, result.Diagnostics.Count);
        Assert.Equal(8, result.Diagnostics[0].Span.Start);
        Assert.Equal(18, result.Diagnostics[1].Span.Start);
    }

    [Fact]
    public void FailedInitializerDoesNotCascade()
    {
        var result = Pipeline.LowerResult("let a = x\nprint(a)");

        Assert.Single(result.Diagnostics);
    }

    [Fact]
    public void DumpFunctionProgram()
    {
        const string source = "fn add(a: i32, b: i32): i32 {\n return a + b\n}\nlet x = add(1, 2)";

        const string expected =
            "main (registers: 4):\n" +
            "  r0: i32 = const 1\n" +
            "  r1: i32 = const 2\n" +
            "  r2: i32 = call add(r0, r1)\n" +
            "  r3: i32 = copy r2  ; x\n" +
            "add (registers: 3):\n" +
            "  r2: i32 = add r0, r1\n" +
            "  ret r2\n" +
            "  ret\n";

        Assert.Equal(expected, IrPrinter.Print(Pipeline.Lower(source)));
    }

    [Theory]
    [InlineData("fn f() {\n}\nfn f() {\n}", SemanticAnalyzer.DuplicateName)]
    [InlineData("fn f(a: i32, a: i32) {\n}", SemanticAnalyzer.DuplicateName)]
    [InlineData("fn print() {\n}", SemanticAnalyzer.BuiltinNameReserved)]
    [InlineData("fn f(a: i32) {\n}\nf()", SemanticAnalyzer.WrongArgumentCount)]
    [InlineData("g(1)", SemanticAnalyzer.UnknownFunction)]
    [InlineData("fn f(a: bool) {\n}", SemanticAnalyzer.UnknownType)]
    [InlineData("fn f(): text {\n return 1\n}", SemanticAnalyzer.UnknownType)]
    [InlineData("fn f(): i32 {\n}", SemanticAnalyzer.MissingReturn)]
    [InlineData("fn f(): i32 {\n return\n}", SemanticAnalyzer.ReturnValueMismatch)]
    [InlineData("fn f() {\n return 1\n}", SemanticAnalyzer.ReturnValueMismatch)]
    [InlineData("return 1", SemanticAnalyzer.ReturnOutsideFunction)]
    [InlineData("fn f() {\n fn g() {\n }\n}", SemanticAnalyzer.NestedFunction)]
    [InlineData("fn f() {\n}\nlet x = f()", SemanticAnalyzer.NoValue)]
    [InlineData("fn f() {\n print(outer)\n}\nlet outer = 1", SemanticAnalyzer.UnknownName)]
    public void ReportsFunctionErrors(string source, string code)
    {
        var result = Pipeline.LowerResult(source);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == code);
    }
}
