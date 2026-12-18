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
        Assert.StartsWith("(interface Drawable (fn draw () void))\n(struct RGBColor", AstPrinter.Print(result.Program!));
    }

    [Fact]
    public void ParsesSignaturesAndSpansWithCrLf()
    {
        var source = "type Empty interface {}\r\ntype I interface {\r\n pub const fn get(x: I): i32\r\n fn set(x: i32)\r\n}";
        var result = LumenParser.ParseProgram(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.Equal("(interface Empty)\n(interface I (pub const fn get (x:I) i32) (fn set (x:i32) void))", AstPrinter.Print(result.Program!));
        var method = ((InterfaceDeclaration)result.Program!.Statements[1]).Methods[0];
        Assert.Equal("pub const fn get(x: I): i32", source.Substring(method.Span.Start, method.Span.Length));
    }

    [Fact]
    public void InterfaceKeywordMatchesExactly()
    {
        Assert.Equal(new[] { TokenKind.Interface, TokenKind.Identifier, TokenKind.Identifier },
            LumenTokenizer.Tokenize("interface interfaces interface_1").Select(t => t.Kind));
    }

    [Theory]
    [InlineData("type I interface {\n x: i32\n}")]
    [InlineData("type I interface {\n static fn f()\n}")]
    [InlineData("type I interface {\n fn f() {}\n}")]
    [InlineData("type I interface {\n fn f(): x(1)\n}")]
    [InlineData("type I interface {\n fn f(x i32)\n}")]
    public void InvalidMembersProduceSyntaxDiagnostics(string source)
    {
        var result = LumenParser.ParseProgram(source);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, d => d.Code == LumenParser.SyntaxErrorCode);
    }
}
