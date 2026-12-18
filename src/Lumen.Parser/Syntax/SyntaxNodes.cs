namespace Lumen.Parser.Syntax;

public abstract record SyntaxNode(TextSpan Span);

public sealed record ProgramSyntax(IReadOnlyList<Statement> Statements, TextSpan Span) : SyntaxNode(Span);

// Statements
public abstract record Statement(TextSpan Span) : SyntaxNode(Span);

public sealed record LetStatement(string Name, Expression Initializer, TextSpan Span, string? Type = null) : Statement(Span);

public sealed record ExpressionStatement(Expression Expression, TextSpan Span) : Statement(Span);

// Expressions
public abstract record Expression(TextSpan Span) : SyntaxNode(Span);

/// <summary>Literal text is kept as written; its numeric type is decided later.</summary>
public sealed record IntegerLiteral(string Text, TextSpan Span) : Expression(Span);

/// <summary>Literal text is kept as written (digits '.' digits); its float type is decided later.</summary>
public sealed record FloatLiteral(string Text, TextSpan Span) : Expression(Span);

public sealed record NameExpression(string Name, TextSpan Span) : Expression(Span);

public enum UnaryOperator { Negate }

public sealed record UnaryExpression(UnaryOperator Operator, Expression Operand, TextSpan Span) : Expression(Span);

public enum BinaryOperator { Add, Subtract, Multiply, Divide }

public sealed record BinaryExpression(BinaryOperator Operator, Expression Left, Expression Right, TextSpan Span)
    : Expression(Span);

public sealed record CallExpression(string Callee, IReadOnlyList<Expression> Arguments, TextSpan Span)
    : Expression(Span);

public sealed record Parameter(string Name, string Type, TextSpan Span) : SyntaxNode(Span);

public sealed record FunctionDeclaration(
    string Name,
    IReadOnlyList<Parameter> Parameters,
    string? ReturnType,
    IReadOnlyList<Statement> Body,
    TextSpan Span) : Statement(Span);

public sealed record ReturnStatement(Expression? Value, TextSpan Span) : Statement(Span);
