using Lumen.Parser.Lexing;
using Lumen.Parser.Parsing;
using Lumen.Parser.Syntax;
using Xunit;

namespace Lumen.Parser.Tests;

public class InterfaceParserTests
{
    [Fact]
    public void FixtureParsesAndPrintsDeterministically()
    {
        var source = File.ReadAllText(Common.GetTestDataFile("04_interfaces.lumen"));
        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.StartsWith("(pub const Drawable (interface (fn draw () void)))\n(pub const RGBColor (struct", AstPrinter.Print(result.Program!));
    }

    [Fact]
    public void ParsesSignaturesAndSpansWithCrLf()
    {
        var source = "const Empty = interface {}\r\nconst I = interface {\r\n pub const fn get(x: I): i32\r\n fn set(x: i32)\r\n}";
        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Equal("(const Empty (interface))\n(const I (interface (pub const fn get (x:I) i32) (fn set (x:i32) void)))", AstPrinter.Print(result.Program!));
        var method = ((InterfaceTypeExpression)((ConstStatement)result.Program!.Statements[1]).Initializer).Methods[0];
        Assert.Equal("pub const fn get(x: I): i32", source.Substring(method.Span.Start, method.Span.Length));
    }

    [Fact]
    public void InterfaceKeywordMatchesExactly()
    {
        Assert.Equal(new[] { TokenKind.Interface, TokenKind.Identifier, TokenKind.Identifier },
            LumenTokenizer.Tokenize("interface interfaces interface_1").Select(t => t.Kind));
    }

    [Theory]
    [InlineData("const I = interface {\n x: i32\n}")]
    [InlineData("const I = interface {\n static fn f()\n}")]
    [InlineData("const I = interface {\n fn f() {}\n}")]
    [InlineData("const I = interface {\n fn f(): x(1), y(2)\n}")]
    [InlineData("const I = interface {\n fn f(x i32)\n}")]
    public void InvalidMembersProduceSyntaxDiagnostics(string source)
    {
        var result = LumenParser.ParseProgram(source);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == LumenParser.SyntaxErrorCode);
    }

    [Fact]
    public void AdvancedFixtureParsesAndPrintsDeterministically()
    {
        var source = File.ReadAllText(Common.GetFixtureFile("04_interfaces_advanced.lumen"));
        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Equal(
            string.Join("\n",
                "(const Holdable (interface (const fn isHolding () bool)))",
                "(const HasMaterial (interface (const fn material () string)))",
                "(const Ball (struct (implements Holdable)))",
                "(const Cube (struct (const (fn isHolding () bool (return true)))))",
                "(const RubberDuck (struct (implements Holdable HasMaterial) (const (fn material () string (return \"rubber\"))) (const (fn isHolding () bool (return true)))))"),
            AstPrinter.Print(result.Program!));
    }

    [Theory]
    [InlineData("const S = struct implements {}")]
    [InlineData("const S = struct implements A, {}")]
    [InlineData("const S = struct\nimplements {}")]
    public void InvalidImplementsClauseProducesSyntaxDiagnostic(string source)
    {
        var result = LumenParser.ParseProgram(source);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == LumenParser.SyntaxErrorCode);
    }

    [Fact]
    public void CommentsAndNewKeywordsTokenizeCorrectly()
    {
        var source = "let a = 10 / 2 // trailing comment\r\n// full line comment\ntrue false implements trueness falsify implement // eof";
        var tokens = LumenTokenizer.Tokenize(source).ToArray();
        Assert.Equal(
            new[]
            {
                TokenKind.Let, TokenKind.Identifier, TokenKind.Equals, TokenKind.IntegerLiteral, TokenKind.Slash, TokenKind.IntegerLiteral, TokenKind.NewLine,
                TokenKind.NewLine,
                TokenKind.True, TokenKind.False, TokenKind.Implements,
                TokenKind.Identifier, TokenKind.Identifier, TokenKind.Identifier,
            },
            tokens.Select(t => t.Kind));
    }

    [Fact]
    public void StringLiteralsAndInvalidStringsAreHandled()
    {
        var tokens = LumenTokenizer.Tokenize("let s = \"rubber\\n\\t\\\"\\\\\"").ToArray();
        Assert.Equal(TokenKind.StringLiteral, tokens[3].Kind);
        Assert.Equal("\"rubber\\n\\t\\\"\\\\\"", tokens[3].Span.ToStringValue());

        var unterminated = LumenParser.ParseProgram("let s = \"unterminated");
        Assert.False(unterminated.Succeeded);
        Assert.Contains(unterminated.Diagnostics, d => d.Code == LumenParser.LexicalErrorCode);

        var badEscape = LumenParser.ParseProgram("let s = \"\\q\"");
        Assert.False(badEscape.Succeeded);
        Assert.Contains(badEscape.Diagnostics, d => d.Code == LumenParser.LexicalErrorCode);
    }
}
