using System.Globalization;
using Lumen.Parser;
using Lumen.VM.Ir;

namespace Lumen.VM.Interpreter;

public sealed record InterpretResult(IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

/// <summary>Reference interpreter for the linear IR. Integers are checked 64-bit (provisional).</summary>
public static class IrInterpreter
{
    public const string Overflow = "LUM2001";
    public const string DivisionByZero = "LUM2002";

    public static InterpretResult Run(IrProgram program, TextWriter output)
    {
        var registers = new long[program.RegisterCount];

        foreach (var i in program.Instructions)
        {
            try
            {
                switch (i.Opcode)
                {
                    case Opcode.LoadConst: registers[i.Dst.Index] = i.Constant; break;
                    case Opcode.Copy: registers[i.Dst.Index] = registers[i.A.Index]; break;
                    case Opcode.Neg: registers[i.Dst.Index] = checked(-registers[i.A.Index]); break;
                    case Opcode.Add: registers[i.Dst.Index] = checked(registers[i.A.Index] + registers[i.B.Index]); break;
                    case Opcode.Sub: registers[i.Dst.Index] = checked(registers[i.A.Index] - registers[i.B.Index]); break;
                    case Opcode.Mul: registers[i.Dst.Index] = checked(registers[i.A.Index] * registers[i.B.Index]); break;
                    case Opcode.Div: registers[i.Dst.Index] = checked(registers[i.A.Index] / registers[i.B.Index]); break;
                    case Opcode.Print:
                        output.Write(registers[i.A.Index].ToString(CultureInfo.InvariantCulture));
                        output.Write('\n');
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown opcode {i.Opcode}.");
                }
            }
            catch (DivideByZeroException)
            {
                return Fail(DivisionByZero, "Division by zero.", i.Span);
            }
            catch (OverflowException)
            {
                return Fail(Overflow, "Integer overflow.", i.Span);
            }
        }

        return new InterpretResult([]);
    }

    private static InterpretResult Fail(string code, string message, TextSpan span) =>
        new([new Diagnostic(code, message, DiagnosticSeverity.Error, span)]);
}
