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

    private sealed record ArgList(Expression[] Arguments, TextSpan End);

    private readonly record struct QualifiedIdentifier(string Name, TextSpan Span);

    private static readonly TokenListParser<TokenKind, Expression[]> ExprList =
        Parse.Ref(() => Expr).ManyDelimitedBy(Token.EqualTo(TokenKind.Comma));

    private static readonly TokenListParser<TokenKind, ArgList> ParenArgs =
        from open in Token.EqualTo(TokenKind.LeftParen)
        from args in ExprList
        from close in Token.EqualTo(TokenKind.RightParen)
        select new ArgList(args, SpanOf(close));

    private static readonly TokenListParser<TokenKind, ArgList> BraceValues =
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from values in ExprList
        from close in Token.EqualTo(TokenKind.RightBrace)
        select new ArgList(values, SpanOf(close));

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

    private static readonly TokenListParser<TokenKind, Parameter[]> GenericParams =
        from open in Token.EqualTo(TokenKind.Less)
        from parameters in Parse.Ref(() => ParameterParser!).AtLeastOnceDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.Greater)
        select parameters;

    private static readonly TokenListParser<TokenKind, ArgList> ComptimeTypeArgs =
        GenericArgs.Try()
            .Or(ParenArgs);

    private static readonly TokenListParser<TokenKind, QualifiedIdentifier> QualifiedName =
        from first in Token.EqualTo(TokenKind.Identifier)
        from second in (from dot in Token.EqualTo(TokenKind.Dot)
                        from part in Token.EqualTo(TokenKind.Identifier)
                        select part).OptionalOrDefault()
        select second.HasValue
            ? new QualifiedIdentifier($"{first.ToStringValue()}.{second.ToStringValue()}", Cover(SpanOf(first), SpanOf(second)))
            : new QualifiedIdentifier(first.ToStringValue(), SpanOf(first));

    private static readonly TokenListParser<TokenKind, Expression> Parenthesized =
        from open in Token.EqualTo(TokenKind.LeftParen)
        from inner in Parse.Ref(() => Expr)
        from close in Token.EqualTo(TokenKind.RightParen)
        select inner;

    private static readonly TokenListParser<TokenKind, Expression> IdentOperand = ParseIdentOperand;

    private static readonly TokenListParser<TokenKind, Expression> BracketExpr = ParseBracketExpr;

    private static readonly TokenListParser<TokenKind, Expression> Operand =
        IdentOperand
            .Or(Parse.Ref(() => StructTypeExpr!))
            .Or(Parse.Ref(() => InterfaceTypeExpr!))
            .Or(Parse.Ref(() => ErrorSetTypeExpr!).Try())
            .Or(Parse.Ref(() => ErrorTagExpr!))
            .Or(BracketExpr)
            .Or(Integer)
            .Or(Float)
            .Or(Bool)
            .Or(String)
            .Or(Parenthesized);

    // '.member', '.method(args)', or '.method<T>(args)' applied to the expression on its left.
    private static readonly TokenListParser<TokenKind, Func<Expression, Expression>> MemberSuffix = ParseMemberSuffix;

    private static readonly TokenListParser<TokenKind, Func<Expression, Expression>> IndexSuffix =
        from open in Token.EqualTo(TokenKind.LeftBracket)
        from index in Parse.Ref(() => Expr)
        from close in Token.EqualTo(TokenKind.RightBracket)
        select (Func<Expression, Expression>)(target =>
            new IndexExpression(target, index, Cover(target.Span, SpanOf(close))));

    private static readonly TokenListParser<TokenKind, Expression> Postfix =
        Operand.Then(operand => MemberSuffix.Or(IndexSuffix).Many().Select(suffixes =>
            suffixes.Aggregate(operand, (current, apply) => apply(current))));

    private static readonly TokenListParser<TokenKind, Expression> Unary =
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

    private static readonly TokenListParser<TokenKind, TypeSyntax> QualifiedTypeParser = ParseQualifiedType;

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
        .Or(from open in Token.EqualTo(TokenKind.LeftBracket)
            from length in ArrayLength
            from close in Token.EqualTo(TokenKind.RightBracket)
            from element in Parse.Ref(() => TypeParser!)
            select (TypeSyntax)new ArrayTypeSyntax(length, element, Cover(SpanOf(open), element.Span)))
        .Or(Token.EqualTo(TokenKind.Type)
                 .Select(t => (TypeSyntax)new NamedTypeSyntax("type", SpanOf(t))))
        .Or(QualifiedTypeParser);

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

    private static readonly TokenListParser<TokenKind, Statement> ExprOrAssignOrCatchStatement =
        input => ParseExpressionBasedStatement(input, allowCatchBlock: true);

    private static readonly TokenListParser<TokenKind, Statement> ExprOrAssignStatement =
        input => ParseExpressionBasedStatement(input, allowCatchBlock: false);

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
        Let.Or(ExprOrAssignStatement);

    private static readonly TokenListParser<TokenKind, Statement?> OptionalLoopHeaderStatement =
        LoopHeaderStatement.Select(s => (Statement?)s).OptionalOrDefault();

    private static readonly TokenListParser<TokenKind, Expression?> OptionalExpr =
        Expr.Select(e => (Expression?)e).OptionalOrDefault();

    private static readonly TokenListParser<TokenKind, LoopHeader> ForHeader = ParseForHeader;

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

    // ---- Structs: 'const Name = struct { field: Type | [pub] [const] [static] fn ... }' -----

    private abstract record Member;

    private sealed record FieldMember(FieldDeclaration Field) : Member;

    private sealed record MethodMember(MethodDeclaration Method) : Member;

    private static readonly TokenListParser<TokenKind, Member> FieldParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from colon in Token.EqualTo(TokenKind.Colon)
        from type in TypeParser
        select (Member)new FieldMember(new FieldDeclaration(
            name.ToStringValue(), type, Cover(SpanOf(name), type.Span)));

    private sealed record ParsedMethodFunction(FunctionDeclaration Function, bool MovesSelf);

    private static readonly TokenListParser<TokenKind, bool> MoveSelfPrefix =
        (from moveKw in Token.EqualToValue(TokenKind.Identifier, "move")
         from selfKw in Token.EqualToValue(TokenKind.Identifier, "self")
         select true).Try();

    private static readonly TokenListParser<TokenKind, ParsedMethodFunction> MethodFunctionParser =
        from fn in Token.EqualTo(TokenKind.Fn)
        from name in Token.EqualTo(TokenKind.Identifier)
        from genericParams in GenericParams.Select(p => (Parameter[]?)p).Try().OptionalOrDefault()
        from open in Token.EqualTo(TokenKind.LeftParen)
        from parsedParams in MoveSelfPrefix.Then(movesSelf =>
            (from comma in Token.EqualTo(TokenKind.Comma)
             from rest in ParameterParser.AtLeastOnceDelimitedBy(Token.EqualTo(TokenKind.Comma))
             select (Params: rest, MovesSelf: movesSelf))
            .Or(Parse.Return<TokenKind, (Parameter[] Params, bool MovesSelf)>((Array.Empty<Parameter>(), movesSelf))))
            .Or(ParameterParser.ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
                .Select(p => (Params: p, MovesSelf: false)))
        from close in Token.EqualTo(TokenKind.RightParen)
        from header in FunctionHeaderParser
        from body in FunctionBodyParser
        select new ParsedMethodFunction(
            new FunctionDeclaration(
                name.ToStringValue(),
                genericParams is null
                    ? parsedParams.Params
                    : genericParams.Select(p => p with { IsComptime = true }).Concat(parsedParams.Params).ToArray(),
                header.ReturnType, body.Statements, Cover(SpanOf(fn), body.End), body.Expression, header.Initializers),
            parsedParams.MovesSelf);

    private static readonly TokenListParser<TokenKind, Member> MethodParser =
        from pub in Token.EqualTo(TokenKind.Pub).OptionalOrDefault()
        from constant in Token.EqualTo(TokenKind.Const).OptionalOrDefault()
        from stat in Token.EqualTo(TokenKind.Static).OptionalOrDefault()
        from parsed in MethodFunctionParser
        select (Member)new MethodMember(new MethodDeclaration(
            stat.HasValue, parsed.Function,
            Cover(pub.HasValue ? SpanOf(pub) : constant.HasValue ? SpanOf(constant) : stat.HasValue ? SpanOf(stat) : parsed.Function.Span, parsed.Function.Span),
            pub.HasValue, constant.HasValue, parsed.MovesSelf));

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

    // ---- Imports & statements ----------------------------------------------------------------

    private static readonly TokenListParser<TokenKind, ImportItem> ImportItemParser =
        from name in Token.EqualTo(TokenKind.Identifier)
        from alias in (from asKw in Token.EqualToValue(TokenKind.Identifier, "as")
                       from target in Token.EqualTo(TokenKind.Identifier)
                       select target).OptionalOrDefault()
        select new ImportItem(
            name.ToStringValue(),
            alias.HasValue ? alias.ToStringValue() : null,
            alias.HasValue ? Cover(SpanOf(name), SpanOf(alias)) : SpanOf(name));

    private static readonly TokenListParser<TokenKind, ImportItem[]> NamedImportItems = ParseNamedImportItems;

    private static readonly TokenListParser<TokenKind, Statement> NamedModuleImport =
        from import in Token.EqualTo(TokenKind.Import)
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from items in NamedImportItems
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

    private static string UnquoteEscaped(string raw)
    {
        if (raw.Length < 2)
            return raw;
        var inner = raw[1..^1];
        if (!inner.Contains('\\'))
            return inner;
        var sb = new System.Text.StringBuilder(inner.Length);
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\' && i + 1 < inner.Length)
            {
                i++;
                sb.Append(inner[i] switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '0' => '\0',
                    '\\' => '\\',
                    '"' => '"',
                    var c => c,
                });
            }
            else
            {
                sb.Append(inner[i]);
            }
        }
        return sb.ToString();
    }

    // ---- Extern declarations: 'extern "<abi>" { ... }' and '[pub] extern "<abi>" fn/type ...' ---

    private abstract record ExternItem;
    private sealed record ExternDirectiveItem(ExternDirectiveSyntax Directive) : ExternItem;
    private sealed record ExternTypeItem(ExternTypeDeclaration Type) : ExternItem;
    private sealed record ExternFunctionItem(ExternFunctionDeclaration Function) : ExternItem;

    private static readonly TokenListParser<TokenKind, ExternTypeDeclaration> ExternTypeDeclParser =
        from pub in Token.EqualTo(TokenKind.Pub).OptionalOrDefault()
        from owned in Token.EqualToValue(TokenKind.Identifier, "owned").Try().OptionalOrDefault()
        from kw in Token.EqualTo(TokenKind.Type)
        from name in Token.EqualTo(TokenKind.Identifier)
        from native in (from eq in Token.EqualTo(TokenKind.Equals)
                        from str in Token.EqualTo(TokenKind.StringLiteral)
                        select str).OptionalOrDefault()
        select new ExternTypeDeclaration(
            name.ToStringValue(),
            native.HasValue ? UnquoteEscaped(native.ToStringValue()) : null,
            owned.HasValue,
            pub.HasValue,
            Cover(
                pub.HasValue ? SpanOf(pub) : owned.HasValue ? SpanOf(owned) : SpanOf(kw),
                native.HasValue ? SpanOf(native) : SpanOf(name)));

    private static readonly TokenListParser<TokenKind, ExternFunctionDeclaration> ExternFunctionDeclParser =
        from pub in Token.EqualTo(TokenKind.Pub).OptionalOrDefault()
        from fn in Token.EqualTo(TokenKind.Fn)
        from name in Token.EqualTo(TokenKind.Identifier)
        from genericParams in GenericParams.Select(p => (Parameter[]?)p).Try().OptionalOrDefault()
        from open in Token.EqualTo(TokenKind.LeftParen)
        from parameters in ParameterParser.ManyDelimitedBy(Token.EqualTo(TokenKind.Comma))
        from close in Token.EqualTo(TokenKind.RightParen)
        from returnType in ReturnType
        from binding in (from asKw in Token.EqualToValue(TokenKind.Identifier, "as")
                         from str in Token.EqualTo(TokenKind.StringLiteral)
                         select str).OptionalOrDefault()
        select new ExternFunctionDeclaration(
            name.ToStringValue(),
            genericParams is null
                ? parameters
                : genericParams.Select(p => p with { IsComptime = true }).Concat(parameters).ToArray(),
            returnType,
            binding.HasValue ? UnquoteEscaped(binding.ToStringValue()) : null,
            pub.HasValue,
            Cover(
                pub.HasValue ? SpanOf(pub) : SpanOf(fn),
                binding.HasValue ? SpanOf(binding) : returnType?.Span ?? SpanOf(close)));

    private static readonly TokenListParser<TokenKind, ExternDirectiveSyntax> ExternDirectiveParser =
        from key in Token.EqualTo(TokenKind.Identifier)
        from value in Token.EqualTo(TokenKind.StringLiteral)
        select new ExternDirectiveSyntax(key.ToStringValue(), UnquoteEscaped(value.ToStringValue()), Cover(SpanOf(key), SpanOf(value)));

    private static readonly TokenListParser<TokenKind, ExternItem> ExternItemParser =
        ExternTypeDeclParser.Select(t => (ExternItem)new ExternTypeItem(t)).Try()
            .Or(ExternFunctionDeclParser.Select(f => (ExternItem)new ExternFunctionItem(f)).Try())
            .Or(ExternDirectiveParser.Select(d => (ExternItem)new ExternDirectiveItem(d)));

    private static readonly TokenListParser<TokenKind, ExternItem[]> ExternItemList =
        ExternItemParser.Then(first =>
                Token.EqualTo(TokenKind.NewLine).AtLeastOnce()
                     .IgnoreThen(ExternItemParser)
                     .Try()
                     .Many()
                     .Select(rest => rest.Prepend(first).ToArray()))
            .OptionalOrDefault(Array.Empty<ExternItem>());

    private static readonly TokenListParser<TokenKind, Statement> ExternBlockParser =
        from kw in Token.EqualTo(TokenKind.Extern)
        from abi in Token.EqualTo(TokenKind.StringLiteral)
        from open in Token.EqualTo(TokenKind.LeftBrace)
        from _ in Token.EqualTo(TokenKind.NewLine).Many()
        from items in ExternItemList
        from __ in Token.EqualTo(TokenKind.NewLine).Many()
        from close in Token.EqualTo(TokenKind.RightBrace)
        select (Statement)new ExternBlockDeclaration(
            UnquoteEscaped(abi.ToStringValue()),
            items.OfType<ExternDirectiveItem>().Select(i => i.Directive).ToArray(),
            items.OfType<ExternTypeItem>().Select(i => i.Type).ToArray(),
            items.OfType<ExternFunctionItem>().Select(i => i.Function).ToArray(),
            Cover(SpanOf(kw), SpanOf(close)));

    private static readonly TokenListParser<TokenKind, Statement> ExternSingleParser =
        from kw in Token.EqualTo(TokenKind.Extern)
        from abi in Token.EqualTo(TokenKind.StringLiteral)
        from item in ExternTypeDeclParser.Select(t => (ExternItem)new ExternTypeItem(t)).Try()
            .Or(ExternFunctionDeclParser.Select(f => (ExternItem)new ExternFunctionItem(f)))
        select (Statement)(item switch
        {
            ExternTypeItem ti => new ExternBlockDeclaration(
                UnquoteEscaped(abi.ToStringValue()), [], [ti.Type], [], Cover(SpanOf(kw), ti.Type.Span)),
            ExternFunctionItem fi => new ExternBlockDeclaration(
                UnquoteEscaped(abi.ToStringValue()), [], [], [fi.Function], Cover(SpanOf(kw), fi.Function.Span)),
            _ => throw new InvalidOperationException($"Unexpected extern item: {item.GetType().Name}"),
        });

    private static readonly TokenListParser<TokenKind, Statement> ExternStatement =
        ExternBlockParser.Try().Or(ExternSingleParser);

    private static readonly TokenListParser<TokenKind, Statement> PubStatement =
        from pub in Token.EqualTo(TokenKind.Pub)
        from inner in NamedModuleImport.Try()
            .Or(NamespaceModuleImport.Try())
            .Or(ExternSingleParser.Try())
            .Or(Const)
            .Or(ComptimeFunction)
            .Or(Function)
        select (Statement)(inner switch
        {
            ModuleImportDeclaration mi => mi with { IsPublic = true, Span = Cover(SpanOf(pub), mi.Span) },
            ExternBlockDeclaration eb => eb with
            {
                Types = eb.Types.Select(t => t with { IsPublic = true }).ToArray(),
                Functions = eb.Functions.Select(f => f with { IsPublic = true }).ToArray(),
                Span = Cover(SpanOf(pub), eb.Span),
            },
            ConstStatement c => c with { IsPublic = true, Span = Cover(SpanOf(pub), c.Span) },
            FunctionDeclaration f => f with { IsPublic = true, Span = Cover(SpanOf(pub), f.Span) },
            _ => throw new InvalidOperationException($"Unexpected pub statement: {inner.GetType().Name}"),
        });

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
        PubStatement.Or(Import).Or(ExternStatement).Or(Let).Or(Const).Or(ComptimeFunction).Or(Function).Or(TestParser.Try()).Or(WhiteboxParser.Try()).Or(If).Or(ForLoop).Or(WhileLoop).Or(Break).Or(Continue).Or(Return).Or(ExprOrAssignOrCatchStatement);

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
                    ExternBlockDeclaration => "'extern' declarations must be top-level.",
                    _ => "Imports must be top-level and initializer lists require a construct method.",
                },
                DiagnosticSeverity.Error, invalid.Span)]);

        var span = statements.Length == 0
            ? new TextSpan(0, 0)
            : Cover(statements[0].Span, statements[^1].Span);
        return new ParseResult(new ProgramSyntax(statements, span), []);
    }

    // ---- Left-factored parsers & lookahead helpers -------------------------------------------

    private static bool TryPeek(TokenList<TokenKind> input, out Token<TokenKind> token)
    {
        var next = input.ConsumeToken();
        if (next.HasValue)
        {
            token = next.Value;
            return true;
        }
        token = default;
        return false;
    }

    private static bool TryPeekKind(TokenList<TokenKind> input, TokenKind kind) =>
        TryPeek(input, out var token) && token.Kind == kind;

    private static TokenList<TokenKind> SkipNewLines(TokenList<TokenKind> input)
    {
        var cursor = input;
        while (TryPeekKind(cursor, TokenKind.NewLine))
            cursor = cursor.ConsumeToken().Remainder;
        return cursor;
    }

    private static bool IsTypeStartToken(TokenKind kind) =>
        kind is TokenKind.Ampersand or TokenKind.Shared or TokenKind.Weak
            or TokenKind.Bang or TokenKind.Type or TokenKind.Identifier;

    private static bool HasGenericArgList(TokenList<TokenKind> input, bool allowBrace, bool allowParen, bool allowDot = false)
    {
        var first = input.ConsumeToken();
        if (!first.HasValue || first.Value.Kind != TokenKind.Less)
            return false;

        var cursor = first.Remainder;
        var angleDepth = 1;
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;
        var hasTokens = false;

        while (!cursor.IsAtEnd)
        {
            var next = cursor.ConsumeToken();
            if (!next.HasValue)
                return false;

            var kind = next.Value.Kind;
            cursor = next.Remainder;

            if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
            {
                if (kind == TokenKind.Greater)
                {
                    angleDepth--;
                    if (angleDepth == 0)
                    {
                        if (!hasTokens)
                            return false;
                        return TryPeek(cursor, out var after)
                            && ((allowParen && after.Kind == TokenKind.LeftParen)
                                || (allowBrace && after.Kind == TokenKind.LeftBrace)
                                || (allowDot && after.Kind == TokenKind.Dot));
                    }
                    continue;
                }

                if (kind == TokenKind.Less)
                {
                    angleDepth++;
                    hasTokens = true;
                    continue;
                }

                if (kind is TokenKind.NewLine or TokenKind.Semicolon
                    or TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace
                    or TokenKind.Equals or TokenKind.EqualsEquals or TokenKind.BangEquals
                    or TokenKind.LessEquals or TokenKind.GreaterEquals
                    or TokenKind.PlusEquals or TokenKind.MinusEquals or TokenKind.StarEquals or TokenKind.SlashEquals
                    or TokenKind.FatArrow
                    or TokenKind.Let or TokenKind.Fn or TokenKind.Return
                    or TokenKind.If or TokenKind.Else or TokenKind.For or TokenKind.While
                    or TokenKind.Break or TokenKind.Continue or TokenKind.Import
                    or TokenKind.Pub or TokenKind.Const or TokenKind.Static
                    or TokenKind.Implements or TokenKind.Catch)
                    return false;
            }

            hasTokens = true;
            switch (kind)
            {
                case TokenKind.LeftParen:
                    parenDepth++;
                    break;
                case TokenKind.RightParen:
                    parenDepth--;
                    if (parenDepth < 0) return false;
                    break;
                case TokenKind.LeftBracket:
                    bracketDepth++;
                    break;
                case TokenKind.RightBracket:
                    bracketDepth--;
                    if (bracketDepth < 0) return false;
                    break;
                case TokenKind.LeftBrace:
                    braceDepth++;
                    break;
                case TokenKind.RightBrace:
                    braceDepth--;
                    if (braceDepth < 0) return false;
                    break;
            }
        }

        return false;
    }

    private static TokenListParserResult<TokenKind, Expression> ParseIdentOperand(TokenList<TokenKind> input)
    {
        var firstResult = input.ConsumeToken();
        if (!firstResult.HasValue || firstResult.Value.Kind != TokenKind.Identifier)
            return TokenListParserResult.Empty<TokenKind, Expression>(input);

        var first = firstResult.Value;
        var firstName = first.ToStringValue();
        var firstSpan = SpanOf(first);
        var cursor = firstResult.Remainder;

        Token<TokenKind>? second = null;
        if (TryPeekKind(cursor, TokenKind.Dot))
        {
            var dotResult = cursor.ConsumeToken();
            var memberResult = dotResult.Remainder.ConsumeToken();
            if (memberResult.HasValue && memberResult.Value.Kind == TokenKind.Identifier)
            {
                second = memberResult.Value;
                cursor = memberResult.Remainder;
            }
            else
            {
                return TokenListParserResult.Value<TokenKind, Expression>(
                    new NameExpression(firstName, firstSpan), input, cursor);
            }
        }

        var secondName = second?.ToStringValue();
        var qualifiedName = secondName is null ? firstName : $"{firstName}.{secondName}";

        if (TryPeekKind(cursor, TokenKind.LeftBrace))
        {
            var brace = BraceValues(cursor);
            if (!brace.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, ArgList, Expression>(brace);
            return TokenListParserResult.Value<TokenKind, Expression>(
                new StructLiteral(qualifiedName, brace.Value.Arguments, Cover(firstSpan, brace.Value.End)),
                input, brace.Remainder);
        }

        if (TryPeekKind(cursor, TokenKind.LeftParen))
        {
            var paren = ParenArgs(cursor);
            if (!paren.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, ArgList, Expression>(paren);

            if (TryPeekKind(paren.Remainder, TokenKind.LeftBrace))
            {
                var brace = BraceValues(paren.Remainder);
                if (!brace.HasValue)
                    return TokenListParserResult.CastEmpty<TokenKind, ArgList, Expression>(brace);
                return TokenListParserResult.Value<TokenKind, Expression>(
                    new StructLiteral(qualifiedName, brace.Value.Arguments, Cover(firstSpan, brace.Value.End), paren.Value.Arguments),
                    input, brace.Remainder);
            }

            Expression callExpr = secondName is null
                ? new CallExpression(firstName, paren.Value.Arguments, Cover(firstSpan, paren.Value.End))
                : new MethodCallExpression(new NameExpression(firstName, firstSpan), secondName, paren.Value.Arguments, Cover(firstSpan, paren.Value.End));
            return TokenListParserResult.Value(callExpr, input, paren.Remainder);
        }

        if (HasGenericArgList(cursor, allowBrace: true, allowParen: true, allowDot: true))
        {
            var typeArgs = GenericArgs(cursor);
            if (typeArgs.HasValue)
            {
                if (TryPeekKind(typeArgs.Remainder, TokenKind.LeftBrace))
                {
                    var brace = BraceValues(typeArgs.Remainder);
                    if (!brace.HasValue)
                        return TokenListParserResult.CastEmpty<TokenKind, ArgList, Expression>(brace);
                    return TokenListParserResult.Value<TokenKind, Expression>(
                        new StructLiteral(qualifiedName, brace.Value.Arguments, Cover(firstSpan, brace.Value.End), typeArgs.Value.Arguments),
                        input, brace.Remainder);
                }

                if (TryPeekKind(typeArgs.Remainder, TokenKind.LeftParen))
                {
                    var paren = ParenArgs(typeArgs.Remainder);
                    if (!paren.HasValue)
                        return TokenListParserResult.CastEmpty<TokenKind, ArgList, Expression>(paren);
                    var allArgs = typeArgs.Value.Arguments.Concat(paren.Value.Arguments).ToArray();
                    Expression callExpr = secondName is null
                        ? new CallExpression(firstName, allArgs, Cover(firstSpan, paren.Value.End))
                        : new MethodCallExpression(new NameExpression(firstName, firstSpan), secondName, allArgs, Cover(firstSpan, paren.Value.End));
                    return TokenListParserResult.Value(callExpr, input, paren.Remainder);
                }

                if (TryPeekKind(typeArgs.Remainder, TokenKind.Dot))
                {
                    var fullSpan = Cover(firstSpan, typeArgs.Value.End);
                    return TokenListParserResult.Value<TokenKind, Expression>(
                        new TypeExpression(new CallTypeSyntax(qualifiedName, typeArgs.Value.Arguments, fullSpan), fullSpan),
                        input, typeArgs.Remainder);
                }
            }
        }

        Expression result = second is { } secondToken
            ? new MemberExpression(new NameExpression(firstName, firstSpan), secondToken.ToStringValue(), Cover(firstSpan, SpanOf(secondToken)))
            : new NameExpression(firstName, firstSpan);
        return TokenListParserResult.Value(result, input, cursor);
    }

    private static TokenListParserResult<TokenKind, Func<Expression, Expression>> ParseMemberSuffix(TokenList<TokenKind> input)
    {
        var dot = input.ConsumeToken();
        if (!dot.HasValue || dot.Value.Kind != TokenKind.Dot)
            return TokenListParserResult.Empty<TokenKind, Func<Expression, Expression>>(input);

        var memberResult = Token.EqualTo(TokenKind.Identifier)(dot.Remainder);
        if (!memberResult.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, Token<TokenKind>, Func<Expression, Expression>>(memberResult);

        var member = memberResult.Value;
        var memberName = member.ToStringValue();
        var memberSpan = SpanOf(member);
        var cursor = memberResult.Remainder;

        if (TryPeekKind(cursor, TokenKind.LeftParen))
        {
            var paren = ParenArgs(cursor);
            if (!paren.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, ArgList, Func<Expression, Expression>>(paren);
            var args = paren.Value.Arguments;
            var end = paren.Value.End;
            return TokenListParserResult.Value<TokenKind, Func<Expression, Expression>>(
                target => new MethodCallExpression(target, memberName, args, Cover(target.Span, end)),
                input, paren.Remainder);
        }

        if (HasGenericArgList(cursor, allowBrace: false, allowParen: true))
        {
            var typeArgs = GenericArgs(cursor);
            if (typeArgs.HasValue && TryPeekKind(typeArgs.Remainder, TokenKind.LeftParen))
            {
                var paren = ParenArgs(typeArgs.Remainder);
                if (!paren.HasValue)
                    return TokenListParserResult.CastEmpty<TokenKind, ArgList, Func<Expression, Expression>>(paren);
                var allArgs = typeArgs.Value.Arguments.Concat(paren.Value.Arguments).ToArray();
                var end = paren.Value.End;
                return TokenListParserResult.Value<TokenKind, Func<Expression, Expression>>(
                    target => new MethodCallExpression(target, memberName, allArgs, Cover(target.Span, end)),
                    input, paren.Remainder);
            }
        }

        return TokenListParserResult.Value<TokenKind, Func<Expression, Expression>>(
            target => new MemberExpression(target, memberName, Cover(target.Span, memberSpan)),
            input, cursor);
    }

    private static TokenListParserResult<TokenKind, Expression> ParseBracketExpr(TokenList<TokenKind> input)
    {
        var openResult = input.ConsumeToken();
        if (!openResult.HasValue || openResult.Value.Kind != TokenKind.LeftBracket)
            return TokenListParserResult.Empty<TokenKind, Expression>(input);

        var openSpan = SpanOf(openResult.Value);
        var elementsResult = ExprList(openResult.Remainder);
        if (!elementsResult.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, Expression[], Expression>(elementsResult);

        var closeResult = Token.EqualTo(TokenKind.RightBracket)(elementsResult.Remainder);
        if (!closeResult.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, Token<TokenKind>, Expression>(closeResult);

        var elements = elementsResult.Value;
        var closeSpan = SpanOf(closeResult.Value);
        var cursor = closeResult.Remainder;

        if (elements.Length != 1)
        {
            return TokenListParserResult.Value<TokenKind, Expression>(
                new ArrayLiteral(elements, Cover(openSpan, closeSpan)), input, cursor);
        }

        List<(TextSpan OpenSpan, Expression Expr, TextSpan CloseSpan)>? extraBrackets = null;
        while (TryPeekKind(cursor, TokenKind.LeftBracket))
        {
            var nextOpen = cursor.ConsumeToken();
            var nextExpr = Expr(nextOpen.Remainder);
            if (!nextExpr.HasValue)
                return nextExpr;
            var nextClose = Token.EqualTo(TokenKind.RightBracket)(nextExpr.Remainder);
            if (!nextClose.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, Token<TokenKind>, Expression>(nextClose);

            extraBrackets ??= [];
            extraBrackets.Add((SpanOf(nextOpen.Value), nextExpr.Value, SpanOf(nextClose.Value)));
            cursor = nextClose.Remainder;
        }

        if (TryPeek(cursor, out var nextToken) && IsTypeStartToken(nextToken.Kind))
        {
            var elementType = TypeParser(cursor);
            if (!elementType.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, TypeSyntax, Expression>(elementType);

            var currentType = elementType.Value;
            if (extraBrackets is not null)
            {
                for (var i = extraBrackets.Count - 1; i >= 0; i--)
                {
                    var (bOpen, bExpr, _) = extraBrackets[i];
                    currentType = new ArrayTypeSyntax(bExpr, currentType, Cover(bOpen, currentType.Span));
                }
            }
            var outerArrayType = new ArrayTypeSyntax(elements[0], currentType, Cover(openSpan, currentType.Span));
            return TokenListParserResult.Value<TokenKind, Expression>(
                new TypeExpression(outerArrayType, outerArrayType.Span), input, elementType.Remainder);
        }

        Expression result = new ArrayLiteral(elements, Cover(openSpan, closeSpan));
        if (extraBrackets is not null)
        {
            foreach (var (_, bExpr, bClose) in extraBrackets)
                result = new IndexExpression(result, bExpr, Cover(result.Span, bClose));
        }
        return TokenListParserResult.Value(result, input, cursor);
    }

    private static TokenListParserResult<TokenKind, TypeSyntax> ParseQualifiedType(TokenList<TokenKind> input)
    {
        var nameResult = QualifiedName(input);
        if (!nameResult.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, QualifiedIdentifier, TypeSyntax>(nameResult);

        var name = nameResult.Value;
        var cursor = nameResult.Remainder;

        if (TryPeekKind(cursor, TokenKind.Bang))
        {
            var bang = cursor.ConsumeToken();
            var payload = TypeParser(bang.Remainder);
            if (!payload.HasValue)
                return payload;
            return TokenListParserResult.Value<TokenKind, TypeSyntax>(
                new ErrorUnionTypeSyntax(payload.Value, Cover(name.Span, payload.Value.Span), name.Name),
                input, payload.Remainder);
        }

        if (TryPeekKind(cursor, TokenKind.Less))
        {
            var args = GenericArgs(cursor);
            if (!args.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, ArgList, TypeSyntax>(args);
            return TokenListParserResult.Value<TokenKind, TypeSyntax>(
                new CallTypeSyntax(name.Name, args.Value.Arguments, Cover(name.Span, args.Value.End)),
                input, args.Remainder);
        }

        if (TryPeekKind(cursor, TokenKind.LeftParen))
        {
            var args = ParenArgs(cursor);
            if (!args.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, ArgList, TypeSyntax>(args);
            return TokenListParserResult.Value<TokenKind, TypeSyntax>(
                new CallTypeSyntax(name.Name, args.Value.Arguments, Cover(name.Span, args.Value.End)),
                input, args.Remainder);
        }

        return TokenListParserResult.Value<TokenKind, TypeSyntax>(
            new NamedTypeSyntax(name.Name, name.Span), input, cursor);
    }

    private static bool TryGetAssignOperator(TokenKind kind, out BinaryOperator? op)
    {
        switch (kind)
        {
            case TokenKind.Equals:
                op = null;
                return true;
            case TokenKind.PlusEquals:
                op = BinaryOperator.Add;
                return true;
            case TokenKind.MinusEquals:
                op = BinaryOperator.Subtract;
                return true;
            case TokenKind.StarEquals:
                op = BinaryOperator.Multiply;
                return true;
            case TokenKind.SlashEquals:
                op = BinaryOperator.Divide;
                return true;
            default:
                op = null;
                return false;
        }
    }

    private static bool IsAssignTargetSyntax(Expression expr) =>
        expr is not (BinaryExpression or UnaryExpression or TryExpression
            or BorrowExpression or SharedExpression or WeakExpression or CatchExpression);

    private static bool LooksLikeCatchBlock(TokenList<TokenKind> afterCatch)
    {
        if (TryPeekKind(afterCatch, TokenKind.LeftBrace))
            return true;

        var openParen = afterCatch.ConsumeToken();
        if (!openParen.HasValue || openParen.Value.Kind != TokenKind.LeftParen)
            return false;
        var ident = openParen.Remainder.ConsumeToken();
        if (!ident.HasValue || ident.Value.Kind != TokenKind.Identifier)
            return false;
        var closeParen = ident.Remainder.ConsumeToken();
        if (!closeParen.HasValue || closeParen.Value.Kind != TokenKind.RightParen)
            return false;
        return TryPeekKind(closeParen.Remainder, TokenKind.LeftBrace);
    }

    private static TokenListParserResult<TokenKind, Statement> ParseExpressionBasedStatement(
        TokenList<TokenKind> input, bool allowCatchBlock)
    {
        var exprResult = Equality(input);
        if (!exprResult.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, Expression, Statement>(exprResult);

        var left = exprResult.Value;
        var cursor = exprResult.Remainder;

        if (IsAssignTargetSyntax(left) && TryPeek(cursor, out var nextToken) && TryGetAssignOperator(nextToken.Kind, out var assignOp))
        {
            var opToken = cursor.ConsumeToken();
            var rhs = Expr(opToken.Remainder);
            if (!rhs.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, Expression, Statement>(rhs);
            return TokenListParserResult.Value<TokenKind, Statement>(
                new AssignStatement(left, assignOp, rhs.Value, Cover(left.Span, rhs.Value.Span)),
                input, rhs.Remainder);
        }

        if (TryPeekKind(cursor, TokenKind.Catch))
        {
            var catchToken = cursor.ConsumeToken();
            var afterCatch = catchToken.Remainder;

            if (allowCatchBlock && LooksLikeCatchBlock(afterCatch))
            {
                string? errorName = null;
                var bodyStart = afterCatch;
                if (TryPeekKind(afterCatch, TokenKind.LeftParen))
                {
                    var openParen = afterCatch.ConsumeToken();
                    var ident = openParen.Remainder.ConsumeToken();
                    var closeParen = ident.Remainder.ConsumeToken();
                    errorName = ident.Value.ToStringValue();
                    bodyStart = closeParen.Remainder;
                }

                var openBrace = bodyStart.ConsumeToken();
                var body = BlockBody(openBrace.Remainder);
                if (!body.HasValue)
                    return TokenListParserResult.CastEmpty<TokenKind, Statement[], Statement>(body);
                var closeBrace = Token.EqualTo(TokenKind.RightBrace)(body.Remainder);
                if (!closeBrace.HasValue)
                    return TokenListParserResult.CastEmpty<TokenKind, Token<TokenKind>, Statement>(closeBrace);

                return TokenListParserResult.Value<TokenKind, Statement>(
                    new CatchStatement(left, errorName, body.Value, Cover(left.Span, SpanOf(closeBrace.Value))),
                    input, closeBrace.Remainder);
            }

            var fallback = CatchExpr(afterCatch);
            if (!fallback.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, Expression, Statement>(fallback);
            var catchExpr = new CatchExpression(left, fallback.Value, Cover(left.Span, fallback.Value.Span));
            return TokenListParserResult.Value<TokenKind, Statement>(
                new ExpressionStatement(catchExpr, catchExpr.Span), input, fallback.Remainder);
        }

        return TokenListParserResult.Value<TokenKind, Statement>(
            new ExpressionStatement(left, left.Span), input, cursor);
    }

    private static TokenListParserResult<TokenKind, LoopHeader> ParseForHeader(TokenList<TokenKind> input)
    {
        var open = input.ConsumeToken();
        if (!open.HasValue || open.Value.Kind != TokenKind.LeftParen)
            return TokenListParserResult.Empty<TokenKind, LoopHeader>(input);

        var cursor = open.Remainder;
        Statement? init = null;
        if (!TryPeekKind(cursor, TokenKind.Semicolon))
        {
            var first = LoopHeaderStatement(cursor);
            if (!first.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, Statement, LoopHeader>(first);

            if (TryPeekKind(first.Remainder, TokenKind.RightParen) && first.Value is ExpressionStatement exprStmt)
            {
                var closeCond = first.Remainder.ConsumeToken();
                return TokenListParserResult.Value(
                    new LoopHeader(null, exprStmt.Expression, null), input, closeCond.Remainder);
            }

            init = first.Value;
            cursor = first.Remainder;
        }

        var semi1 = Token.EqualTo(TokenKind.Semicolon)(cursor);
        if (!semi1.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, Token<TokenKind>, LoopHeader>(semi1);

        var cond = OptionalExpr(semi1.Remainder);
        if (!cond.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, Expression?, LoopHeader>(cond);

        var semi2 = Token.EqualTo(TokenKind.Semicolon)(cond.Remainder);
        if (!semi2.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, Token<TokenKind>, LoopHeader>(semi2);

        var step = OptionalLoopHeaderStatement(semi2.Remainder);
        if (!step.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, Statement?, LoopHeader>(step);

        var close = Token.EqualTo(TokenKind.RightParen)(step.Remainder);
        if (!close.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, Token<TokenKind>, LoopHeader>(close);

        return TokenListParserResult.Value(
            new LoopHeader(init, cond.Value, step.Value), input, close.Remainder);
    }

    private static TokenListParserResult<TokenKind, ImportItem[]> ParseNamedImportItems(TokenList<TokenKind> input)
    {
        var cursor = SkipNewLines(input);
        if (TryPeekKind(cursor, TokenKind.RightBrace))
            return TokenListParserResult.Value(Array.Empty<ImportItem>(), input, cursor);

        var first = ImportItemParser(cursor);
        if (!first.HasValue)
            return TokenListParserResult.CastEmpty<TokenKind, ImportItem, ImportItem[]>(first);

        var items = new List<ImportItem> { first.Value };
        cursor = first.Remainder;

        while (true)
        {
            cursor = SkipNewLines(cursor);
            if (!TryPeekKind(cursor, TokenKind.Comma))
                break;

            cursor = SkipNewLines(cursor.ConsumeToken().Remainder);
            if (TryPeekKind(cursor, TokenKind.RightBrace))
                break;

            var next = ImportItemParser(cursor);
            if (!next.HasValue)
                return TokenListParserResult.CastEmpty<TokenKind, ImportItem, ImportItem[]>(next);

            items.Add(next.Value);
            cursor = next.Remainder;
        }

        return TokenListParserResult.Value(items.ToArray(), input, cursor);
    }

    // ---- Helpers -----------------------------------------------------------------------------

    private static SyntaxNode? FindInvalidDeclaration(IEnumerable<Statement> statements, bool topLevel)
    {
        foreach (var statement in statements)
        {
            var invalid = FindInvalidInStatement(statement, topLevel);
            if (invalid is not null)
                return invalid;
        }
        return null;
    }

    private static SyntaxNode? FindInvalidInStatement(Statement statement, bool topLevel) =>
        statement switch
        {
            ImportDeclaration or ModuleImportDeclaration or ExternBlockDeclaration => topLevel ? null : statement,
            TestDeclaration test => !topLevel ? statement : FindInvalidDeclaration(test.Body, false),
            WhiteboxBlockDeclaration whitebox => !topLevel
                ? statement
                : FindInvalidInWhitebox(whitebox),
            LetStatement let => FindInvalidInType(let.Type) ?? FindInvalidInExpression(let.Initializer),
            ConstStatement c => FindInvalidInType(c.Type) ?? FindInvalidInExpression(c.Initializer),
            ExpressionStatement expr => FindInvalidInExpression(expr.Expression),
            ReturnStatement ret => FindInvalidInExpression(ret.Value),
            AssignStatement assign => FindInvalidInExpression(assign.Target) ?? FindInvalidInExpression(assign.Value),
            IfStatement ifStmt => FindInvalidInExpression(ifStmt.Condition)
                ?? FindInvalidDeclaration(ifStmt.ThenBody, false)
                ?? (ifStmt.ElseBody is { } elseBody ? FindInvalidDeclaration(elseBody, false) : null),
            LoopStatement loop => (loop.Init is { } init ? FindInvalidInStatement(init, false) : null)
                ?? FindInvalidInExpression(loop.Condition)
                ?? (loop.Step is { } step ? FindInvalidInStatement(step, false) : null)
                ?? FindInvalidDeclaration(loop.Body, false),
            CatchStatement catchStmt => FindInvalidInExpression(catchStmt.Target)
                ?? FindInvalidDeclaration(catchStmt.Body, false),
            FunctionDeclaration fn => fn.Initializers is { Count: > 0 }
                ? fn
                : FindInvalidInSignature(fn.Parameters, fn.ReturnType)
                    ?? FindInvalidDeclaration(fn.Body, false)
                    ?? FindInvalidInExpression(fn.ExpressionBody),
            _ => null,
        };

    private static SyntaxNode? FindInvalidInWhitebox(WhiteboxBlockDeclaration whitebox)
    {
        foreach (var wbTest in whitebox.Tests)
        {
            var nested = FindInvalidDeclaration(wbTest.Body, false);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private static SyntaxNode? FindInvalidInSignature(IReadOnlyList<Parameter> parameters, TypeSyntax? returnType)
    {
        foreach (var parameter in parameters)
        {
            var invalid = FindInvalidInType(parameter.Type);
            if (invalid is not null)
                return invalid;
        }
        return FindInvalidInType(returnType);
    }

    private static SyntaxNode? FindInvalidInExpressions(IReadOnlyList<Expression>? expressions)
    {
        if (expressions is null)
            return null;
        foreach (var expr in expressions)
        {
            var invalid = FindInvalidInExpression(expr);
            if (invalid is not null)
                return invalid;
        }
        return null;
    }

    private static SyntaxNode? FindInvalidInExpression(Expression? expression) =>
        expression switch
        {
            null => null,
            TryExpression e => FindInvalidInExpression(e.Operand),
            CatchExpression e => FindInvalidInExpression(e.Target) ?? FindInvalidInExpression(e.Fallback),
            UnaryExpression e => FindInvalidInExpression(e.Operand),
            BorrowExpression e => FindInvalidInExpression(e.Operand),
            DerefExpression e => FindInvalidInExpression(e.Operand),
            SharedExpression e => FindInvalidInExpression(e.Operand),
            WeakExpression e => FindInvalidInExpression(e.Operand),
            BinaryExpression e => FindInvalidInExpression(e.Left) ?? FindInvalidInExpression(e.Right),
            CallExpression e => FindInvalidInExpressions(e.Arguments),
            MemberExpression e => FindInvalidInExpression(e.Target),
            MethodCallExpression e => FindInvalidInExpression(e.Target) ?? FindInvalidInExpressions(e.Arguments),
            StructLiteral e => FindInvalidInExpressions(e.TypeArguments) ?? FindInvalidInExpressions(e.Values),
            StructTypeExpression e => FindInvalidInStruct(e),
            InterfaceTypeExpression e => FindInvalidInInterface(e),
            TypeExpression e => FindInvalidInType(e.Type),
            ArrayLiteral e => FindInvalidInExpressions(e.Elements),
            IndexExpression e => FindInvalidInExpression(e.Target) ?? FindInvalidInExpression(e.Index),
            _ => null,
        };

    private static SyntaxNode? FindInvalidInStruct(StructTypeExpression structExpr)
    {
        if (structExpr.TypeParameters is { } typeParams)
        {
            var invalidParams = FindInvalidInSignature(typeParams, null);
            if (invalidParams is not null)
                return invalidParams;
        }
        if (structExpr.Implements is { } implements)
        {
            foreach (var iface in implements)
            {
                var invalidIface = FindInvalidInExpressions(iface.TypeArguments);
                if (invalidIface is not null)
                    return invalidIface;
            }
        }
        foreach (var field in structExpr.Fields)
        {
            var invalidField = FindInvalidInType(field.Type);
            if (invalidField is not null)
                return invalidField;
        }
        return FindInvalidStructMethods(structExpr.Methods);
    }

    private static SyntaxNode? FindInvalidInInterface(InterfaceTypeExpression ifaceExpr)
    {
        if (ifaceExpr.TypeParameters is { } typeParams)
        {
            var invalidParams = FindInvalidInSignature(typeParams, null);
            if (invalidParams is not null)
                return invalidParams;
        }
        foreach (var method in ifaceExpr.Methods)
        {
            var invalid = FindInvalidInSignature(method.Parameters, method.ReturnType);
            if (invalid is not null)
                return invalid;
        }
        return null;
    }

    private static SyntaxNode? FindInvalidInType(TypeSyntax? type) =>
        type switch
        {
            null => null,
            ArrayTypeSyntax a => FindInvalidInExpression(a.Length) ?? FindInvalidInType(a.Element),
            ErrorUnionTypeSyntax e => FindInvalidInType(e.Payload),
            BorrowTypeSyntax b => FindInvalidInType(b.Target),
            RcTypeSyntax r => FindInvalidInType(r.Target),
            CallTypeSyntax c => FindInvalidInExpressions(c.Arguments),
            _ => null,
        };

    private static SyntaxNode? FindInvalidStructMethods(IReadOnlyList<MethodDeclaration> methods)
    {
        foreach (var method in methods)
        {
            if (method.Function.Initializers is { Count: > 0 } && method.Function.Name != "construct")
                return method;
            if (method.Function.Initializers is { Count: > 0 } initializers)
            {
                foreach (var init in initializers)
                {
                    var invalidInit = FindInvalidInExpression(init.Value);
                    if (invalidInit is not null)
                        return invalidInit;
                }
            }
            var invalid = FindInvalidInSignature(method.Function.Parameters, method.Function.ReturnType)
                ?? FindInvalidDeclaration(method.Function.Body, false)
                ?? FindInvalidInExpression(method.Function.ExpressionBody);
            if (invalid is not null)
                return invalid;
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
