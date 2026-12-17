using Lumen.Parser;

namespace Lumen.VM.Ir;

/// <summary>Virtual register r0, r1, ...</summary>
public readonly record struct Register(int Index);

/// <summary>Three-address instruction. Unused operands are default. Span points at the source for diagnostics.</summary>
public readonly record struct Instruction(
    Opcode Opcode,
    Register Dst,
    Register A,
    Register B,
    long Constant,
    TextSpan Span);

/// <summary>Linear IR of the implicit <c>main</c> function. RegisterNames holds the variable name, if any, per register.</summary>
public sealed record IrProgram(
    IReadOnlyList<Instruction> Instructions,
    IReadOnlyList<string?> RegisterNames)
{
    public int RegisterCount => RegisterNames.Count;
}
