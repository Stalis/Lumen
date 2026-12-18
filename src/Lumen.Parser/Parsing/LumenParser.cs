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

    private static readonly TokenListParser<TokenKind, Expression> Float =
        Token.EqualTo(TokenKind.FloatLiteral)
             .Select(t => (Expression)new FloatLiteral(t.ToStringValue(), SpanOf(t)));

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
        Call.Try().Or(Name).Or(Integer).Or(Float).Or(Parenthesized);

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

    // Optional ': TypeName'.
    private static readonly TokenListParser<TokenKind, string?> TypeAnnotation =
        Token.EqualTo(TokenKind.Colon)
             .IgnoreThen(Token.EqualTo(TokenKind.Identifier))
             .Select(t => (string?)t.ToStringValue())
             .OptionalOrDefault();

    private static readonly TokenListParser<TokenKind, Statement> Let =
        from letToken in Token.EqualTo(TokenKind.Let)
        from name in Token.EqualTo(TokenKind.Identifier)
        from type in TypeAnnotation
        from eq in Token.EqualTo(TokenKind.Equals)
        from init in Expr
        select (Statement)new LetStatement(
            name.ToStringValue(), init, Cover(SpanOf(letToken), init.Span), type);

    private static readonly TokenListParser<TokenKind, Statement> ExprStatement =
        Expr.Select(e => (Statement)new ExpressionStatement(e, e.Span));

    private static readonly TokenListParser<TokenKind, Statement> Return =
        from returnToken in Token.EqualTo(TokenKind.Return)
        from value in Expr.Select(e => (Expression?)e).OptionalOrDefault()
        select (Statement)new ReturnStatement(
            value, value is null ? SpanOf(returnToken) : Cover(SpanOf(returnToken), value.Span));

    private static readonly TokenListParser<TokenKind, Parameter> ParameterParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from colon in Token.EqualTo(TokenKind.Colon)
        from type in Token.EqualTo(TokenKind.Identifier)
        select new Parameter(name.ToStringValue(), type.ToStringValue(), Cover(SpanOf(name), SpanOf(type)));

    private static readonly TokenListParser<TokenKind, string?> ReturnType = TypeAnnotation;

    private static readonly TokenListParser<TokenKind, Statement> Function =
        from fn in Token.EqualTo(TokenKind.Fn)
        from name in Token.EqualTo(TokenKind.Identifier)
        from open in Token.EqualTo(TokenKind.LeftParen)
        from parameters in ParameterParser.ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightParen)
        from returnType in ReturnType
        from braceOpen in Token.EqualTo(TokenKind.LeftBrace)
        from body in Parse.Ref(() => BlockBody!)
        from braceClose in Token.EqualTo(TokenKind.RightBrace)
        select (Statement)new FunctionDeclaration(
            name.ToStringValue(), parameters, returnType, body, Cover(SpanOf(fn), SpanOf(braceClose)));

    private static readonly TokenListParser<TokenKind, Statement> StatementParser =
        Let.Or(Function).Or(Return).Or(ExprStatement);

    // ---- Program: statements separated by one or more newlines -------------------------------

    private static readonly TokenListParser<TokenKind, Token<TokenKind>[]> NewLines =
        Token.EqualTo(TokenKind.NewLine).Many();

    // Statements between '{' and '}' of a function body.
    private static readonly TokenListParser<TokenKind, Statement[]> BlockBody =
        from _ in NewLines
        from statements in Parse.Ref(() => StatementList!)
        from __ in NewLines
        select statements;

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
