using System.Globalization;
using System.Text;

namespace Lumen.VM.Ir;

/// <summary>Deterministic text dump of the IR.</summary>
public static class IrPrinter
{
    public static string Print(IrProgram program)
    {
        var sb = new StringBuilder();
        sb.Append("main (registers: ").Append(program.RegisterCount).Append("):\n");
        foreach (var i in program.Instructions)
        {
            sb.Append("  ").Append(Format(i));
            if (i.Opcode == Opcode.Copy && program.RegisterNames[i.Dst.Index] is { } name)
                sb.Append("  ; ").Append(name);
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static string Format(Instruction i) => i.Opcode switch
    {
        Opcode.LoadConst => $"r{i.Dst.Index} = const {i.Constant.ToString(CultureInfo.InvariantCulture)}",
        Opcode.Copy => $"r{i.Dst.Index} = copy r{i.A.Index}",
        Opcode.Neg => $"r{i.Dst.Index} = neg r{i.A.Index}",
        Opcode.Add => $"r{i.Dst.Index} = add r{i.A.Index}, r{i.B.Index}",
        Opcode.Sub => $"r{i.Dst.Index} = sub r{i.A.Index}, r{i.B.Index}",
        Opcode.Mul => $"r{i.Dst.Index} = mul r{i.A.Index}, r{i.B.Index}",
        Opcode.Div => $"r{i.Dst.Index} = div r{i.A.Index}, r{i.B.Index}",
        Opcode.Print => $"print r{i.A.Index}",
        _ => throw new ArgumentOutOfRangeException(nameof(i), i.Opcode, null),
    };
}
