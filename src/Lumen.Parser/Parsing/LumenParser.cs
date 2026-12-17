using Lumen.Parser.Lexing;
using Lumen.Parser.Syntax;
using Superpower;
using Superpower.Model;
using Superpower.Parsers;

namespace Lumen.Parser.Parsing;

public sealed record ParseResult(ProgramSyntax? Program, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Program is not null;
}

public static class LumenParser
{
    public const string LexicalErrorCode = "LUM0001";
    public const string SyntaxErrorCode = "LUM0002";

    // ---- Expressions -------------------------------------------------------------------------

    private static readonly TokenListParser<TokenKind, Expression> Integer =
        Token.EqualTo(TokenKind.IntegerLiteral)
             .Select(t => (Expression)new IntegerLiteral(t.ToStringValue(), SpanOf(t)));

    private static readonly TokenListParser<TokenKind, Expression> Name =
        Token.EqualTo(TokenKind.Identifier)
             .Select(t => (Expression)new NameExpression(t.ToStringValue(), SpanOf(t)));

    private static readonly TokenListParser<TokenKind, Expression> Call =
        from name in Token.EqualTo(TokenKind.Identifier)
        from open in Token.EqualTo(TokenKind.LeftParen)
        from args in Parse.Ref(() => Expr).ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightParen)
        select (Expression)new CallExpression(name.ToStringValue(), args, Cover(SpanOf(name), SpanOf(close)));

    private static readonly TokenListParser<TokenKind, Expression> Parenthesized =
        from open in Token.EqualTo(TokenKind.LeftParen)
        from inner in Parse.Ref(() => Expr)
        from close in Token.EqualTo(TokenKind.RightParen)
        select inner;

    private static readonly TokenListParser<TokenKind, Expression> Operand =
        Call.Try().Or(Name).Or(Integer).Or(Parenthesized);

    private static TokenListParser<TokenKind, Expression> Unary =
        (from minus in Token.EqualTo(TokenKind.Minus)
         from operand in Parse.Ref(() => Unary!)
         select (Expression)new UnaryExpression(
             UnaryOperator.Negate, operand, Cover(SpanOf(minus), operand.Span)))
        .Or(Operand);

    private static readonly TokenListParser<TokenKind, Expression> Multiplicative =
        Parse.Chain(
            Token.EqualTo(TokenKind.Star).Or(Token.EqualTo(TokenKind.Slash)),
            Unary,
            MakeBinary);

    private static readonly TokenListParser<TokenKind, Expression> Additive =
        Parse.Chain(
            Token.EqualTo(TokenKind.Plus).Or(Token.EqualTo(TokenKind.Minus)),
            Multiplicative,
            MakeBinary);

    private static TokenListParser<TokenKind, Expression> Expr => Additive;

    // ---- Statements --------------------------------------------------------------------------

    private static readonly TokenListParser<TokenKind, Statement> Let =
        from letToken in Token.EqualTo(TokenKind.Let)
        from name in Token.EqualTo(TokenKind.Identifier)
        from eq in Token.EqualTo(TokenKind.Equals)
        from init in Expr
        select (Statement)new LetStatement(name.ToStringValue(), init, Cover(SpanOf(letToken), init.Span));

    private static readonly TokenListParser<TokenKind, Statement> ExprStatement =
        Expr.Select(e => (Statement)new ExpressionStatement(e, e.Span));

    private static readonly TokenListParser<TokenKind, Statement> StatementParser =
        Let.Or(ExprStatement);

    // ---- Program: statements separated by one or more newlines -------------------------------

    private static readonly TokenListParser<TokenKind, Token<TokenKind>[]> NewLines =
        Token.EqualTo(TokenKind.NewLine).Many();

    private static readonly TokenListParser<TokenKind, Statement[]> StatementList =
        StatementParser.Then(first =>
                Token.EqualTo(TokenKind.NewLine).AtLeastOnce()
                     .IgnoreThen(StatementParser)
                     .Try()
                     .Many()
                     .Select(rest => rest.Prepend(first).ToArray()))
                 .OptionalOrDefault(Array.Empty<Statement>());

    private static readonly TokenListParser<TokenKind, Statement[]> ProgramParser =
        from _ in NewLines
        from statements in StatementList
        from __ in NewLines
        select statements;

    // ---- Entry point -------------------------------------------------------------------------

    public static ParseResult ParseProgram(string source)
    {
        TokenList<TokenKind> tokens;
        try
        {
            tokens = LumenTokenizer.Tokenize(source);
        }
        catch (ParseException ex)
        {
            return Fail(LexicalErrorCode, ex.Message, ex.ErrorPosition, source);
        }

        var result = ProgramParser.AtEnd().TryParse(tokens);
        if (!result.HasValue)
        {
            var position = result.Remainder.IsAtEnd
                ? new Position(source.Length, 0, 0)
                : result.Remainder.First().Span.Position;
            return Fail(SyntaxErrorCode, result.ToString(), position, source);
        }

        var statements = result.Value;
        var span = statements.Length == 0
            ? new TextSpan(0, 0)
            : Cover(statements[0].Span, statements[^1].Span);
        return new ParseResult(new ProgramSyntax(statements, span), []);
    }

    // ---- Helpers -----------------------------------------------------------------------------

    private static ParseResult Fail(string code, string message, Position position, string source)
    {
        var start = Math.Min(position.Absolute, source.Length);
        var length = Math.Min(1, source.Length - start);
        return new ParseResult(
            null,
            [new Diagnostic(code, message, DiagnosticSeverity.Error, new TextSpan(start, length))]);
    }

    private static Expression MakeBinary(Token<TokenKind> op, Expression left, Expression right) =>
        new BinaryExpression(
            op.Kind switch
            {
                TokenKind.Plus => BinaryOperator.Add,
                TokenKind.Minus => BinaryOperator.Subtract,
                TokenKind.Star => BinaryOperator.Multiply,
                TokenKind.Slash => BinaryOperator.Divide,
                _ => throw new InvalidOperationException($"Not a binary operator: {op.Kind}"),
            },
            left,
            right,
            Cover(left.Span, right.Span));

    private static TextSpan SpanOf(Token<TokenKind> token) =>
        new(token.Span.Position.Absolute, token.Span.Length);

    private static TextSpan Cover(TextSpan first, TextSpan last) =>
        new(first.Start, last.End - first.Start);
}
