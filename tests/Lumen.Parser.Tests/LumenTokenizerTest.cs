using Lumen.Parser.Lexing;
using Xunit;

public class LumenTokenizerTests
{
    [Fact]
    public void TokenizeVariableDeclaration()
    {
        var tokens = LumenTokenizer
                     .Tokenize("let a = 10")
                     .ToArray();

        Assert.Equal(4, tokens.Length);

        Assert.Equal(TokenKind.Let, tokens[0].Kind);
        Assert.Equal(TokenKind.Identifier, tokens[1].Kind);
        Assert.Equal(TokenKind.Equals, tokens[2].Kind);
        Assert.Equal(TokenKind.IntegerLiteral, tokens[3].Kind);
    }

    [Theory]
    [InlineData("letter")]
    [InlineData("letValue")]
    [InlineData("let2")]
    [InlineData("let_variable")]
    [InlineData("lett")]
    [InlineData("outlet")]
    public void KeywordPrefixIsNotKeyword(string source)
    {
        var tokens = LumenTokenizer
                     .Tokenize(source)
                     .ToArray();

        var token = Assert.Single(tokens);

        Assert.Equal(TokenKind.Identifier, token.Kind);
        Assert.Equal(source, token.Span.ToStringValue());
    }
    
    [Fact]
    public void RecognizeKeyword()
    {
        var tokens = LumenTokenizer
                     .Tokenize("let")
                     .ToArray();

        var token = Assert.Single(tokens);

        Assert.Equal(TokenKind.Let, token.Kind);
    }

    [Theory]
    [InlineData("let", TokenKind.Let)]
    [InlineData("fn", TokenKind.Fn)]
    [InlineData("const", TokenKind.Const)]
    [InlineData("type", TokenKind.Type)]
    [InlineData("struct", TokenKind.Struct)]
    [InlineData("return", TokenKind.Return)]
    [InlineData("if", TokenKind.If)]
    [InlineData("else", TokenKind.Else)]
    [InlineData("for", TokenKind.For)]
    public void RecognizeAllKeywords(string source, TokenKind expected)
    {
        var token = Assert.Single(LumenTokenizer.Tokenize(source).ToArray());

        Assert.Equal(expected, token.Kind);
    }

    [Theory]
    [InlineData("Let")]
    [InlineData("fnx")]
    [InlineData("iff")]
    [InlineData("for_each")]
    public void KeywordsAreExactAndCaseSensitive(string source)
    {
        var token = Assert.Single(LumenTokenizer.Tokenize(source).ToArray());

        Assert.Equal(TokenKind.Identifier, token.Kind);
    }

    [Fact]
    public void PreserveNewLines()
    {
        var tokens = LumenTokenizer
                     .Tokenize("a\nb")
                     .ToArray();

        Assert.Equal(3, tokens.Length);
        Assert.Equal(TokenKind.NewLine, tokens[1].Kind);
    }

    [Fact]
    public void PreserveTokenValue()
    {
        var tokens = LumenTokenizer
                     .Tokenize("123")
                     .ToArray();

        Assert.Equal(
            "123",
            tokens[0].Span.ToStringValue()
        );
    }
}