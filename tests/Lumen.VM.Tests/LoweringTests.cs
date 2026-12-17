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
}
