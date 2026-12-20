namespace Lumen.Semantics.Tests;

public class TypeTests
{
    private static LumenType LetType(string source) =>
        ((TypedLet)Analyze.Ok(source).TopLevel[^1]).Initializer.Type;

    [Theory]
    [InlineData("let a = 1", "i32")]
    [InlineData("let a = 1.5", "f64")]
    [InlineData("let a: u8 = 1", "u8")]
    [InlineData("let a: i64 = 1 + 2 * 3", "i64")]
    [InlineData("let a: f32 = 1.5 + 2.0", "f32")]
    [InlineData("let a: u16 = 1\nlet b = a + 1", "u16")]
    [InlineData("let a: u16 = 1\nlet b = 1 + a", "u16")]
    [InlineData("let a: i8 = -128", "i8")]
    [InlineData("let a: u32 = 4294967295", "u32")]
    [InlineData("let a: u64 = 18446744073709551615", "u64")]
    [InlineData("let a: i64 = -9223372036854775808", "i64")]
    [InlineData("fn f(x: u8): u8 {\n return x + 1\n}\nlet a = f(2)", "u8")]
    public void InfersTypes(string source, string expected) => Assert.Equal(expected, LetType(source).Name);

    [Theory]
    [InlineData("let a: i8 = 127")]
    [InlineData("let a: i8 = -128")]
    [InlineData("let a: u8 = 255")]
    [InlineData("let a: i16 = 32767")]
    [InlineData("let a: u16 = 65535")]
    [InlineData("let a = 2147483647")]
    [InlineData("let a = -2147483648")]
    public void AcceptsBoundaryLiterals(string source) => Assert.Empty(Analyze.Codes(source));

    [Theory]
    [InlineData("let a: i8 = 128")]
    [InlineData("let a: i8 = -129")]
    [InlineData("let a: u8 = 256")]
    [InlineData("let a: u8 = -1")]
    [InlineData("let a: i16 = 32768")]
    [InlineData("let a: u16 = 65536")]
    [InlineData("let a = 2147483648")]
    [InlineData("let a = -2147483649")]
    [InlineData("let a: u32 = 4294967296")]
    [InlineData("let a: i64 = 9223372036854775808")]
    [InlineData("let a: u64 = 18446744073709551616")]
    public void RejectsOutOfRangeLiterals(string source)
        => Assert.Contains(SemanticAnalyzer.LiteralOutOfRange, Analyze.Codes(source));

    [Fact]
    public void RejectsFloatLiteralOutOfF32Range() =>
        Assert.Contains(
            SemanticAnalyzer.LiteralOutOfRange,
            Analyze.Codes("let a: f32 = 340282366920938463463374607431768211456.0"));

    [Theory]
    [InlineData("let a: i32 = 1\nlet b: i64 = 2\nlet c = a + b", SemanticAnalyzer.OperandMismatch)]
    [InlineData("let a: f32 = 1.0\nlet b: f64 = 2.0\nlet c = a * b", SemanticAnalyzer.OperandMismatch)]
    [InlineData("let a: u8 = 1\nlet b: i32 = a", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: f32 = 1", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: i32 = 1.5", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: i32 = 1\nlet b = a + 1.5", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: u8 = 1\nlet b = -a", SemanticAnalyzer.NegateUnsigned)]
    [InlineData("let a: u8 = -(1 + 2)", SemanticAnalyzer.NegateUnsigned)]
    [InlineData("let a: bool = 1", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: string = 1", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: i32 = true", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a: i32 = \"hi\"", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = -true", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = -\"hi\"", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = true + false", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = \"a\" + \"b\"", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = true\na += false", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let a = \"a\"\na += \"b\"", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(x: u8) {\n}\nlet a: i32 = 1\nf(a)", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(): u8 {\n return 300\n}", SemanticAnalyzer.LiteralOutOfRange)]
    [InlineData("fn f(): u8 {\n let a: i32 = 1\n return a\n}", SemanticAnalyzer.TypeMismatch)]
    public void ReportsTypeErrors(string source, string code) => Assert.Contains(code, Analyze.Codes(source));

    [Fact]
    public void DoesNotCascadeAfterAnError()
    {
        var codes = Analyze.Codes("let a: u8 = 300\nlet b = a + 1\nprint(b)");

        Assert.Equal([SemanticAnalyzer.LiteralOutOfRange], codes);
    }

    [Fact]
    public void PrintAcceptsAnyNumericType() =>
        Assert.Empty(Analyze.Codes("let a: u8 = 1\nlet b: f32 = 1.5\nprint(a)\nprint(b)\nprint(2)\nprint(2.5)"));

    [Fact]
    public void BoolAndStringTypingAndPrintWork()
    {
        Assert.Equal("bool", LetType("let a = true").Name);
        Assert.Equal("bool", LetType("let a: bool = false").Name);
        Assert.Equal("string", LetType("let a = \"rubber\"").Name);
        Assert.Equal("string", LetType("let a: string = \"\"").Name);
        Assert.Empty(Analyze.Codes("const S = struct {\n flag: bool\n name: string\n}\nlet s = S{true, \"ok\"}\nprint(s.flag)\nprint(s.name)"));
    }

    [Fact]
    public void NegativeLiteralIsFoldedAndRetyped()
    {
        var let = (TypedLet)Analyze.Ok("let a: i8 = -128").TopLevel[0];

        var literal = Assert.IsType<TypedInt>(let.Initializer);
        Assert.Equal(-128, literal.Value);
        Assert.Equal(LumenType.I8, literal.Type);
    }

    [Fact]
    public void UsizeIsDistinctUnsigned64BitType()
    {
        Assert.Equal("usize", LetType("let a: usize = 10").Name);
        Assert.Empty(Analyze.Codes("let a: usize = 18446744073709551615\nlet b = a >= 0"));
        Assert.Contains(SemanticAnalyzer.LiteralOutOfRange, Analyze.Codes("let a: usize = -1"));
        Assert.Contains(SemanticAnalyzer.NegateUnsigned, Analyze.Codes("let a: usize = 1\nlet b = -a"));
        Assert.Contains(SemanticAnalyzer.TypeMismatch, Analyze.Codes("let a: u64 = 1\nlet b: usize = a"));
        Assert.Contains(SemanticAnalyzer.OperandMismatch, Analyze.Codes("let a: usize = 1\nlet b: i32 = 1\nlet c = a >= b"));
    }

    [Theory]
    [InlineData("let ok = 1 < 2")]
    [InlineData("let ok = 1.0 <= 2.0")]
    [InlineData("let ok = true == false")]
    [InlineData("let ok = \"a\" != \"b\"")]
    [InlineData("let a: usize = 3\nlet ok = a >= 2")]
    [InlineData("fn f(x: i32): i32 {\n if (x > 0) {\n return 1\n } else {\n return 0\n }\n}")]
    [InlineData("if (true) {\n let x = 1\n print(x)\n} else {\n let x = 2\n print(x)\n}\nlet x = 3\nprint(x)")]
    public void ValidComparisonsAndIfStatements(string source) => Assert.Empty(Analyze.Codes(source));

    [Theory]
    [InlineData("let ok = 1 < 2.0", SemanticAnalyzer.OperandMismatch)]
    [InlineData("let ok = true < false", SemanticAnalyzer.TypeMismatch)]
    [InlineData("let ok = \"a\" >= \"b\"", SemanticAnalyzer.TypeMismatch)]
    [InlineData("if (1) {\n print(1)\n}", SemanticAnalyzer.TypeMismatch)]
    [InlineData("fn f(x: i32): i32 {\n if (x > 0) {\n return 1\n }\n}", SemanticAnalyzer.MissingReturn)]
    [InlineData("if (true) {\n let x = 1\n}\nprint(x)", SemanticAnalyzer.UnknownName)]
    public void InvalidComparisonsAndIfStatements(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));

    [Theory]
    [InlineData("while (1) {}", SemanticAnalyzer.TypeMismatch)]
    [InlineData("for (1) {}", SemanticAnalyzer.TypeMismatch)]
    [InlineData("for (let i = 0; i < 3; i += 1) {}\nprint(i)", SemanticAnalyzer.UnknownName)]
    [InlineData("for (true) {\n let x = 1\n}\nprint(x)", SemanticAnalyzer.UnknownName)]
    [InlineData("break", SemanticAnalyzer.ControlFlowOutsideLoop)]
    [InlineData("continue", SemanticAnalyzer.ControlFlowOutsideLoop)]
    [InlineData("fn f() {\n if (true) {\n break\n }\n}", SemanticAnalyzer.ControlFlowOutsideLoop)]
    [InlineData("comptime fn Spin(): usize {\n for {\n }\n return 0\n}\nconst X = Spin()", SemanticAnalyzer.ComptimeDepthExceeded)]
    public void RejectsInvalidLoopsAndControlFlow(string source, string code) =>
        Assert.Contains(code, Analyze.Codes(source));
}
