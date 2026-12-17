using Lumen.Parser;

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
    IReadOnlyList<Register>? Args = null);

/// <summary>Linear IR of one function. Parameters occupy registers r0..r(ParameterCount-1).</summary>
public sealed record IrFunction(
    string Name,
    int ParameterCount,
    IReadOnlyList<Instruction> Instructions,
    IReadOnlyList<string?> RegisterNames)
{
    public int RegisterCount => RegisterNames.Count;
}

/// <summary>All functions of a program; index 0 is the implicit <c>main</c> holding the top-level statements.</summary>
public sealed record IrProgram(IReadOnlyList<IrFunction> Functions)
{
    public IrFunction Main => Functions[0];
    public IReadOnlyList<Instruction> Instructions => Main.Instructions;
    public IReadOnlyList<string?> RegisterNames => Main.RegisterNames;
    public int RegisterCount => Main.RegisterCount;
}
