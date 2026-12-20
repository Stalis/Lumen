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

    private static readonly TokenListParser<TokenKind, Expression> Bool =
        Token.EqualTo(TokenKind.True).Select(t => (Expression)new BoolLiteral(true, SpanOf(t)))
             .Or(Token.EqualTo(TokenKind.False).Select(t => (Expression)new BoolLiteral(false, SpanOf(t))));

    private static readonly TokenListParser<TokenKind, Expression> String =
        Token.EqualTo(TokenKind.StringLiteral)
             .Select(t => (Expression)new StringLiteral(t.ToStringValue(), SpanOf(t)));

    private static readonly TokenListParser<TokenKind, Expression> Name =
        Token.EqualTo(TokenKind.Identifier)
             .Select(t => (Expression)new NameExpression(t.ToStringValue(), SpanOf(t)));

    private static readonly TokenListParser<TokenKind, Expression> Call =
        from name in Token.EqualTo(TokenKind.Identifier)
        from open in Token.EqualTo(TokenKind.LeftParen)
        from args in Parse.Ref(() => Expr).ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightParen)
        select (Expression)new CallExpression(name.ToStringValue(), args, Cover(SpanOf(name), SpanOf(close)));

    private sealed record ArgList(Expression[] Arguments, TextSpan End);

    private static readonly TokenListParser<TokenKind, Expression> GenericArg =
        (from name in Token.EqualTo(TokenKind.Identifier)
         from open in Token.EqualTo(TokenKind.Less)
         from args in Parse.Ref(() => GenericArg!).AtLeastOnceDelimitedBy(Token.EqualTo(TokenKind.Comma))
         from close in Token.EqualTo(TokenKind.Greater)
         select (Expression)new CallExpression(name.ToStringValue(), args, Cover(SpanOf(name), SpanOf(close)))).Try()
        .Or(Parse.Ref(() => Additive!));

    private static readonly TokenListParser<TokenKind, ArgList> GenericArgs =
        from open in Token.EqualTo(TokenKind.Less)
        from args in GenericArg.AtLeastOnceDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.Greater)
        select new ArgList(args, SpanOf(close));

    private static readonly TokenListParser<TokenKind, Expression> GenericCall =
        from name in Token.EqualTo(TokenKind.Identifier)
        from typeArgs in GenericArgs
        from open in Token.EqualTo(TokenKind.LeftParen)
        from args in Parse.Ref(() => Expr).ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightParen)
        select (Expression)new CallExpression(
            name.ToStringValue(),
            typeArgs.Arguments.Concat(args).ToArray(),
            Cover(SpanOf(name), SpanOf(close)));

    private static readonly TokenListParser<TokenKind, Parameter[]> GenericParams =
        from open in Token.EqualTo(TokenKind.Less)
        from parameters in Parse.Ref(() => ParameterParser!).AtLeastOnceDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.Greater)
        select parameters;

    private static readonly TokenListParser<TokenKind, ArgList> ComptimeTypeArgs =
        GenericArgs.Try()
            .Or(from openArg in Token.EqualTo(TokenKind.LeftParen)
                from args in Parse.Ref(() => Expr).ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
                from closeArg in Token.EqualTo(TokenKind.RightParen)
                select new ArgList(args, SpanOf(closeArg)));

    private static readonly TokenListParser<TokenKind, string> QualifiedName =
        from first in Token.EqualTo(TokenKind.Identifier)
        from second in (from dot in Token.EqualTo(TokenKind.Dot)
                        from part in Token.EqualTo(TokenKind.Identifier)
                        select part.ToStringValue()).OptionalOrDefault()
        select second is null ? first.ToStringValue() : $"{first.ToStringValue()}.{second}";

    private static readonly TokenListParser<TokenKind, Expression> StructLiteralParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from member in (from dot in Token.EqualTo(TokenKind.Dot)
                        from part in Token.EqualTo(TokenKind.Identifier)
                        select part.ToStringValue()).OptionalOrDefault()
        from typeArgs in ComptimeTypeArgs.Select(a => (ArgList?)a).Try().OptionalOrDefault()
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from values in Parse.Ref(() => Expr).ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightBrace)
        select (Expression)new StructLiteral(
            member is null ? name.ToStringValue() : $"{name.ToStringValue()}.{member}",
            values, Cover(SpanOf(name), SpanOf(close)), typeArgs?.Arguments);

    private static readonly TokenListParser<TokenKind, Expression> ArrayLiteralParser =
        from open in Token.EqualTo(TokenKind.LeftBracket)
        from elements in Parse.Ref(() => Expr).ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightBracket)
        select (Expression)new ArrayLiteral(elements, Cover(SpanOf(open), SpanOf(close)));

    private static readonly TokenListParser<TokenKind, Expression> Parenthesized =
        from open in Token.EqualTo(TokenKind.LeftParen)
        from inner in Parse.Ref(() => Expr)
        from close in Token.EqualTo(TokenKind.RightParen)
        select inner;

    private static readonly TokenListParser<TokenKind, Expression> ArrayTypeExpr =
        from open in Token.EqualTo(TokenKind.LeftBracket)
        from length in Parse.Ref(() => ArrayLength!)
        from close in Token.EqualTo(TokenKind.RightBracket)
        from element in Parse.Ref(() => TypeParser!)
        select (Expression)new TypeExpression(
            new ArrayTypeSyntax(length, element, Cover(SpanOf(open), element.Span)),
            Cover(SpanOf(open), element.Span));

    private static readonly TokenListParser<TokenKind, Expression> Operand =
        StructLiteralParser.Try()
            .Or(GenericCall.Try())
            .Or(Call.Try())
            .Or(Parse.Ref(() => StructTypeExpr!))
            .Or(Parse.Ref(() => InterfaceTypeExpr!))
            .Or(Parse.Ref(() => ErrorSetTypeExpr!).Try())
            .Or(Parse.Ref(() => ErrorTagExpr!))
            .Or(ArrayTypeExpr.Try())
            .Or(Name)
            .Or(Integer)
            .Or(Float)
            .Or(Bool)
            .Or(String)
            .Or(ArrayLiteralParser)
            .Or(Parenthesized);

    private sealed record CallSuffix(IReadOnlyList<Expression> Arguments, TextSpan End);

    // '.member', '.method(args)', or '.method<T>(args)' applied to the expression on its left.
    private static readonly TokenListParser<TokenKind, Func<Expression, Expression>> MemberSuffix =
        from dot in Token.EqualTo(TokenKind.Dot)
        from member in Token.EqualTo(TokenKind.Identifier)
        from call in (from typeArgs in GenericArgs.Select(a => (ArgList?)a).Try().OptionalOrDefault()
                      from open in Token.EqualTo(TokenKind.LeftParen)
                      from args in Parse.Ref(() => Expr).ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
                      from close in Token.EqualTo(TokenKind.RightParen)
                      select new CallSuffix(
                          typeArgs is null ? args : typeArgs.Arguments.Concat(args).ToArray(),
                          SpanOf(close))).Try().OptionalOrDefault()
        select (Func<Expression, Expression>)(target => call is null
            ? new MemberExpression(target, member.ToStringValue(), Cover(target.Span, SpanOf(member)))
            : new MethodCallExpression(target, member.ToStringValue(), call.Arguments, Cover(target.Span, call.End)));

    private static readonly TokenListParser<TokenKind, Func<Expression, Expression>> IndexSuffix =
        from open in Token.EqualTo(TokenKind.LeftBracket)
        from index in Parse.Ref(() => Expr)
        from close in Token.EqualTo(TokenKind.RightBracket)
        select (Func<Expression, Expression>)(target =>
            new IndexExpression(target, index, Cover(target.Span, SpanOf(close))));

    private static readonly TokenListParser<TokenKind, Expression> Postfix =
        Operand.Then(operand => MemberSuffix.Or(IndexSuffix).Many().Select(suffixes =>
            suffixes.Aggregate(operand, (current, apply) => apply(current))));

    private static TokenListParser<TokenKind, Expression> Unary =
        (from minus in Token.EqualTo(TokenKind.Minus)
         from operand in Parse.Ref(() => Unary!)
         select (Expression)new UnaryExpression(
             UnaryOperator.Negate, operand, Cover(SpanOf(minus), operand.Span)))
        .Or(from tryToken in Token.EqualTo(TokenKind.Try)
            from operand in Parse.Ref(() => Unary!)
            select (Expression)new TryExpression(operand, Cover(SpanOf(tryToken), operand.Span)))
        .Or(from amp in Token.EqualTo(TokenKind.Ampersand)
            from mut in Token.EqualTo(TokenKind.Mut).OptionalOrDefault()
            from operand in Parse.Ref(() => Unary!)
            select (Expression)new BorrowExpression(operand, mut.HasValue, Cover(SpanOf(amp), operand.Span)))
        .Or(from star in Token.EqualTo(TokenKind.Star)
            from operand in Parse.Ref(() => Unary!)
            select (Expression)new DerefExpression(operand, Cover(SpanOf(star), operand.Span)))
        .Or(from sh in Token.EqualTo(TokenKind.Shared)
            from open in Token.EqualTo(TokenKind.LeftParen)
            from operand in Parse.Ref(() => Expr)
            from close in Token.EqualTo(TokenKind.RightParen)
            select (Expression)new SharedExpression(operand, Cover(SpanOf(sh), SpanOf(close))))
        .Or(from wk in Token.EqualTo(TokenKind.Weak)
            from operand in Parse.Ref(() => Unary!)
            select (Expression)new WeakExpression(operand, Cover(SpanOf(wk), operand.Span)))
        .Or(Postfix);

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

    private static readonly TokenListParser<TokenKind, Expression> Relational =
        Parse.Chain(
            Token.EqualTo(TokenKind.Less)
                 .Or(Token.EqualTo(TokenKind.LessEquals))
                 .Or(Token.EqualTo(TokenKind.Greater))
                 .Or(Token.EqualTo(TokenKind.GreaterEquals)),
            Additive,
            MakeBinary);

    private static readonly TokenListParser<TokenKind, Expression> Equality =
        Parse.Chain(
            Token.EqualTo(TokenKind.EqualsEquals).Or(Token.EqualTo(TokenKind.BangEquals)),
            Relational,
            MakeBinary);

    private static readonly TokenListParser<TokenKind, Expression> CatchExpr =
        Equality.Then(left =>
            (from kw in Token.EqualTo(TokenKind.Catch)
             from fallback in Parse.Ref(() => CatchExpr!)
             select (Expression)new CatchExpression(left, fallback, Cover(left.Span, fallback.Span)))
            .Try()
            .OptionalOrDefault()
            .Select(caught => caught ?? left));

    private static TokenListParser<TokenKind, Expression> Expr => CatchExpr;

    // ---- Statements --------------------------------------------------------------------------

    private static readonly TokenListParser<TokenKind, Expression> ArrayLength =
        Parse.Ref(() => Additive!);

    private static readonly TokenListParser<TokenKind, TypeSyntax> CallTypeParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from member in (from dot in Token.EqualTo(TokenKind.Dot)
                        from part in Token.EqualTo(TokenKind.Identifier)
                        select part.ToStringValue()).OptionalOrDefault()
        from open in Token.EqualTo(TokenKind.LeftParen)
        from args in Parse.Ref(() => Expr).ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightParen)
        select (TypeSyntax)new CallTypeSyntax(
            member is null ? name.ToStringValue() : $"{name.ToStringValue()}.{member}",
            args, Cover(SpanOf(name), SpanOf(close)));

    private static readonly TokenListParser<TokenKind, TypeSyntax> GenericCallTypeParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from member in (from dot in Token.EqualTo(TokenKind.Dot)
                        from part in Token.EqualTo(TokenKind.Identifier)
                        select part.ToStringValue()).OptionalOrDefault()
        from args in GenericArgs
        select (TypeSyntax)new CallTypeSyntax(
            member is null ? name.ToStringValue() : $"{name.ToStringValue()}.{member}",
            args.Arguments, Cover(SpanOf(name), args.End));

    private static readonly TokenListParser<TokenKind, TypeSyntax> TypeParser =
        (from amp in Token.EqualTo(TokenKind.Ampersand)
         from mut in Token.EqualTo(TokenKind.Mut).OptionalOrDefault()
         from target in Parse.Ref(() => TypeParser!)
         select (TypeSyntax)new BorrowTypeSyntax(target, mut.HasValue, Cover(SpanOf(amp), target.Span)))
        .Or(from sh in Token.EqualTo(TokenKind.Shared)
            from target in Parse.Ref(() => TypeParser!)
            select (TypeSyntax)new RcTypeSyntax(target, IsWeak: false, Cover(SpanOf(sh), target.Span)))
        .Or(from wk in Token.EqualTo(TokenKind.Weak)
            from target in Parse.Ref(() => TypeParser!)
            select (TypeSyntax)new RcTypeSyntax(target, IsWeak: true, Cover(SpanOf(wk), target.Span)))
        .Or(from bang in Token.EqualTo(TokenKind.Bang)
            from payload in Parse.Ref(() => TypeParser!)
            select (TypeSyntax)new ErrorUnionTypeSyntax(payload, Cover(SpanOf(bang), payload.Span)))
        .Or((from errorSet in QualifiedName
             from bang in Token.EqualTo(TokenKind.Bang)
             from payload in Parse.Ref(() => TypeParser!)
             select (TypeSyntax)new ErrorUnionTypeSyntax(payload, payload.Span, errorSet)).Try())
        .Or(from open in Token.EqualTo(TokenKind.LeftBracket)
            from length in ArrayLength
            from close in Token.EqualTo(TokenKind.RightBracket)
            from element in Parse.Ref(() => TypeParser!)
            select (TypeSyntax)new ArrayTypeSyntax(length, element, Cover(SpanOf(open), element.Span)))
        .Or(GenericCallTypeParser.Try())
        .Or(CallTypeParser.Try())
        .Or(Token.EqualTo(TokenKind.Type)
                 .Select(t => (TypeSyntax)new NamedTypeSyntax("type", SpanOf(t))))
        .Or(from first in Token.EqualTo(TokenKind.Identifier)
            from second in (from dot in Token.EqualTo(TokenKind.Dot)
                            from part in Token.EqualTo(TokenKind.Identifier)
                            select part).OptionalOrDefault()
            select (TypeSyntax)new NamedTypeSyntax(
                second.HasValue ? $"{first.ToStringValue()}.{second.ToStringValue()}" : first.ToStringValue(),
                second.HasValue ? Cover(SpanOf(first), SpanOf(second)) : SpanOf(first)));

    // Optional ': Type'.
    private static readonly TokenListParser<TokenKind, TypeSyntax?> TypeAnnotation =
        Token.EqualTo(TokenKind.Colon)
             .IgnoreThen(TypeParser)
             .Select(t => (TypeSyntax?)t)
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

    private sealed record ElseBlock(IReadOnlyList<Statement> Statements, TextSpan End);

    private static readonly TokenListParser<TokenKind, ElseBlock> ElseClause =
        Token.EqualTo(TokenKind.Else)
             .IgnoreThen(
                 Parse.Ref(() => If!).Select(s => new ElseBlock([s], s.Span))
                      .Or(from open in Token.EqualTo(TokenKind.LeftBrace)
                          from body in Parse.Ref(() => BlockBody!)
                          from close in Token.EqualTo(TokenKind.RightBrace)
                          select new ElseBlock(body, SpanOf(close))));

    private static readonly TokenListParser<TokenKind, Statement> If =
        from ifToken in Token.EqualTo(TokenKind.If)
        from openParen in Token.EqualTo(TokenKind.LeftParen)
        from condition in Expr
        from closeParen in Token.EqualTo(TokenKind.RightParen)
        from openBrace in Token.EqualTo(TokenKind.LeftBrace)
        from thenBody in Parse.Ref(() => BlockBody!)
        from closeBrace in Token.EqualTo(TokenKind.RightBrace)
        from elseBlock in ElseClause.Select(e => (ElseBlock?)e).OptionalOrDefault()
        select (Statement)new IfStatement(
            condition,
            thenBody,
            elseBlock?.Statements,
            Cover(SpanOf(ifToken), elseBlock?.End ?? SpanOf(closeBrace)));

    private sealed record LoopHeader(Statement? Init, Expression? Condition, Statement? Step);

    private static readonly TokenListParser<TokenKind, Statement> LoopHeaderStatement =
        Let.Or(Parse.Ref(() => Assignment!).Try()).Or(ExprStatement);

    private static readonly TokenListParser<TokenKind, Statement?> OptionalLoopHeaderStatement =
        LoopHeaderStatement.Select(s => (Statement?)s).OptionalOrDefault();

    private static readonly TokenListParser<TokenKind, Expression?> OptionalExpr =
        Expr.Select(e => (Expression?)e).OptionalOrDefault();

    private static readonly TokenListParser<TokenKind, LoopHeader> ThreeClauseHeader =
        from init in OptionalLoopHeaderStatement
        from semi1 in Token.EqualTo(TokenKind.Semicolon)
        from cond in OptionalExpr
        from semi2 in Token.EqualTo(TokenKind.Semicolon)
        from step in OptionalLoopHeaderStatement
        select new LoopHeader(init, cond, step);

    private static readonly TokenListParser<TokenKind, LoopHeader> ForHeader =
        from open in Token.EqualTo(TokenKind.LeftParen)
        from header in ThreeClauseHeader.Try()
            .Or(Expr.Select(c => new LoopHeader(null, c, null)))
        from close in Token.EqualTo(TokenKind.RightParen)
        select header;

    private static readonly TokenListParser<TokenKind, Statement> ForLoop =
        from kw in Token.EqualTo(TokenKind.For)
        from header in ForHeader.Select(h => (LoopHeader?)h).OptionalOrDefault()
        from openBrace in Token.EqualTo(TokenKind.LeftBrace)
        from body in Parse.Ref(() => BlockBody!)
        from closeBrace in Token.EqualTo(TokenKind.RightBrace)
        select (Statement)new LoopStatement(
            header?.Condition, body, Cover(SpanOf(kw), SpanOf(closeBrace)), header?.Init, header?.Step);

    private static readonly TokenListParser<TokenKind, Statement> WhileLoop =
        from kw in Token.EqualTo(TokenKind.While)
        from open in Token.EqualTo(TokenKind.LeftParen)
        from condition in Expr
        from close in Token.EqualTo(TokenKind.RightParen)
        from openBrace in Token.EqualTo(TokenKind.LeftBrace)
        from body in Parse.Ref(() => BlockBody!)
        from closeBrace in Token.EqualTo(TokenKind.RightBrace)
        select (Statement)new LoopStatement(condition, body, Cover(SpanOf(kw), SpanOf(closeBrace)));

    private static readonly TokenListParser<TokenKind, Statement> Break =
        Token.EqualTo(TokenKind.Break).Select(t => (Statement)new BreakStatement(SpanOf(t)));

    private static readonly TokenListParser<TokenKind, Statement> Continue =
        Token.EqualTo(TokenKind.Continue).Select(t => (Statement)new ContinueStatement(SpanOf(t)));

    private static readonly TokenListParser<TokenKind, Parameter> ParameterParser =
        (from ct in Token.EqualTo(TokenKind.Comptime)
         from name in Token.EqualTo(TokenKind.Identifier)
         from colon in Token.EqualTo(TokenKind.Colon)
         from type in TypeParser
         select new Parameter(name.ToStringValue(), type, Cover(SpanOf(ct), type.Span), IsComptime: true)).Try()
        .Or((from moveToken in Token.EqualToValue(TokenKind.Identifier, "move")
             from name in Token.EqualTo(TokenKind.Identifier)
             from colon in Token.EqualTo(TokenKind.Colon)
             from type in TypeParser
             select new Parameter(name.ToStringValue(), type, Cover(SpanOf(moveToken), type.Span), IsMove: true)).Try())
        .Or(from name in Token.EqualTo(TokenKind.Identifier)
            from colon in Token.EqualTo(TokenKind.Colon)
            from type in TypeParser
            select new Parameter(name.ToStringValue(), type, Cover(SpanOf(name), type.Span)));

    private static readonly TokenListParser<TokenKind, TypeSyntax?> ReturnType = TypeAnnotation;

    private sealed record FunctionBody(IReadOnlyList<Statement> Statements, Expression? Expression, TextSpan End);

    private static readonly TokenListParser<TokenKind, FieldInitializer> InitializerParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from open in Token.EqualTo(TokenKind.LeftParen)
        from value in Expr
        from close in Token.EqualTo(TokenKind.RightParen)
        select new FieldInitializer(name.ToStringValue(), value, Cover(SpanOf(name), SpanOf(close)));

    private static readonly TokenListParser<TokenKind, FieldInitializer[]> Initializers =
        (from lines in Token.EqualTo(TokenKind.NewLine).Many()
         from colon in Token.EqualTo(TokenKind.Colon)
         from entries in InitializerParser.AtLeastOnceDelimitedBy(Token.EqualTo(TokenKind.Comma))
         select entries).Try().OptionalOrDefault(Array.Empty<FieldInitializer>());

    private sealed record FunctionHeader(TypeSyntax? ReturnType, FieldInitializer[] Initializers);

    private static readonly TokenListParser<TokenKind, FunctionHeader> FunctionHeaderParser =
        (from colon in Token.EqualTo(TokenKind.Colon)
         from entries in InitializerParser.AtLeastOnceDelimitedBy(Token.EqualTo(TokenKind.Comma))
         select new FunctionHeader(null, entries)).Try()
        .Or(from type in ReturnType
            from entries in Initializers
            select new FunctionHeader(type, entries));

    private static readonly TokenListParser<TokenKind, FunctionBody> FunctionBodyParser =
        (from arrow in Token.EqualTo(TokenKind.FatArrow)
         from expression in Expr
         select new FunctionBody([], expression, expression.Span))
        .Or(from open in Token.EqualTo(TokenKind.LeftBrace)
            from body in Parse.Ref(() => BlockBody!)
            from close in Token.EqualTo(TokenKind.RightBrace)
            select new FunctionBody(body, null, SpanOf(close)));

    private static readonly TokenListParser<TokenKind, FunctionDeclaration> FunctionDeclarationParser =
        from fn in Token.EqualTo(TokenKind.Fn)
        from name in Token.EqualTo(TokenKind.Identifier)
        from genericParams in GenericParams.Select(p => (Parameter[]?)p).Try().OptionalOrDefault()
        from open in Token.EqualTo(TokenKind.LeftParen)
        from parameters in ParameterParser.ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightParen)
        from header in FunctionHeaderParser
        from body in FunctionBodyParser
        select new FunctionDeclaration(
            name.ToStringValue(),
            genericParams is null
                ? parameters
                : genericParams.Select(p => p with { IsComptime = true }).Concat(parameters).ToArray(),
            header.ReturnType, body.Statements, Cover(SpanOf(fn), body.End), body.Expression, header.Initializers);

    private static readonly TokenListParser<TokenKind, Statement> Function =
        FunctionDeclarationParser.Select(f => (Statement)f);

    private static readonly TokenListParser<TokenKind, Statement> ComptimeFunction =
        from comptime in Token.EqualTo(TokenKind.Comptime)
        from function in FunctionDeclarationParser
        select (Statement)(function with { Span = Cover(SpanOf(comptime), function.Span), IsComptime = true });

    // ---- Structs: 'type Name struct { field: Type | [static] fn ... }' -------------------------

    private abstract record Member;

    private sealed record FieldMember(FieldDeclaration Field) : Member;

    private sealed record MethodMember(MethodDeclaration Method) : Member;

    private static readonly TokenListParser<TokenKind, Member> FieldParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from colon in Token.EqualTo(TokenKind.Colon)
        from type in TypeParser
        select (Member)new FieldMember(new FieldDeclaration(
            name.ToStringValue(), type, Cover(SpanOf(name), type.Span)));

    private static readonly TokenListParser<TokenKind, Member> MethodParser =
        from pub in Token.EqualTo(TokenKind.Pub).OptionalOrDefault()
        from constant in Token.EqualTo(TokenKind.Const).OptionalOrDefault()
        from stat in Token.EqualTo(TokenKind.Static).OptionalOrDefault()
        from function in FunctionDeclarationParser
        select (Member)new MethodMember(new MethodDeclaration(
            stat.HasValue, function,
            Cover(pub.HasValue ? SpanOf(pub) : constant.HasValue ? SpanOf(constant) : stat.HasValue ? SpanOf(stat) : function.Span, function.Span),
            pub.HasValue, constant.HasValue));

    private static readonly TokenListParser<TokenKind, Member> MemberParser =
        FieldParser.Or(MethodParser);

    private static readonly TokenListParser<TokenKind, Member[]> MemberList =
        MemberParser.Then(first =>
                Token.EqualTo(TokenKind.NewLine).AtLeastOnce()
                     .IgnoreThen(MemberParser)
                     .Try()
                     .Many()
                     .Select(rest => rest.Prepend(first).ToArray()))
                    .OptionalOrDefault(Array.Empty<Member>());

    private static readonly TokenListParser<TokenKind, InterfaceReference> InterfaceReferenceParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from typeArgs in ComptimeTypeArgs.Select(a => (ArgList?)a).Try().OptionalOrDefault()
        select new InterfaceReference(
            name.ToStringValue(),
            typeArgs is null ? SpanOf(name) : Cover(SpanOf(name), typeArgs.End),
            typeArgs?.Arguments);

    private static readonly TokenListParser<TokenKind, InterfaceReference[]> ImplementsClause =
        (from _ in Token.EqualTo(TokenKind.NewLine).Many()
         from kw in Token.EqualTo(TokenKind.Implements)
         select kw)
        .Try()
        .IgnoreThen(InterfaceReferenceParser.AtLeastOnceDelimitedBy(Token.EqualTo(TokenKind.Comma)))
        .Or(Parse.Return<TokenKind, InterfaceReference[]>([]));

    private sealed record StructBody(
        InterfaceReference[] Implements,
        FieldDeclaration[] Fields,
        MethodDeclaration[] Methods,
        TextSpan End);

    private static readonly TokenListParser<TokenKind, StructBody> StructBodyParser =
        from implements in ImplementsClause
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from _ in Token.EqualTo(TokenKind.NewLine).Many()
        from members in MemberList
        from __ in Token.EqualTo(TokenKind.NewLine).Many()
        from close in Token.EqualTo(TokenKind.RightBrace)
        select new StructBody(
            implements,
            members.OfType<FieldMember>().Select(m => m.Field).ToArray(),
            members.OfType<MethodMember>().Select(m => m.Method).ToArray(),
            SpanOf(close));

    private static readonly TokenListParser<TokenKind, Statement> Const =
        from kw in Token.EqualTo(TokenKind.Const)
        from name in Token.EqualTo(TokenKind.Identifier)
        from type in TypeAnnotation
        from eq in Token.EqualTo(TokenKind.Equals)
        from init in Expr
        select DesugarConst(kw, name, type, init);

    // 'const Name = struct<...>/interface<...> { ... }' desugars directly to a comptime function.
    private static Statement DesugarConst(
        Token<TokenKind> kw, Token<TokenKind> name, TypeSyntax? type, Expression init)
    {
        var fullSpan = Cover(SpanOf(kw), init.Span);
        return init switch
        {
            StructTypeExpression { TypeParameters: { Count: > 0 } typeParams } structExpr =>
                new FunctionDeclaration(
                    name.ToStringValue(),
                    typeParams,
                    type ?? new NamedTypeSyntax("type", SpanOf(kw)),
                    [new ReturnStatement(structExpr with { TypeParameters = null }, structExpr.Span)],
                    fullSpan,
                    IsComptime: true),
            InterfaceTypeExpression { TypeParameters: { Count: > 0 } typeParams } ifaceExpr =>
                new FunctionDeclaration(
                    name.ToStringValue(),
                    typeParams,
                    type ?? new NamedTypeSyntax("type", SpanOf(kw)),
                    [new ReturnStatement(ifaceExpr with { TypeParameters = null }, ifaceExpr.Span)],
                    fullSpan,
                    IsComptime: true),
            _ => new ConstStatement(name.ToStringValue(), init, fullSpan, type),
        };
    }

    private static readonly TokenListParser<TokenKind, Expression> StructTypeExpr =
        from kw in Token.EqualTo(TokenKind.Struct)
        from genericParams in GenericParams.Select(p => (Parameter[]?)p).OptionalOrDefault()
        from body in StructBodyParser
        select (Expression)new StructTypeExpression(
            body.Fields, body.Methods, Cover(SpanOf(kw), body.End), body.Implements, genericParams);

    private static readonly TokenListParser<TokenKind, InterfaceMethodSignature> InterfaceMethodParser =
        from pub in Token.EqualTo(TokenKind.Pub).OptionalOrDefault()
        from constant in Token.EqualTo(TokenKind.Const).OptionalOrDefault()
        from fn in Token.EqualTo(TokenKind.Fn)
        from name in Token.EqualTo(TokenKind.Identifier)
        from open in Token.EqualTo(TokenKind.LeftParen)
        from parameters in ParameterParser.ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightParen)
        from result in TypeAnnotation
        select new InterfaceMethodSignature(
            name.ToStringValue(), parameters, result,
            pub.HasValue, constant.HasValue,
            Cover(pub.HasValue ? SpanOf(pub) : constant.HasValue ? SpanOf(constant) : SpanOf(fn),
                result?.Span ?? SpanOf(close)));

    private static readonly TokenListParser<TokenKind, InterfaceMethodSignature[]> InterfaceMemberList =
        InterfaceMethodParser.Then(first =>
                Token.EqualTo(TokenKind.NewLine).AtLeastOnce()
                    .IgnoreThen(InterfaceMethodParser)
                    .Try()
                    .Many()
                    .Select(rest => rest.Prepend(first).ToArray()))
            .OptionalOrDefault(Array.Empty<InterfaceMethodSignature>());

    private sealed record InterfaceBody(InterfaceMethodSignature[] Methods, TextSpan End);

    private static readonly TokenListParser<TokenKind, InterfaceBody> InterfaceBodyParser =
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from _ in Token.EqualTo(TokenKind.NewLine).Many()
        from methods in InterfaceMemberList
        from __ in Token.EqualTo(TokenKind.NewLine).Many()
        from close in Token.EqualTo(TokenKind.RightBrace)
        select new InterfaceBody(methods, SpanOf(close));

    private static readonly TokenListParser<TokenKind, Expression> InterfaceTypeExpr =
        from kw in Token.EqualTo(TokenKind.Interface)
        from genericParams in GenericParams.Select(p => (Parameter[]?)p).OptionalOrDefault()
        from body in InterfaceBodyParser
        select (Expression)new InterfaceTypeExpression(body.Methods, Cover(SpanOf(kw), body.End), genericParams);

    private static readonly TokenListParser<TokenKind, ErrorTagDeclaration> ErrorTagDeclParser =
        Token.EqualTo(TokenKind.Identifier)
             .Select(t => new ErrorTagDeclaration(t.ToStringValue(), SpanOf(t)));

    private static readonly TokenListParser<TokenKind, ErrorTagDeclaration[]> ErrorTagList =
        ErrorTagDeclParser.Then(first =>
                Token.EqualTo(TokenKind.Comma).Or(Token.EqualTo(TokenKind.NewLine)).AtLeastOnce()
                    .IgnoreThen(ErrorTagDeclParser)
                    .Try()
                    .Many()
                    .Select(rest => rest.Prepend(first).ToArray()))
            .OptionalOrDefault(Array.Empty<ErrorTagDeclaration>());

    private static readonly TokenListParser<TokenKind, Expression> ErrorSetTypeExpr =
        from kw in Token.EqualTo(TokenKind.Error)
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from _ in Token.EqualTo(TokenKind.NewLine).Many()
        from tags in ErrorTagList
        from __ in Token.EqualTo(TokenKind.NewLine).Or(Token.EqualTo(TokenKind.Comma)).Many()
        from close in Token.EqualTo(TokenKind.RightBrace)
        select (Expression)new ErrorSetTypeExpression(tags, Cover(SpanOf(kw), SpanOf(close)));

    private static readonly TokenListParser<TokenKind, Expression> ErrorTagExpr =
        from kw in Token.EqualTo(TokenKind.Error)
        from dot in Token.EqualTo(TokenKind.Dot)
        from tag in Token.EqualTo(TokenKind.Identifier)
        select (Expression)new ErrorTagExpression(tag.ToStringValue(), Cover(SpanOf(kw), SpanOf(tag)));

    // ---- Assignment: 'place (= | += | -= | *= | /=) expr' --------------------------------------

    private static readonly TokenListParser<TokenKind, BinaryOperator?> AssignOperator =
        Token.EqualTo(TokenKind.Equals).Value((BinaryOperator?)null)
             .Or(Token.EqualTo(TokenKind.PlusEquals).Value((BinaryOperator?)BinaryOperator.Add))
             .Or(Token.EqualTo(TokenKind.MinusEquals).Value((BinaryOperator?)BinaryOperator.Subtract))
             .Or(Token.EqualTo(TokenKind.StarEquals).Value((BinaryOperator?)BinaryOperator.Multiply))
             .Or(Token.EqualTo(TokenKind.SlashEquals).Value((BinaryOperator?)BinaryOperator.Divide));

    private static readonly TokenListParser<TokenKind, Expression> AssignTarget =
        (from star in Token.EqualTo(TokenKind.Star)
         from operand in Parse.Ref(() => Unary!)
         select (Expression)new DerefExpression(operand, Cover(SpanOf(star), operand.Span)))
        .Or(Postfix);

    private static readonly TokenListParser<TokenKind, Statement> Assignment =
        from target in AssignTarget
        from op in AssignOperator
        from value in Expr
        select (Statement)new AssignStatement(target, op, value, Cover(target.Span, value.Span));

    private static readonly TokenListParser<TokenKind, ImportItem> ImportItemParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from alias in (from asKw in Token.EqualToValue(TokenKind.Identifier, "as")
                       from target in Token.EqualTo(TokenKind.Identifier)
                       select target).OptionalOrDefault()
        select new ImportItem(
            name.ToStringValue(),
            alias.HasValue ? alias.ToStringValue() : null,
            alias.HasValue ? Cover(SpanOf(name), SpanOf(alias)) : SpanOf(name));

    private static readonly TokenListParser<TokenKind, Statement> NamedModuleImport =
        from import in Token.EqualTo(TokenKind.Import)
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from _ in Token.EqualTo(TokenKind.NewLine).Many()
        from items in ImportItemParser.ManyDelimitedBy(
            Token.EqualTo(TokenKind.NewLine).Many()
                 .IgnoreThen(Token.EqualTo(TokenKind.Comma))
                 .IgnoreThen(Token.EqualTo(TokenKind.NewLine).Many()))
        from trailing in Token.EqualTo(TokenKind.Comma).OptionalOrDefault()
        from __ in Token.EqualTo(TokenKind.NewLine).Many()
        from close in Token.EqualTo(TokenKind.RightBrace)
        from fromKw in Token.EqualToValue(TokenKind.Identifier, "from")
        from path in Token.EqualTo(TokenKind.StringLiteral)
        select (Statement)new ModuleImportDeclaration(
            UnquoteSimple(path.ToStringValue()), items, null, false, Cover(SpanOf(import), SpanOf(path)));

    private static readonly TokenListParser<TokenKind, Statement> NamespaceModuleImport =
        from import in Token.EqualTo(TokenKind.Import)
        from ns in Token.EqualTo(TokenKind.Identifier)
        from fromKw in Token.EqualToValue(TokenKind.Identifier, "from")
        from path in Token.EqualTo(TokenKind.StringLiteral)
        select (Statement)new ModuleImportDeclaration(
            UnquoteSimple(path.ToStringValue()), null, ns.ToStringValue(), false, Cover(SpanOf(import), SpanOf(path)));

    private static readonly TokenListParser<TokenKind, Statement> Import =
        NamedModuleImport.Try()
            .Or(NamespaceModuleImport.Try())
            .Or(from import in Token.EqualTo(TokenKind.Import)
                from module in Token.EqualTo(TokenKind.Identifier)
                from colon in Token.EqualTo(TokenKind.Colon)
                from name in Token.EqualTo(TokenKind.Identifier)
                select (Statement)new ImportDeclaration(module.ToStringValue(), name.ToStringValue(), Cover(SpanOf(import), SpanOf(name))));

    private static string UnquoteSimple(string raw) =>
        raw.Length >= 2 ? raw[1..^1] : raw;

    private static readonly TokenListParser<TokenKind, Statement> PubStatement =
        from pub in Token.EqualTo(TokenKind.Pub)
        from inner in NamedModuleImport.Try()
            .Or(NamespaceModuleImport.Try())
            .Or(Const)
            .Or(ComptimeFunction)
            .Or(Function)
        select inner switch
        {
            ModuleImportDeclaration mi => mi with { IsPublic = true, Span = Cover(SpanOf(pub), mi.Span) },
            ConstStatement c => c with { IsPublic = true, Span = Cover(SpanOf(pub), c.Span) },
            FunctionDeclaration f => f with { IsPublic = true, Span = Cover(SpanOf(pub), f.Span) },
            _ => inner,
        };

    private static readonly TokenListParser<TokenKind, Statement> CatchStatementParser =
        from target in Equality
        from kw in Token.EqualTo(TokenKind.Catch)
        from errorName in (from openParen in Token.EqualTo(TokenKind.LeftParen)
                           from name in Token.EqualTo(TokenKind.Identifier)
                           from closeParen in Token.EqualTo(TokenKind.RightParen)
                           select (string?)name.ToStringValue()).OptionalOrDefault()
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from body in Parse.Ref(() => BlockBody!)
        from close in Token.EqualTo(TokenKind.RightBrace)
        select (Statement)new CatchStatement(target, errorName, body, Cover(target.Span, SpanOf(close)));

    private static readonly TokenListParser<TokenKind, Statement> TestParser =
        from kw in Token.EqualToValue(TokenKind.Identifier, "test")
        from name in Token.EqualTo(TokenKind.StringLiteral)
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from body in Parse.Ref(() => BlockBody!)
        from close in Token.EqualTo(TokenKind.RightBrace)
        select (Statement)new TestDeclaration(UnquoteSimple(name.ToStringValue()), body, Cover(SpanOf(kw), SpanOf(close)));

    private static readonly TokenListParser<TokenKind, Statement> WhiteboxParser =
        from kw in Token.EqualToValue(TokenKind.Identifier, "whitebox")
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from _ in Token.EqualTo(TokenKind.NewLine).Many()
        from tests in TestParser.Select(t => (TestDeclaration)t).Try().Then(first =>
            Token.EqualTo(TokenKind.NewLine).AtLeastOnce()
                 .IgnoreThen(TestParser.Select(t => (TestDeclaration)t).Try())
                 .Many()
                 .Select(rest => rest.Prepend(first).ToArray()))
            .OptionalOrDefault(Array.Empty<TestDeclaration>())
        from __ in Token.EqualTo(TokenKind.NewLine).Many()
        from close in Token.EqualTo(TokenKind.RightBrace)
        select (Statement)new WhiteboxBlockDeclaration(tests, Cover(SpanOf(kw), SpanOf(close)));

    private static readonly TokenListParser<TokenKind, Statement> StatementParser =
        PubStatement.Or(Import).Or(Let).Or(Const).Or(ComptimeFunction).Or(Function).Or(TestParser.Try()).Or(WhiteboxParser.Try()).Or(If).Or(ForLoop).Or(WhileLoop).Or(Break).Or(Continue).Or(Return).Or(Assignment.Try()).Or(CatchStatementParser.Try()).Or(ExprStatement);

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
        var invalid = FindInvalidDeclaration(statements, true);
        if (invalid is not null)
            return new ParseResult(null, [new Diagnostic(
                SyntaxErrorCode,
                invalid switch
                {
                    TestDeclaration => "'test' declarations must be top-level.",
                    WhiteboxBlockDeclaration => "'whitebox' blocks must be top-level.",
                    _ => "Imports must be top-level and initializer lists require a construct method.",
                },
                DiagnosticSeverity.Error, invalid.Span)]);

        var span = statements.Length == 0
            ? new TextSpan(0, 0)
            : Cover(statements[0].Span, statements[^1].Span);
        return new ParseResult(new ProgramSyntax(statements, span), []);
    }

    // ---- Helpers -----------------------------------------------------------------------------

    private static SyntaxNode? FindInvalidDeclaration(IEnumerable<Statement> statements, bool topLevel)
    {
        foreach (var statement in statements)
        {
            if (statement is ImportDeclaration or ModuleImportDeclaration && !topLevel)
                return statement;
            if (statement is TestDeclaration test)
            {
                if (!topLevel)
                    return statement;
                var nested = FindInvalidDeclaration(test.Body, false);
                if (nested is not null) return nested;
            }
            if (statement is WhiteboxBlockDeclaration whitebox)
            {
                if (!topLevel)
                    return statement;
                foreach (var wbTest in whitebox.Tests)
                {
                    var nested = FindInvalidDeclaration(wbTest.Body, false);
                    if (nested is not null) return nested;
                }
            }
            if (statement is IfStatement ifStatement)
            {
                var nested = FindInvalidDeclaration(ifStatement.ThenBody, false)
                    ?? (ifStatement.ElseBody is { } elseBody ? FindInvalidDeclaration(elseBody, false) : null);
                if (nested is not null) return nested;
            }
            if (statement is LoopStatement loopStatement)
            {
                var nested = FindInvalidDeclaration(loopStatement.Body, false);
                if (nested is not null) return nested;
            }
            if (statement is CatchStatement catchStatement)
            {
                var nested = FindInvalidDeclaration(catchStatement.Body, false);
                if (nested is not null) return nested;
            }
            if (statement is FunctionDeclaration function)
            {
                if (function.Initializers is { Count: > 0 })
                    return function;
                var nested = FindInvalidDeclaration(function.Body, false);
                if (nested is not null) return nested;
                if (function.ExpressionBody is StructTypeExpression exprStruct)
                {
                    var invalidExprStruct = FindInvalidStructMethods(exprStruct.Methods);
                    if (invalidExprStruct is not null) return invalidExprStruct;
                }
                foreach (var ret in function.Body.OfType<ReturnStatement>())
                {
                    if (ret.Value is StructTypeExpression retStruct)
                    {
                        var invalidRetStruct = FindInvalidStructMethods(retStruct.Methods);
                        if (invalidRetStruct is not null) return invalidRetStruct;
                    }
                }
            }
            if (statement is ConstStatement { Initializer: StructTypeExpression constStruct })
            {
                var invalidStruct = FindInvalidStructMethods(constStruct.Methods);
                if (invalidStruct is not null) return invalidStruct;
            }
        }
        return null;
    }

    private static SyntaxNode? FindInvalidStructMethods(IReadOnlyList<MethodDeclaration> methods)
    {
        foreach (var method in methods)
        {
            if (method.Function.Initializers is { Count: > 0 } && method.Function.Name != "construct")
                return method;
            var nested = FindInvalidDeclaration(method.Function.Body, false);
            if (nested is not null) return nested;
        }
        return null;
    }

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
                TokenKind.EqualsEquals => BinaryOperator.Equal,
                TokenKind.BangEquals => BinaryOperator.NotEqual,
                TokenKind.Less => BinaryOperator.Less,
                TokenKind.LessEquals => BinaryOperator.LessEqual,
                TokenKind.Greater => BinaryOperator.Greater,
                TokenKind.GreaterEquals => BinaryOperator.GreaterEqual,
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
