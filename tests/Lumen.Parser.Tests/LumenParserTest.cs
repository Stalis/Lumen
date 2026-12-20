using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;
using Xunit;

namespace Lumen.Parser.Tests;

public class LumenParserTests
{
    private static string Parse(string source)
    {
        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return AstPrinter.Print(result.Program!);
    }

    [Fact]
    public void ParseFirstProgram()
    {
        const string source = "let a = 10\nlet b = 20\nlet result = a + b * 2\n\nprint(result)";

        Assert.Equal(
            "(let a 10)\n(let b 20)\n(let result (+ a (* b 2)))\n(call print result)",
            Parse(source));
    }

    [Theory]
    [InlineData("1 + 2 * 3", "(+ 1 (* 2 3))")]
    [InlineData("1 * 2 + 3", "(+ (* 1 2) 3)")]
    [InlineData("(1 + 2) * 3", "(* (+ 1 2) 3)")]
    [InlineData("1 - 2 - 3", "(- (- 1 2) 3)")]
    [InlineData("8 / 4 / 2", "(/ (/ 8 4) 2)")]
    [InlineData("-a * 2", "(* (neg a) 2)")]
    [InlineData("1 - -2", "(- 1 (neg 2))")]
    [InlineData("f()", "(call f)")]
    [InlineData("f(1, g(2) + 3)", "(call f 1 (+ (call g 2) 3))")]
    public void ParseExpressions(string source, string expected) =>
        Assert.Equal(expected, Parse(source));

    [Fact]
    public void AcceptCrLfAndBlankLines()
    {
        Assert.Equal("(let a 1)\n(let b 2)", Parse("\r\n\r\nlet a = 1\r\n\r\nlet b = 2\r\n\r\n"));
    }

    [Fact]
    public void EmptySourceIsEmptyProgram()
    {
        var result = LumenParser.ParseProgram("");

        Assert.True(result.Succeeded);
        Assert.Empty(result.Program!.Statements);
    }

    [Fact]
    public void KeywordPrefixedNamesAreIdentifiers()
    {
        Assert.Equal("(let letter 1)", Parse("let letter = 1"));
    }

    [Fact]
    public void SpansCoverSourceText()
    {
        const string source = "let a = 1 + 2";
        var let = Assert.IsType<LetStatement>(
            Assert.Single(LumenParser.ParseProgram(source).Program!.Statements));

        Assert.Equal(new TextSpan(0, source.Length), let.Span);
        Assert.Equal(new TextSpan(8, 5), let.Initializer.Span);
    }

    [Theory]
    [InlineData("let = 1")]
    [InlineData("let a 1")]
    [InlineData("let a =")]
    [InlineData("1 +")]
    [InlineData("(1 + 2")]
    [InlineData("f(1,)")]
    [InlineData("let a = 1 2")]
    [InlineData("let a = 1 let b = 2")]
    [InlineData("fn")]
    public void SyntaxErrorsProduceDiagnostics(string source)
    {
        var result = LumenParser.ParseProgram(source);

        Assert.False(result.Succeeded);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(LumenParser.SyntaxErrorCode, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public void LexicalErrorsProduceDiagnostics()
    {
        var result = LumenParser.ParseProgram("let a = 1 $ 2");

        Assert.False(result.Succeeded);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(LumenParser.LexicalErrorCode, diagnostic.Code);
        Assert.Equal(10, diagnostic.Span.Start);
    }

    [Fact]
    public void ParseFunctionProgramFile()
    {
        var source = File.ReadAllText(Common.GetTestDataFile("02_functions.lumen"));

        Assert.Equal(
            "(fn calculate (a:i32 b:i32) i32 (return (+ a (* b 2))))\n(let result (call calculate 10 20))\n(call print result)",
            Parse(source));
    }

    [Theory]
    [InlineData("fn f() {\n}", "(fn f () void)")]
    [InlineData("fn f() { }", "(fn f () void)")]
    [InlineData("fn f(a: i32): i32 {\r\n  let b = a\r\n  return b\r\n}", "(fn f (a:i32) i32 (let b a) (return b))")]
    [InlineData("fn f() {\n return\n}", "(fn f () void (return))")]
    public void ParseFunctions(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Theory]
    [InlineData("fn f(a i32) {\n}")]
    [InlineData("fn f(a: i32 {\n}")]
    [InlineData("fn f() {\n return 1")]
    public void MalformedFunctionIsSyntaxError(string source)
    {
        var result = LumenParser.ParseProgram(source);

        Assert.False(result.Succeeded);
        Assert.Equal(LumenParser.SyntaxErrorCode, Assert.Single(result.Diagnostics).Code);
    }

    [Theory]
    [InlineData("let a: u8 = 1", "(let a:u8 1)")]
    [InlineData("let a = 1.5", "(let a 1.5)")]
    [InlineData("1.5 + 2", "(+ 1.5 2)")]
    [InlineData("-0.25", "(neg 0.25)")]
    public void ParsesTypedLetAndFloats(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Theory]
    [InlineData("1.")]
    [InlineData("let a: = 1")]
    [InlineData("if true {\n}")]
    [InlineData("if (true)")]
    public void MalformedNumbersAndAnnotations(string source) =>
        Assert.False(LumenParser.ParseProgram(source).Succeeded);

    [Theory]
    [InlineData("a < b", "(< a b)")]
    [InlineData("a <= b", "(<= a b)")]
    [InlineData("a > b", "(> a b)")]
    [InlineData("a >= b", "(>= a b)")]
    [InlineData("a == b", "(== a b)")]
    [InlineData("a != b", "(!= a b)")]
    [InlineData("a + 1 < b * 2 == true", "(== (< (+ a 1) (* b 2)) true)")]
    [InlineData("if (a >= 1) {\n print(a)\n}", "(if (>= a 1) (block (call print a)))")]
    [InlineData("if (a == 1) {\n print(1)\n} else {\n print(2)\n}", "(if (== a 1) (block (call print 1)) (else (call print 2)))")]
    [InlineData("if (a == 1) {\n print(1)\n} else if (a == 2) {\n print(2)\n} else {\n print(3)\n}", "(if (== a 1) (block (call print 1)) (else (if (== a 2) (block (call print 2)) (else (call print 3)))))")]
    public void ParsesComparisonsAndIfStatements(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Theory]
    [InlineData("let a: [3]i32 = [1, 2, 3]", "(let a:[3]i32 (array 1 2 3))")]
    [InlineData("let a: [0]u8 = []", "(let a:[0]u8 (array))")]
    [InlineData("let a: [2][3]f32 = [[1.0, 2.0, 3.0], [4.0, 5.0, 6.0]]", "(let a:[2][3]f32 (array (array 1.0 2.0 3.0) (array 4.0 5.0 6.0)))")]
    [InlineData("a[0]", "(index a 0)")]
    [InlineData("s.arr[i] = 4", "(= (index (. s arr) i) 4)")]
    [InlineData("fn f(x: [Length]i32): [2]i32 {\n return x\n}", "(fn f (x:[Length]i32) [2]i32 (return x))")]
    public void ParsesArrayTypesLiteralsAndIndexing(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Theory]
    [InlineData("const E = error {\n NotFound\n Denied\n}", "(const E (error NotFound Denied))")]
    [InlineData("const E = error { NotFound, Denied }", "(const E (error NotFound Denied))")]
    [InlineData("fn f(): E!i32 {\n return error.Bad\n}", "(fn f () E!i32 (return error.Bad))")]
    [InlineData("fn f(): !void {\n return\n}", "(fn f () !void (return))")]
    [InlineData("let r: !u8 = 5", "(let r:!u8 5)")]
    public void ParsesErrorUnionTypes(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Theory]
    [InlineData("while (i < 5) {\n i += 1\n}", "(loop (< i 5) (block (+= i 1)))")]
    [InlineData("for (i < 5) {\n i += 1\n}", "(loop (< i 5) (block (+= i 1)))")]
    [InlineData("for {\n break\n}", "(loop (block (break)))")]
    [InlineData("for (let i = 0; i < 5; i += 1) {\n continue\n}", "(loop (init (let i 0)) (cond (< i 5)) (step (+= i 1)) (block (continue)))")]
    [InlineData("for (; i < 5; i += 1) {\n print(i)\n}", "(loop (cond (< i 5)) (step (+= i 1)) (block (call print i)))")]
    public void ParsesUnifiedLoops(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Theory]
    [InlineData("try s.get(0) + 1", "(+ (try (mcall s get 0)) 1)")]
    [InlineData("let x = s.get(5) catch -1", "(let x (catch (mcall s get 5) (neg 1)))")]
    [InlineData("s.set(5, 1) catch (err) {\n print(err)\n}", "(catch (mcall s set 5 1) (err) (block (call print err)))")]
    [InlineData("s.set(5, 1) catch {\n print(1)\n}", "(catch (mcall s set 5 1) (block (call print 1)))")]
    public void ParsesTryAndCatch(string source, string expected) => Assert.Equal(expected, Parse(source));
}
