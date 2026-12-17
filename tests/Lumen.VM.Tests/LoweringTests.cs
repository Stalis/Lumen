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
            "  r0 = const 10\n" +
            "  r1 = copy r0  ; a\n" +
            "  r2 = const 20\n" +
            "  r3 = copy r2  ; b\n" +
            "  r4 = const 2\n" +
            "  r5 = mul r3, r4\n" +
            "  r6 = add r1, r5\n" +
            "  r7 = copy r6  ; result\n" +
            "  print r7\n";

        Assert.Equal(expected, IrPrinter.Print(Pipeline.Lower(source)));
    }

    [Fact]
    public void LowerUnaryMinus()
    {
        Assert.Equal(
            "main (registers: 2):\n  r0 = const 1\n  r1 = neg r0\n",
            IrPrinter.Print(Pipeline.Lower("-1")));
    }

    [Theory]
    [InlineData("a", IrLowerer.UnknownName)]
    [InlineData("let a = b", IrLowerer.UnknownName)]
    [InlineData("let a = a", IrLowerer.UnknownName)]
    [InlineData("let a = 1\nlet a = 2", IrLowerer.DuplicateName)]
    [InlineData("foo(1)", IrLowerer.UnknownFunction)]
    [InlineData("print()", IrLowerer.WrongArgumentCount)]
    [InlineData("print(1, 2)", IrLowerer.WrongArgumentCount)]
    [InlineData("99999999999999999999", IrLowerer.LiteralOutOfRange)]
    [InlineData("let print = 1", IrLowerer.BuiltinNameReserved)]
    [InlineData("print(print(1))", IrLowerer.NoValue)]
    [InlineData("let a = print(1)", IrLowerer.NoValue)]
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
            "  r0 = const 1\n" +
            "  r1 = const 2\n" +
            "  r2 = call add(r0, r1)\n" +
            "  r3 = copy r2  ; x\n" +
            "add (registers: 3):\n" +
            "  r2 = add r0, r1\n" +
            "  ret r2\n" +
            "  ret\n";

        Assert.Equal(expected, IrPrinter.Print(Pipeline.Lower(source)));
    }

    [Theory]
    [InlineData("fn f() {\n}\nfn f() {\n}", IrLowerer.DuplicateName)]
    [InlineData("fn f(a: i32, a: i32) {\n}", IrLowerer.DuplicateName)]
    [InlineData("fn print() {\n}", IrLowerer.BuiltinNameReserved)]
    [InlineData("fn f(a: i32) {\n}\nf()", IrLowerer.WrongArgumentCount)]
    [InlineData("g(1)", IrLowerer.UnknownFunction)]
    [InlineData("fn f(a: bool) {\n}", IrLowerer.UnknownType)]
    [InlineData("fn f(): text {\n return 1\n}", IrLowerer.UnknownType)]
    [InlineData("fn f(): i32 {\n}", IrLowerer.MissingReturn)]
    [InlineData("fn f(): i32 {\n return\n}", IrLowerer.ReturnValueMismatch)]
    [InlineData("fn f() {\n return 1\n}", IrLowerer.ReturnValueMismatch)]
    [InlineData("return 1", IrLowerer.ReturnOutsideFunction)]
    [InlineData("fn f() {\n fn g() {\n }\n}", IrLowerer.NestedFunction)]
    [InlineData("fn f() {\n}\nlet x = f()", IrLowerer.NoValue)]
    [InlineData("fn f() {\n print(outer)\n}\nlet outer = 1", IrLowerer.UnknownName)]
    public void ReportsFunctionErrors(string source, string code)
    {
        var result = Pipeline.LowerResult(source);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == code);
    }
}
