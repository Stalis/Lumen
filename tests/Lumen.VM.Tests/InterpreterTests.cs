using Lumen.VM.Interpreter;

namespace Lumen.VM.Tests;

public class InterpreterTests
{
    [Fact]
    public void FirstProgramPrintsFifty()
    {
        var (output, diagnostics) = Pipeline.Run("let a = 10\nlet b = 20\nlet result = a + b * 2\n\nprint(result)");

        Assert.Empty(diagnostics);
        Assert.Equal("50\n", output);
    }

    [Theory]
    [InlineData("print(1 + 2 * 3)", "7")]
    [InlineData("print((1 + 2) * 3)", "9")]
    [InlineData("print(10 - 3 - 2)", "5")]
    [InlineData("print(100 / 5 / 2)", "10")]
    [InlineData("print(7 / 2)", "3")]
    [InlineData("print(-7 / 2)", "-3")]
    [InlineData("print(-(1 + 2))", "-3")]
    [InlineData("print(1 - -2)", "3")]
    [InlineData("let a = 3\nlet b = a * a\nprint(b + a)", "12")]
    [InlineData("print(9223372036854775807)", "9223372036854775807")]
    public void Evaluates(string source, string expected)
    {
        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal(expected + "\n", output);
    }

    [Fact]
    public void MultiplePrints()
    {
        Assert.Equal("1\n2\n", Pipeline.Run("print(1)\nprint(2)").Output);
    }

    [Fact]
    public void BareExpressionStatementIsEvaluatedAndDiscarded()
    {
        var (output, diagnostics) = Pipeline.Run("1 + 2");

        Assert.Empty(diagnostics);
        Assert.Equal("", output);
    }

    [Fact]
    public void DivisionByZeroIsRuntimeDiagnostic()
    {
        var (output, diagnostics) = Pipeline.Run("print(1)\nprint(1 / 0)");

        Assert.Equal("1\n", output);
        var d = Assert.Single(diagnostics);
        Assert.Equal(IrInterpreter.DivisionByZero, d.Code);
        Assert.Equal(15, d.Span.Start);
    }

    [Theory]
    [InlineData("print(9223372036854775807 + 1)")]
    [InlineData("print(9223372036854775807 * 2)")]
    [InlineData("print(-9223372036854775807 - 2)")]
    public void OverflowIsRuntimeDiagnostic(string source)
    {
        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Equal("", output);
        Assert.Equal(IrInterpreter.Overflow, Assert.Single(diagnostics).Code);
    }
}
