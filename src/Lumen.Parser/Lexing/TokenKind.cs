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
    Error,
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
    Mut,
    Shared,
    Weak,
    Extern,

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
    Ampersand,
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