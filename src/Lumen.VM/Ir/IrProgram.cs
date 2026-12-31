using Lumen.Parser;
using Lumen.Semantics;

namespace Lumen.VM.Ir;

/// <summary>Virtual register r0, r1, ...</summary>
public readonly record struct Register(int Index);

/// <summary>
/// Three-address instruction. Unused operands are default. Span points at the source for diagnostics.
/// <c>Call</c> uses Constant as the function index and Args as the argument registers.
/// </summary>
public readonly record struct Instruction(
    Opcode Opcode,
    Register Dst,
    Register A,
    Register B,
    long Constant,
    TextSpan Span,
    IReadOnlyList<Register>? Args = null,
    string? Method = null,
    IReadOnlyList<string>? CapturedNames = null,
    string? Comment = null);

/// <summary>
/// Linear IR of one function. Parameters occupy registers r0..r(ParameterCount-1). Each register has a fixed type;
/// instructions operate according to the type of their destination (or first operand for Print).
/// Integers are stored sign- or zero-extended in a long (u64 reinterpreted); floats as the bits of a double.
/// </summary>
public sealed record IrFunction(
    string Name,
    int ParameterCount,
    IReadOnlyList<Instruction> Instructions,
    IReadOnlyList<string?> RegisterNames,
    IReadOnlyList<LumenType> RegisterTypes,
    bool IsComptime = false,
    string? HeaderComment = null,
    string? FilePath = null,
    bool HasBorrowedSelf = false)
{
    public int RegisterCount => RegisterNames.Count;
}

public sealed record IrTest(string Name, int FunctionIndex, TextSpan Span, bool IsWhitebox = false);

/// <summary>All functions of a program; index 0 is the implicit <c>main</c> holding the top-level statements.</summary>
public sealed record IrProgram(
    IReadOnlyList<IrFunction> Functions,
    IReadOnlyList<string>? StringConstants = null,
    IReadOnlyList<LumenType>? TypeConstants = null,
    IReadOnlyDictionary<LumenType, int>? Destructors = null,
    bool EntryReturnsErrorUnion = false,
    IReadOnlyList<IrTest>? Tests = null,
    IReadOnlyDictionary<int, int>? FunctionIndexMap = null,
    IReadOnlyList<ExternFunctionInfo>? ExternFunctions = null,
    IReadOnlyList<ExternTypeInfo>? ExternTypes = null,
    IReadOnlyDictionary<string, IReadOnlyList<ExternDirective>>? ExternDirectives = null)
{
    public IReadOnlyList<string> Strings => StringConstants ?? [];
    public IReadOnlyList<LumenType> Types => TypeConstants ?? [];
    public IReadOnlyList<IrTest> TestEntries => Tests ?? [];
    public IrFunction Main => Functions[0];
}
