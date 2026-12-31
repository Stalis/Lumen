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
            ["comptime"] = TokenKind.Comptime,
            ["const"] = TokenKind.Const,
            ["type"] = TokenKind.Type,
            ["struct"] = TokenKind.Struct,
            ["interface"] = TokenKind.Interface,
            ["error"] = TokenKind.Error,
            ["return"] = TokenKind.Return,
            ["try"] = TokenKind.Try,
            ["catch"] = TokenKind.Catch,
            ["if"] = TokenKind.If,
            ["else"] = TokenKind.Else,
            ["for"] = TokenKind.For,
            ["while"] = TokenKind.While,
            ["break"] = TokenKind.Break,
            ["continue"] = TokenKind.Continue,
            ["static"] = TokenKind.Static,
            ["import"] = TokenKind.Import,
            ["pub"] = TokenKind.Pub,
            ["implements"] = TokenKind.Implements,
            ["true"] = TokenKind.True,
            ["false"] = TokenKind.False,
            ["mut"] = TokenKind.Mut,
            ["shared"] = TokenKind.Shared,
            ["weak"] = TokenKind.Weak,
            ["extern"] = TokenKind.Extern,
        };
    
    private static readonly Tokenizer<TokenKind> Tokenizer =
        new TokenizerBuilder<TokenKind>()

            // Whitespace
            .Ignore(Character.EqualTo(' '))
            .Ignore(Character.EqualTo('\t'))

            // Comments
            .Ignore(Span.Regex(@"//[^\r\n]*"))

            // New lines
            .Match(Span.EqualTo("\r\n"), TokenKind.NewLine)
            .Match(Character.EqualTo('\n'), TokenKind.NewLine)
            
            // Literals
            .Match(Span.Regex(@"""(?:[^""\\\r\n]|\\[\\""nrt0])*"""), TokenKind.StringLiteral)
            .Match(Span.Regex(@"[0-9]+\.[0-9]+"), TokenKind.FloatLiteral, requireDelimiters: true)
            .Match(Numerics.Natural, TokenKind.IntegerLiteral, requireDelimiters: true)

            // Identifiers (keywords are reclassified in Tokenize)
            .Match(Identifier.CStyle, TokenKind.Identifier, requireDelimiters: true)

            // Operators
            .Match(Span.EqualTo("=>"), TokenKind.FatArrow)
            .Match(Span.EqualTo("=="), TokenKind.EqualsEquals)
            .Match(Span.EqualTo("!="), TokenKind.BangEquals)
            .Match(Character.EqualTo('!'), TokenKind.Bang)
            .Match(Character.EqualTo('&'), TokenKind.Ampersand)
            .Match(Span.EqualTo("<="), TokenKind.LessEquals)
            .Match(Span.EqualTo(">="), TokenKind.GreaterEquals)
            .Match(Span.EqualTo("+="), TokenKind.PlusEquals)
            .Match(Span.EqualTo("-="), TokenKind.MinusEquals)
            .Match(Span.EqualTo("*="), TokenKind.StarEquals)
            .Match(Span.EqualTo("/="), TokenKind.SlashEquals)
            .Match(Character.EqualTo('='), TokenKind.Equals)
            .Match(Character.EqualTo('<'), TokenKind.Less)
            .Match(Character.EqualTo('>'), TokenKind.Greater)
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
            .Match(Character.EqualTo('['), TokenKind.LeftBracket)
            .Match(Character.EqualTo(']'), TokenKind.RightBracket)
            .Match(Character.EqualTo(':'), TokenKind.Colon)
            .Match(Character.EqualTo(';'), TokenKind.Semicolon)
            .Match(Character.EqualTo('.'), TokenKind.Dot)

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