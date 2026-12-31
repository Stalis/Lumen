using Lumen.Parser;
using Lumen.Parser.Syntax;

namespace Lumen.Semantics;

/// <summary>Typed high-level representation produced by <see cref="SemanticAnalyzer"/>. Names and types are resolved.</summary>
public sealed record TypedProgram(
    IReadOnlyList<TypedFunction> Functions,
    IReadOnlyList<TypedStatement> TopLevel,
    int EntryFunctionIndex = -1,
    IReadOnlyList<OwnershipDecision>? OwnershipDecisions = null,
    IReadOnlyList<TypedTest>? Tests = null,
    IReadOnlyList<ExternFunctionInfo>? ExternFunctions = null,
    IReadOnlyList<ExternTypeInfo>? ExternTypes = null,
    IReadOnlyDictionary<string, IReadOnlyList<ExternDirective>>? ExternDirectives = null);

public sealed record TypedTest(string Name, int FunctionIndex, TextSpan Span, bool IsWhitebox = false);

public sealed record TypedParameter(string Name, LumenType Type);

/// <summary>Unannotated block bodies return <see cref="LumenType.Void"/>; expression bodies infer their return type.</summary>
public sealed record TypedFunction(
    string Name,
    IReadOnlyList<TypedParameter> Parameters,
    LumenType ReturnType,
    IReadOnlyList<TypedStatement> Body,
    TextSpan Span,
    bool IsComptime = false,
    bool HasSelf = false,
    string? FilePath = null,
    bool MovesSelf = false);

public abstract record TypedStatement(TextSpan Span);

public sealed record TypedLet(string Name, TypedExpression Initializer, TextSpan Span) : TypedStatement(Span);

/// <summary>Target is a <see cref="TypedName"/> or <see cref="TypedField"/>; Operator is null for plain '='.</summary>
public sealed record TypedAssign(TypedExpression Target, BinaryOperator? Operator, TypedExpression Value, TextSpan Span)
    : TypedStatement(Span);

public sealed record TypedReturn(TypedExpression? Value, TextSpan Span) : TypedStatement(Span);

public sealed record TypedIf(
    TypedExpression Condition,
    IReadOnlyList<TypedStatement> ThenBody,
    IReadOnlyList<TypedStatement>? ElseBody,
    TextSpan Span) : TypedStatement(Span);

public sealed record TypedLoop(
    TypedStatement? Init,
    TypedExpression? Condition,
    TypedStatement? Step,
    IReadOnlyList<TypedStatement> Body,
    TextSpan Span) : TypedStatement(Span);

public sealed record TypedBreak(TextSpan Span) : TypedStatement(Span);

public sealed record TypedContinue(TextSpan Span) : TypedStatement(Span);

public sealed record TypedExpressionStatement(TypedExpression Expression, TextSpan Span) : TypedStatement(Span);

public abstract record TypedExpression(LumenType Type, TextSpan Span);

/// <summary>Int128 holds any value of any supported integer type, including u64.</summary>
public sealed record TypedInt(Int128 Value, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedFloat(double Value, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedBool(bool Value, TextSpan Span) : TypedExpression(LumenType.Bool, Span);

public sealed record TypedString(string Value, TextSpan Span) : TypedExpression(LumenType.String, Span);

public sealed record TypedName(string Name, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedUnary(TypedExpression Operand, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedBorrow(TypedExpression Operand, bool IsMutable, LumenType Type, TextSpan Span, bool IsInferred = false) : TypedExpression(Type, Span);

public sealed record TypedDeref(TypedExpression Operand, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedNewShared(TypedExpression Value, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedMakeWeak(TypedExpression Source, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedUpgradeWeak(TypedExpression WeakRef, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public enum BufferOpKind
{
    SlotInit,
    SlotDeinit,
    SlotDealloc,
    BufferCapacity,
    BufferInitAt,
    BufferTakeAt,
    BufferDeinitAt,
    BufferGet,
    BufferGetMut,
    BufferDealloc,
}

public sealed record TypedAllocSlot(LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedAllocBuffer(TypedExpression? Capacity, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedBufferOp(
    BufferOpKind Kind,
    TypedExpression Buffer,
    TypedExpression? Index,
    TypedExpression? Value,
    LumenType Type,
    TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedBinary(
    BinaryOperator Operator,
    TypedExpression Left,
    TypedExpression Right,
    LumenType Type,
    TextSpan Span) : TypedExpression(Type, Span);

/// <summary>FunctionIndex is the position in <see cref="TypedProgram.Functions"/>.</summary>
/// <summary>
/// With HasSelf the first argument is the receiver, passed by reference; all other struct arguments are copies.
/// </summary>
public sealed record TypedCall(
    int FunctionIndex,
    IReadOnlyList<TypedExpression> Arguments,
    LumenType Type,
    TextSpan Span,
    bool HasSelf = false,
    bool MovesSelf = false) : TypedExpression(Type, Span);

public sealed record TypedExternCall(
    int ExternIndex,
    IReadOnlyList<TypedExpression> Arguments,
    LumenType Type,
    TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedInterfaceConvert(TypedExpression Value, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedInterfaceCall(TypedExpression Receiver, string Method, IReadOnlyList<TypedExpression> Arguments, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedField(TypedExpression Target, int Index, LumenType Type, TextSpan Span)
    : TypedExpression(Type, Span);

/// <summary>Values are in field declaration order.</summary>
public sealed record TypedStructLiteral(IReadOnlyList<TypedExpression> Values, LumenType Type, TextSpan Span)
    : TypedExpression(Type, Span);

public sealed record TypedArrayLiteral(IReadOnlyList<TypedExpression> Elements, LumenType Type, TextSpan Span)
    : TypedExpression(Type, Span);

public sealed record TypedIndex(TypedExpression Target, TypedExpression Index, LumenType Type, TextSpan Span)
    : TypedExpression(Type, Span);

public sealed record TypedSqrt(TypedExpression Argument, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedPrint(TypedExpression Argument, TextSpan Span) : TypedExpression(LumenType.Void, Span);

public enum TestCheckKind
{
    IsTrue = 0,
    IsFalse = 1,
    Equal = 2,
    NotEqual = 3,
    Approx = 4,
}

public enum TestErrorCheckKind
{
    AnyError = 0,
    ExactError = 1,
    NotError = 2,
    NoError = 3,
}

public sealed record TypedTestCheck(
    TestCheckKind Kind,
    bool Fatal,
    TypedExpression Left,
    TypedExpression? Right,
    TypedExpression? Tolerance,
    TypedExpression? Message,
    TextSpan Span) : TypedExpression(LumenType.Void, Span);

public sealed record TypedTestErrorCheck(
    TestErrorCheckKind Kind,
    bool Fatal,
    TypedExpression Target,
    IReadOnlyList<string> ExpectedErrors,
    TypedExpression? Message,
    TextSpan Span) : TypedExpression(LumenType.Void, Span);

public sealed record TypedErrorValue(TypedExpression Message, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedErrorTag(string FullName, string TagName, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedWrapOk(TypedExpression? Value, LumenType Type, TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedTry(TypedExpression Operand, LumenType ReturnUnionType, LumenType Type, TextSpan Span)
    : TypedExpression(Type, Span);

public sealed record TypedCatch(TypedExpression Target, TypedExpression Fallback, LumenType Type, TextSpan Span)
    : TypedExpression(Type, Span);

public sealed record TypedCatchStatement(
    TypedExpression Target,
    string? ErrorName,
    IReadOnlyList<TypedStatement> Body,
    TextSpan Span) : TypedStatement(Span);

public sealed record TypedLoadType(LumenType Value, TextSpan Span) : TypedExpression(LumenType.MetaType, Span);

public sealed record TypedMakeType(
    int TypeExprId,
    IReadOnlyList<string> CapturedNames,
    IReadOnlyList<TypedExpression> CapturedValues,
    TextSpan Span) : TypedExpression(LumenType.MetaType, Span);

public sealed record TypedTypeQuery(
    TypedExpression Target,
    string Member,
    IReadOnlyList<TypedExpression> Arguments,
    LumenType Type,
    TextSpan Span) : TypedExpression(Type, Span);

public sealed record TypedError(TextSpan Span) : TypedExpression(LumenType.Error, Span);
