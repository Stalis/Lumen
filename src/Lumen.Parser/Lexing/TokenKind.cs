namespace Lumen.Parser.Lexing;

public enum TokenKind
{
    // Keywords
    Let,
    Fn,
    Const,
    Type,
    Struct,
    Return,
    If,
    Else,
    For,

    // Identifiers
    Identifier,

    // Literals
    IntegerLiteral,
    FloatLiteral,

    // Operators
    Equals,
    Plus,
    Minus,
    Star,
    Slash,

    // Delimiters
    LeftParen,
    RightParen,
    Comma,
    LeftBrace,
    RightBrace,
    Colon,

    // Structural
    NewLine,
}