using Lumen.Parser;
using Lumen.Parser.Syntax;

namespace Lumen.Semantics;

/// <summary>Typed high-level representation produced by <see cref="SemanticAnalyzer"/>. Names and types are resolved.</summary>
public sealed record TypedProgram(IReadOnlyList<TypedFunction> Functions, IReadOnlyList<TypedStatement> TopLevel);

public sealed record TypedParameter(string Name, LumenType Type);

/// <summary>ReturnType is <see cref="LumenType.Void"/> for functions without a return type.</summary>
public sealed record TypedFunction(
    string Name,
    IReadOnlyList<TypedParameter> Parameters,
    LumenType ReturnType,
    IReadOnlyList<TypedStatement> Body,
    TextSpan Span);

public abstract record TypedStatement(TextSpan Span);

public sealed record TypedLet(string Name, TypedExpression Initializer, TextSpan Span) : TypedStatement(Span);

public sealed record TypedReturn(TypedExpression? Value, TextSpan Span) : TypedStatement(Span);

public sealed record TypedExpressionStatement(TypedExpression Expression, TextSpan Span) : TypedStatement(Span);

public abstract record TypedExpression(LumenType Type, TextSpan Span);

/// <summary>Int128 holds any value of any supported integer type, including u64.</summary>
public sealed record TypedInt(Int128 Value, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedFloat(double Value, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedName(string Name, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedUnary(TypedExpression Operand, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedBinary(
    BinaryOperator Operator,
    TypedExpression Left,
    TypedExpression Right,
    LumenType Type,
    TextSpan Span) : TypedExpression(Type, Span);

/// <summary>FunctionIndex is the position in <see cref="TypedProgram.Functions"/>.</summary>
public sealed record TypedCall(int FunctionIndex, IReadOnlyList<TypedExpression> Arguments, LumenType Type, TextSpan Span)
    : TypedExpression(Type, Span);

public sealed record TypedPrint(TypedExpression Argument, TextSpan Span) : TypedExpression(LumenType.Void, Span);

public sealed record TypedError(TextSpan Span) : TypedExpression(LumenType.Error, Span);
