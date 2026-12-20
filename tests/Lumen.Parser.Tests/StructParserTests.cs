using Lumen.Parser.Lexing;
using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;
using Xunit;

namespace Lumen.Parser.Tests;

public class StructParserTests
{
    private static string Parse(string source)
    {
        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return AstPrinter.Print(result.Program!);
    }

    private static TokenKind[] Kinds(string source) => LumenTokenizer.Tokenize(source).Select(t => t.Kind).ToArray();

    [Fact]
    public void StaticIsAKeywordOnlyWhenExact()
    {
        Assert.Equal([TokenKind.Static], Kinds("static"));
        Assert.Equal([TokenKind.Identifier], Kinds("statics"));
        Assert.Equal([TokenKind.Identifier], Kinds("static_x"));
    }

    [Fact]
    public void DotAndCompoundOperatorsAreTokens()
    {
        Assert.Equal(
            [TokenKind.Identifier, TokenKind.Dot, TokenKind.Identifier, TokenKind.PlusEquals, TokenKind.IntegerLiteral],
            Kinds("a.b += 1"));
        Assert.Equal([TokenKind.Plus, TokenKind.Equals], Kinds("+ ="));
        Assert.Equal([TokenKind.FloatLiteral], Kinds("1.5"));
        Assert.Equal([TokenKind.MinusEquals, TokenKind.StarEquals, TokenKind.SlashEquals], Kinds("-= *= /="));
    }

    [Fact]
    public void ParsesStructTestDataFile()
    {
        var text = File.ReadAllText(Common.GetTestDataFile("03_structs.lumen"));

        Assert.Equal(
            "(pub const RGBColor (struct (field r:u8) (field g:u8) (field b:u8)"
            + " (static (fn black () RGBColor (return (new RGBColor 0 0 0))))"
            + " ((fn addRed (a:u8) void (+= (. self r) a)))))",
            Parse(text));
    }

    [Fact]
    public void ParsesAdvancedStructFixture()
    {
        var result = LumenParser.ParseProgram(File.ReadAllText(Common.GetTestDataFile("03_structs_advanced.lumen")));
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.StartsWith("(import std:math)", AstPrinter.Print(result.Program!));
        var method = ((StructTypeExpression)((ConstStatement)result.Program!.Statements[1]).Initializer).Methods[0];
        Assert.Equal("pub fn getX() => x", File.ReadAllText(Common.GetTestDataFile("03_structs_advanced.lumen"))
            .Substring(method.Span.Start, method.Span.Length));
    }

    [Fact]
    public void ParsesStructFileWithCrLf()
    {
        var text = File.ReadAllText(Common.GetTestDataFile("03_structs.lumen")).Replace("\n", "\r\n");
        Assert.StartsWith("(pub const RGBColor (struct", Parse(text));
    }

    [Theory]
    [InlineData("c.r", "(. c r)")]
    [InlineData("a.b.c", "(. (. a b) c)")]
    [InlineData("c.m(1, 2)", "(mcall c m 1 2)")]
    [InlineData("T.make()", "(mcall T make)")]
    [InlineData("a.b.m().c", "(. (mcall (. a b) m) c)")]
    [InlineData("let x = T{1, 2}", "(let x (new T 1 2))")]
    [InlineData("let x = T{}", "(let x (new T))")]
    [InlineData("-c.r + 1", "(+ (neg (. c r)) 1)")]
    [InlineData("c.r = 5", "(= (. c r) 5)")]
    [InlineData("x -= 1", "(-= x 1)")]
    [InlineData("x *= 2 + 3", "(*= x (+ 2 3))")]
    [InlineData("c.r /= 2", "(/= (. c r) 2)")]
    public void ParsesMemberAccessLiteralsAndAssignment(string source, string expected) =>
        Assert.Equal(expected, Parse(source));

    [Fact]
    public void EmptyStructParses() => Assert.Equal("(const E (struct))", Parse("const E = struct {\n}"));

    [Theory]
    [InlineData("const T = struct {\n  x: u8\n")]
    [InlineData("const T = struct {\n  x u8\n}")]
    [InlineData("const T = {\n}")]
    [InlineData("let x = T{1,}")]
    [InlineData("c. = 1")]
    [InlineData("c.r =")]
    [InlineData("fn f() {\nimport std:math\n}")]
    [InlineData("fn f(): x(1) {}")]
    [InlineData("const T = struct {\nfn f(): x(1) {}\n}")]
    public void MalformedStructSyntaxIsADiagnostic(string source)
    {
        var result = LumenParser.ParseProgram(source);

        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code is LumenParser.SyntaxErrorCode or LumenParser.LexicalErrorCode);
    }
}
