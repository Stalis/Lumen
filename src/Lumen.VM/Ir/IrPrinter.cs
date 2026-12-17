using System.Globalization;
using System.Text;

namespace Lumen.VM.Ir;

/// <summary>Deterministic text dump of the IR.</summary>
public static class IrPrinter
{
    public static string Print(IrProgram program)
    {
        var sb = new StringBuilder();
        foreach (var function in program.Functions)
            Print(sb, function, program);
        return sb.ToString();
    }

    private static void Print(StringBuilder sb, IrFunction function, IrProgram program)
    {
        sb.Append(function.Name).Append(" (registers: ").Append(function.RegisterCount).Append("):\n");
        foreach (var i in function.Instructions)
        {
            sb.Append("  ").Append(Format(i, program));
            if (i.Opcode == Opcode.Copy && function.RegisterNames[i.Dst.Index] is { } name)
                sb.Append("  ; ").Append(name);
            sb.Append('\n');
        }
    }

    private static string Format(Instruction i, IrProgram program) => i.Opcode switch
    {
        Opcode.LoadConst => $"r{i.Dst.Index} = const {i.Constant.ToString(CultureInfo.InvariantCulture)}",
        Opcode.Copy => $"r{i.Dst.Index} = copy r{i.A.Index}",
        Opcode.Neg => $"r{i.Dst.Index} = neg r{i.A.Index}",
        Opcode.Add => $"r{i.Dst.Index} = add r{i.A.Index}, r{i.B.Index}",
        Opcode.Sub => $"r{i.Dst.Index} = sub r{i.A.Index}, r{i.B.Index}",
        Opcode.Mul => $"r{i.Dst.Index} = mul r{i.A.Index}, r{i.B.Index}",
        Opcode.Div => $"r{i.Dst.Index} = div r{i.A.Index}, r{i.B.Index}",
        Opcode.Print => $"print r{i.A.Index}",
        Opcode.Call =>
            $"r{i.Dst.Index} = call {program.Functions[(int)i.Constant].Name}({string.Join(", ", (i.Args ?? []).Select(a => $"r{a.Index}"))})",
        Opcode.Ret => $"ret r{i.A.Index}",
        Opcode.RetVoid => "ret",
        _ => throw new ArgumentOutOfRangeException(nameof(i), i.Opcode, null),
    };
}
