namespace Lumen.Parser.Lexing;

public enum TokenKind
{
    // Keywords
    Let,
    Fn,
    Comptime,
    Const,
    Type,
    Struct,
    Interface,
    Return,
    Try,
    Catch,
    If,
    Else,
    For,
    While,
    Break,
    Continue,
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
    EqualsEquals,
    BangEquals,
    Bang,
    Less,
    LessEquals,
    Greater,
    GreaterEquals,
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
    LeftBracket,
    RightBracket,
    Colon,
    Semicolon,
    Dot,

    // Structural
    NewLine,
}