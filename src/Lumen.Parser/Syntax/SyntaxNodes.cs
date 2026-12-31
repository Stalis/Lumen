namespace Lumen.Parser.Syntax;

public abstract record SyntaxNode(TextSpan Span);

public sealed record ProgramSyntax(IReadOnlyList<Statement> Statements, TextSpan Span) : SyntaxNode(Span);

// Type annotations
public abstract record TypeSyntax(TextSpan Span) : SyntaxNode(Span);

public sealed record NamedTypeSyntax(string Name, TextSpan Span) : TypeSyntax(Span);

/// <summary>Fixed-size array type: '[Length]Element', where Length is a literal or compile-time name.</summary>
public sealed record ArrayTypeSyntax(Expression Length, TypeSyntax Element, TextSpan Span) : TypeSyntax(Span);

/// <summary>Error union type: '!Payload' (including '!void') or 'ErrorSet!Payload'.</summary>
public sealed record ErrorUnionTypeSyntax(TypeSyntax Payload, TextSpan Span, string? ErrorSetName = null) : TypeSyntax(Span);

/// <summary>Borrow type: '&Target' or '&mut Target'.</summary>
public sealed record BorrowTypeSyntax(TypeSyntax Target, bool IsMutable, TextSpan Span) : TypeSyntax(Span);

/// <summary>Shared or weak reference-counted type: 'shared Target' or 'weak Target'.</summary>
public sealed record RcTypeSyntax(TypeSyntax Target, bool IsWeak, TextSpan Span) : TypeSyntax(Span);

/// <summary>Type produced by calling a compile-time function, e.g. 'Span(i32, 4)'.</summary>
public sealed record CallTypeSyntax(string Callee, IReadOnlyList<Expression> Arguments, TextSpan Span) : TypeSyntax(Span);

// Statements
public abstract record Statement(TextSpan Span) : SyntaxNode(Span);

public sealed record LetStatement(string Name, Expression Initializer, TextSpan Span, TypeSyntax? Type = null) : Statement(Span);

public sealed record ConstStatement(string Name, Expression Initializer, TextSpan Span, TypeSyntax? Type = null, bool IsPublic = false) : Statement(Span);

public sealed record ExpressionStatement(Expression Expression, TextSpan Span) : Statement(Span);

public sealed record ImportDeclaration(string Module, string Name, TextSpan Span) : Statement(Span);

public sealed record ImportItem(string Name, string? Alias, TextSpan Span) : SyntaxNode(Span);

/// <summary>JS-style module import: 'import { a, b as c } from "./mod"' or 'import Mod from "./mod"' (optionally 'pub import' for barrel re-export).</summary>
public sealed record ModuleImportDeclaration(
    string Path,
    IReadOnlyList<ImportItem>? NamedItems,
    string? NamespaceAlias,
    bool IsPublic,
    TextSpan Span) : Statement(Span);

public sealed record ExternDirectiveSyntax(string Key, string Value, TextSpan Span) : SyntaxNode(Span);

public sealed record ExternTypeDeclaration(
    string Name,
    string? NativeName,
    bool IsOwned,
    bool IsPublic,
    TextSpan Span) : SyntaxNode(Span);

public sealed record ExternFunctionDeclaration(
    string Name,
    IReadOnlyList<Parameter> Parameters,
    TypeSyntax? ReturnType,
    string? NativeBinding,
    bool IsPublic,
    TextSpan Span) : SyntaxNode(Span);

/// <summary>External ABI interop block: <c>extern "C" { ... }</c>, <c>extern "C++" { ... }</c>, or custom providers.</summary>
public sealed record ExternBlockDeclaration(
    string Abi,
    IReadOnlyList<ExternDirectiveSyntax> Directives,
    IReadOnlyList<ExternTypeDeclaration> Types,
    IReadOnlyList<ExternFunctionDeclaration> Functions,
    TextSpan Span) : Statement(Span);

// Expressions
public abstract record Expression(TextSpan Span) : SyntaxNode(Span);

/// <summary>Literal text is kept as written; its numeric type is decided later.</summary>
public sealed record IntegerLiteral(string Text, TextSpan Span) : Expression(Span);

/// <summary>Literal text is kept as written (digits '.' digits); its float type is decided later.</summary>
public sealed record FloatLiteral(string Text, TextSpan Span) : Expression(Span);

public sealed record BoolLiteral(bool Value, TextSpan Span) : Expression(Span);

/// <summary>Raw quoted literal text as written in source.</summary>
public sealed record StringLiteral(string Text, TextSpan Span) : Expression(Span);

public sealed record NameExpression(string Name, TextSpan Span) : Expression(Span);

public enum UnaryOperator { Negate }

public sealed record TryExpression(Expression Operand, TextSpan Span) : Expression(Span);

public sealed record CatchExpression(Expression Target, Expression Fallback, TextSpan Span) : Expression(Span);

public sealed record CatchStatement(
    Expression Target,
    string? ErrorName,
    IReadOnlyList<Statement> Body,
    TextSpan Span) : Statement(Span);

public sealed record UnaryExpression(UnaryOperator Operator, Expression Operand, TextSpan Span) : Expression(Span);

public sealed record BorrowExpression(Expression Operand, bool IsMutable, TextSpan Span) : Expression(Span);

public sealed record DerefExpression(Expression Operand, TextSpan Span) : Expression(Span);

public sealed record SharedExpression(Expression Operand, TextSpan Span) : Expression(Span);

public sealed record WeakExpression(Expression Operand, TextSpan Span) : Expression(Span);

public enum BinaryOperator
{
    Add,
    Subtract,
    Multiply,
    Divide,
    Equal,
    NotEqual,
    Less,
    LessEqual,
    Greater,
    GreaterEqual,
}

public sealed record BinaryExpression(BinaryOperator Operator, Expression Left, Expression Right, TextSpan Span)
    : Expression(Span);

public sealed record CallExpression(string Callee, IReadOnlyList<Expression> Arguments, TextSpan Span)
    : Expression(Span);

public sealed record Parameter(string Name, TypeSyntax Type, TextSpan Span, bool IsMove = false, bool IsComptime = false) : SyntaxNode(Span);

public sealed record FunctionDeclaration(
    string Name,
    IReadOnlyList<Parameter> Parameters,
    TypeSyntax? ReturnType,
    IReadOnlyList<Statement> Body,
    TextSpan Span,
    Expression? ExpressionBody = null,
    IReadOnlyList<FieldInitializer>? Initializers = null,
    bool IsComptime = false,
    bool IsPublic = false) : Statement(Span);

/// <summary>Top-level unit test block: 'test "name" { ... }'. Allowed only in '*.test.lumen' files.</summary>
public sealed record TestDeclaration(
    string Name,
    IReadOnlyList<Statement> Body,
    TextSpan Span) : Statement(Span);

/// <summary>Top-level 'whitebox { test "..." { ... } }' block granting access to companion module private symbols.</summary>
public sealed record WhiteboxBlockDeclaration(
    IReadOnlyList<TestDeclaration> Tests,
    TextSpan Span) : Statement(Span);

public sealed record FieldInitializer(string Name, Expression Value, TextSpan Span) : SyntaxNode(Span);

public sealed record ReturnStatement(Expression? Value, TextSpan Span) : Statement(Span);

public sealed record IfStatement(
    Expression Condition,
    IReadOnlyList<Statement> ThenBody,
    IReadOnlyList<Statement>? ElseBody,
    TextSpan Span) : Statement(Span);

/// <summary>Unified loop backing both 'for' (condition, 3-clause, infinite) and 'while'.</summary>
public sealed record LoopStatement(
    Expression? Condition,
    IReadOnlyList<Statement> Body,
    TextSpan Span,
    Statement? Init = null,
    Statement? Step = null) : Statement(Span);

public sealed record BreakStatement(TextSpan Span) : Statement(Span);

public sealed record ContinueStatement(TextSpan Span) : Statement(Span);

public sealed record FieldDeclaration(string Name, TypeSyntax Type, TextSpan Span) : SyntaxNode(Span);

public sealed record MethodDeclaration(bool IsStatic, FunctionDeclaration Function, TextSpan Span, bool IsPublic = false, bool IsConst = false, bool MovesSelf = false) : SyntaxNode(Span);

public sealed record InterfaceMethodSignature(
    string Name, IReadOnlyList<Parameter> Parameters, TypeSyntax? ReturnType,
    bool IsPublic, bool IsConst, TextSpan Span) : SyntaxNode(Span);

public sealed record InterfaceReference(
    string Name,
    TextSpan Span,
    IReadOnlyList<Expression>? TypeArguments = null) : SyntaxNode(Span);

/// <summary>Plain or compound assignment; Operator is null for '='.</summary>
public sealed record AssignStatement(Expression Target, BinaryOperator? Operator, Expression Value, TextSpan Span)
    : Statement(Span);

public sealed record MemberExpression(Expression Target, string Member, TextSpan Span) : Expression(Span);

public sealed record MethodCallExpression(
    Expression Target,
    string Method,
    IReadOnlyList<Expression> Arguments,
    TextSpan Span) : Expression(Span);

/// <summary>Positional struct literal: values in field declaration order.</summary>
public sealed record StructLiteral(
    string TypeName,
    IReadOnlyList<Expression> Values,
    TextSpan Span,
    IReadOnlyList<Expression>? TypeArguments = null) : Expression(Span);

public sealed record StructTypeExpression(
    IReadOnlyList<FieldDeclaration> Fields,
    IReadOnlyList<MethodDeclaration> Methods,
    TextSpan Span,
    IReadOnlyList<InterfaceReference>? Implements = null,
    IReadOnlyList<Parameter>? TypeParameters = null) : Expression(Span);

public sealed record InterfaceTypeExpression(
    IReadOnlyList<InterfaceMethodSignature> Methods,
    TextSpan Span,
    IReadOnlyList<Parameter>? TypeParameters = null) : Expression(Span);

public sealed record ErrorTagDeclaration(string Name, TextSpan Span) : SyntaxNode(Span);

public sealed record ErrorSetTypeExpression(
    IReadOnlyList<ErrorTagDeclaration> Tags,
    TextSpan Span) : Expression(Span);

public sealed record ErrorTagExpression(string Name, TextSpan Span) : Expression(Span);

public sealed record TypeExpression(TypeSyntax Type, TextSpan Span) : Expression(Span);

public sealed record ArrayLiteral(IReadOnlyList<Expression> Elements, TextSpan Span) : Expression(Span);

public sealed record IndexExpression(Expression Target, Expression Index, TextSpan Span) : Expression(Span);
