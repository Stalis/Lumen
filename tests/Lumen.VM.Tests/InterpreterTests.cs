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
    [InlineData("let a: i64 = 9223372036854775807\nprint(a)", "9223372036854775807")]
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
    [InlineData("let a: i64 = 9223372036854775807\nprint(a + 1)")]
    [InlineData("let a: i64 = 9223372036854775807\nprint(a * 2)")]
    [InlineData("let a: i64 = -9223372036854775807\nprint(a - 2)")]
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
        while (!File.Exists(Path.Combine(dir.FullName, "examples", "02_functions.lumen")))
            dir = dir.Parent ?? throw new FileNotFoundException("examples/02_functions.lumen");

        var (output, diagnostics) = Pipeline.Run(File.ReadAllText(Path.Combine(dir.FullName, "examples", "02_functions.lumen")));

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
        var (_, diagnostics) = Pipeline.Run("fn f(x: i64): i64 {\n return x + 1\n}\nprint(f(9223372036854775807))");

        Assert.Equal(IrInterpreter.Overflow, Assert.Single(diagnostics).Code);
    }

    [Theory]
    [InlineData("let a: i8 = 127\nprint(a + 1)")]
    [InlineData("let a: i8 = -128\nprint(a - 1)")]
    [InlineData("let a: i8 = -128\nprint(-a)")]
    [InlineData("let a: i8 = -128\nprint(a / -1)")]
    [InlineData("let a: u8 = 0\nprint(a - 1)")]
    [InlineData("let a: u8 = 200 + 100\nprint(a)")]
    [InlineData("let a: u8 = 16\nprint(a * a)")]
    [InlineData("let a: u16 = 65535\nprint(a + 1)")]
    [InlineData("let a: i32 = 2147483647\nprint(a + 1)")]
    [InlineData("let a: u32 = 4294967295\nprint(a + 1)")]
    [InlineData("let a: u64 = 18446744073709551615\nprint(a + 1)")]
    [InlineData("let a: u64 = 0\nprint(a - 1)")]
    [InlineData("let a: i64 = -9223372036854775808\nprint(a / -1)")]
    public void OverflowTrapsAtTypeWidth(string source)
    {
        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Equal("", output);
        Assert.Equal(IrInterpreter.Overflow, Assert.Single(diagnostics).Code);
    }

    [Theory]
    [InlineData("let a: i8 = 126\nprint(a + 1)", "127")]
    [InlineData("let a: i8 = -128\nprint(a)", "-128")]
    [InlineData("let a: u8 = 255\nprint(a)", "255")]
    [InlineData("let a: u8 = 250\nlet b: u8 = 5\nprint(a + b)", "255")]
    [InlineData("let a: u16 = 65535\nprint(a)", "65535")]
    [InlineData("let a: i16 = -32768\nprint(a)", "-32768")]
    [InlineData("let a: u32 = 4294967295\nprint(a)", "4294967295")]
    [InlineData("let a: u64 = 18446744073709551615\nprint(a)", "18446744073709551615")]
    [InlineData("let a: u64 = 9223372036854775808\nprint(a + 1)", "9223372036854775809")]
    [InlineData("let a: i64 = -9223372036854775808\nprint(a)", "-9223372036854775808")]
    [InlineData("let a: u8 = 7\nprint(a / 2)", "3")]
    public void SizedIntegers(string source, string expected) =>
        Assert.Equal(expected + "\n", Pipeline.Run(source).Output);

    [Theory]
    [InlineData("print(1.5)", "1.5")]
    [InlineData("print(3.0)", "3.0")]
    [InlineData("print(1.5 + 2.25)", "3.75")]
    [InlineData("print(1.0 / 4.0)", "0.25")]
    [InlineData("print(-2.5 * 2.0)", "-5.0")]
    [InlineData("let a: f32 = 0.1\nprint(a)", "0.1")]
    [InlineData("let a = 0.1\nlet b = 0.2\nprint(a + b)", "0.30000000000000004")]
    [InlineData("let a: f32 = 0.1\nlet b: f32 = 0.2\nprint(a + b)", "0.3")]
    [InlineData("let a: f32 = 16777216.0\nprint(a + 1.0)", "16777216.0")]
    [InlineData("let a: f64 = 16777216.0\nprint(a + 1.0)", "16777217.0")]
    [InlineData("let z = 0.0\nprint(1.0 / z)", "Infinity")]
    [InlineData("let z = 0.0\nprint(-1.0 / z)", "-Infinity")]
    [InlineData("let z = 0.0\nprint(z / z)", "NaN")]
    public void Floats(string source, string expected)
    {
        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal(expected + "\n", output);
    }

    [Fact]
    public void TypedFunctionsRoundTripValues()
    {
        const string source =
            "fn scale(x: f32, k: f32): f32 {\n return x * k\n}\n" +
            "fn inc(x: u8): u8 {\n return x + 1\n}\n" +
            "print(scale(1.5, 2.0))\nprint(inc(254))\nprint(inc(255))";

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Equal("3.0\n255\n", output);
        Assert.Equal(IrInterpreter.Overflow, Assert.Single(diagnostics).Code);
    }

    [Fact]
    public void EvaluatesComparisonsUsizeAndIfElse()
    {
        const string source =
            "let big: usize = 18446744073709551615\n" +
            "print(big > 10)\n" +
            "print(1 < 2)\n" +
            "print(2 <= 2)\n" +
            "print(2 >= 3)\n" +
            "print(\"hi\" == \"hi\")\n" +
            "print(true != false)\n" +
            "let z = 0.0\n" +
            "let nan = z / z\n" +
            "print(nan == nan)\n" +
            "print(nan != nan)\n" +
            "fn classify(x: i32): i32 {\n" +
            " if (x < 0) {\n return -1\n } else if (x == 0) {\n return 0\n } else {\n return 1\n }\n" +
            "}\n" +
            "print(classify(-5))\n" +
            "print(classify(0))\n" +
            "print(classify(7))";

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("true\ntrue\ntrue\nfalse\ntrue\ntrue\nfalse\ntrue\n-1\n0\n1\n", output);
    }

    [Fact]
    public void FloatEqualityUsesExactIeeeSemantics()
    {
        const string source = """
            let zero = 0.0
            let nan = zero / zero
            let inf = 1.0 / zero
            print(zero == -zero)
            print(nan == nan)
            print(nan != nan)
            print(inf == inf)
            print(0.1 == 0.10000000000000002)
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("true\nfalse\ntrue\ntrue\nfalse\n", output);
    }

    [Fact]
    public void EvaluatesUnifiedLoopsBreakContinueAndComptimeFactorial()
    {
        const string source = """
            comptime fn Factorial(n: usize): usize {
                let acc: usize = 1
                for (let i: usize = 2; i <= n; i += 1) {
                    acc *= i
                }
                return acc
            }

            const Fact5 = Factorial(5)
            print(Fact5)

            let w = 0
            while (w < 3) {
                w += 1
            }
            print(w)

            let f = 0
            for (f < 4) {
                f += 2
            }
            print(f)

            let sum = 0
            for (let i = 0; i < 6; i += 1) {
                if (i == 2) {
                    continue
                }
                if (i == 5) {
                    break
                }
                sum += i
            }
            print(sum)

            let n = 0
            for {
                n += 1
                if (n == 3) {
                    break
                }
            }
            print(n)
            """;

        var (output, diagnostics) = Pipeline.Run(source);

        Assert.Empty(diagnostics);
        Assert.Equal("120\n3\n4\n8\n3\n", output);
    }
}
