namespace Lumen.Parser.Lexing;

public enum TokenKind
{
    // Keywords
    Let,
    Fn,
    Const,
    Type,
    Struct,
    Interface,
    Return,
    If,
    Else,
    For,
    Static,
    Import,
    Pub,
    Implements,
    True,
    False,

    // Identifiers
    Identifier,

    // Literals
    IntegerLiteral,
    FloatLiteral,
    StringLiteral,

    // Operators
    Equals,
    FatArrow,
    Plus,
    Minus,
    Star,
    Slash,
    PlusEquals,
    MinusEquals,
    StarEquals,
    SlashEquals,

    // Delimiters
    LeftParen,
    RightParen,
    Comma,
    LeftBrace,
    RightBrace,
    Colon,
    Dot,

    // Structural
    NewLine,
}