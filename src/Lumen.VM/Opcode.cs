namespace Lumen.VM;

public enum Opcode
{
    /// <summary>Dst = Constant</summary>
    LoadConst,

    /// <summary>Dst = A</summary>
    Copy,

    /// <summary>Dst = -A</summary>
    Neg,

    /// <summary>Dst = A + B</summary>
    Add,

    /// <summary>Dst = A - B</summary>
    Sub,

    /// <summary>Dst = A * B</summary>
    Mul,

    /// <summary>Dst = A / B (truncating)</summary>
    Div,

    /// <summary>Writes A and a newline to the output (built-in <c>print</c>).</summary>
    Print,

    /// <summary>Dst = Functions[Constant](Args...)</summary>
    Call,

    /// <summary>Returns A to the caller.</summary>
    Ret,

    /// <summary>Returns from a function without a value.</summary>
    RetVoid,
}
