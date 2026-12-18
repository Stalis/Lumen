using Superpower;
using Superpower.Model;
using Superpower.Parsers;
using Superpower.Tokenizers;

namespace Lumen.Parser.Lexing;

public static class LumenTokenizer
{
    private static readonly Dictionary<string, TokenKind> Keywords =
        new(StringComparer.Ordinal)
        {
            ["let"] = TokenKind.Let,
            ["fn"] = TokenKind.Fn,
            ["const"] = TokenKind.Const,
            ["type"] = TokenKind.Type,
            ["struct"] = TokenKind.Struct,
            ["return"] = TokenKind.Return,
            ["if"] = TokenKind.If,
            ["else"] = TokenKind.Else,
            ["for"] = TokenKind.For,
        };
    
    private static readonly Tokenizer<TokenKind> Tokenizer =
        new TokenizerBuilder<TokenKind>()

            // Whitespace
            .Ignore(Character.EqualTo(' '))
            .Ignore(Character.EqualTo('\t'))

            // New lines
            .Match(Span.EqualTo("\r\n"), TokenKind.NewLine)
            .Match(Character.EqualTo('\n'), TokenKind.NewLine)
            
            // Literals
            .Match(Span.Regex(@"[0-9]+\.[0-9]+"), TokenKind.FloatLiteral, requireDelimiters: true)
            .Match(Numerics.Natural, TokenKind.IntegerLiteral, requireDelimiters: true)

            // Identifiers (keywords are reclassified in Tokenize)
            .Match(Identifier.CStyle, TokenKind.Identifier, requireDelimiters: true)

            // Operators
            .Match(Character.EqualTo('='), TokenKind.Equals)
            .Match(Character.EqualTo('+'), TokenKind.Plus)
            .Match(Character.EqualTo('-'), TokenKind.Minus)
            .Match(Character.EqualTo('*'), TokenKind.Star)
            .Match(Character.EqualTo('/'), TokenKind.Slash)

            // Delimiters
            .Match(Character.EqualTo('('), TokenKind.LeftParen)
            .Match(Character.EqualTo(')'), TokenKind.RightParen)
            .Match(Character.EqualTo(','), TokenKind.Comma)
            .Match(Character.EqualTo('{'), TokenKind.LeftBrace)
            .Match(Character.EqualTo('}'), TokenKind.RightBrace)
            .Match(Character.EqualTo(':'), TokenKind.Colon)

            .Build();

    public static TokenList<TokenKind> Tokenize(string source)
    {
        var tokens = Tokenizer.Tokenize(source)
                              .Select(t => t.Kind == TokenKind.Identifier
                                          && Keywords.TryGetValue(t.Span.ToStringValue(), out var keyword)
                                  ? new Token<TokenKind>(keyword, t.Span)
                                  : t)
                              .ToArray();

        return new TokenList<TokenKind>(tokens);
    }
}