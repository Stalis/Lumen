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

    [Fact]
    public void RunsFunctionProgramFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "testdata", "02_function.lumen")))
            dir = dir.Parent ?? throw new FileNotFoundException("testdata/02_function.lumen");

        var (output, diagnostics) = Pipeline.Run(File.ReadAllText(Path.Combine(dir.FullName, "testdata", "02_function.lumen")));

        Assert.Empty(diagnostics);
        Assert.Equal("50\n", output);
    }

    [Fact]
    public void FunctionCanBeCalledBeforeItsDeclaration()
    {
        var (output, _) = Pipeline.Run("print(twice(4))\nfn twice(x: i32): i32 {\n return x * 2\n}");

        Assert.Equal("8\n", output);
    }

    [Fact]
    public void SupportsRecursionAndNestedCalls()
    {
        const string source =
            "fn sum(n: i32): i32 {\n let r = sumTo(n)\n return r\n}\n" +
            "fn sumTo(n: i32): i32 {\n return n + sumRest(n)\n}\n" +
            "fn sumRest(n: i32): i32 {\n return 0 - n\n}\n" +
            "print(sum(3))";

        Assert.Equal("0\n", Pipeline.Run(source).Output);
    }

    [Fact]
    public void VoidFunctionCanPrint()
    {
        var (output, _) = Pipeline.Run("fn show(x: i32) {\n print(x)\n return\n}\nshow(7)");

        Assert.Equal("7\n", output);
    }

    [Fact]
    public void RunawayRecursionIsRuntimeDiagnostic()
    {
        var (_, diagnostics) = Pipeline.Run("fn f(x: i32): i32 {\n return f(x)\n}\nprint(f(1))");

        Assert.Equal(IrInterpreter.CallDepthExceeded, Assert.Single(diagnostics).Code);
    }

    [Fact]
    public void OverflowInsideCalleeIsReported()
    {
        var (_, diagnostics) = Pipeline.Run("fn f(x: i32): i32 {\n return x + 1\n}\nprint(f(9223372036854775807))");

        Assert.Equal(IrInterpreter.Overflow, Assert.Single(diagnostics).Code);
    }
}
