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
    public const string CallDepthExceeded = "LUM2003";

    private const int MaxCallDepth = 1000;

    private sealed class RuntimeFailure(Diagnostic diagnostic) : Exception(diagnostic.Message)
    {
        public Diagnostic Diagnostic { get; } = diagnostic;
    }

    public static InterpretResult Run(IrProgram program, TextWriter output)
    {
        try
        {
            Execute(program, program.Main, [], output, 0);
            return new InterpretResult([]);
        }
        catch (RuntimeFailure failure)
        {
            return new InterpretResult([failure.Diagnostic]);
        }
    }

    private static long Execute(IrProgram program, IrFunction function, long[] args, TextWriter output, int depth)
    {
        var registers = new long[function.RegisterCount];
        args.CopyTo(registers, 0);

        foreach (var i in function.Instructions)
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
                    case Opcode.Call:
                        if (depth + 1 >= MaxCallDepth)
                            throw Fail(CallDepthExceeded, "Maximum call depth exceeded.", i.Span);
                        var callArgs = (i.Args ?? []).Select(a => registers[a.Index]).ToArray();
                        registers[i.Dst.Index] =
                            Execute(program, program.Functions[(int)i.Constant], callArgs, output, depth + 1);
                        break;
                    case Opcode.Ret: return registers[i.A.Index];
                    case Opcode.RetVoid: return 0;
                    default:
                        throw new InvalidOperationException($"Unknown opcode {i.Opcode}.");
                }
            }
            catch (DivideByZeroException)
            {
                throw Fail(DivisionByZero, "Division by zero.", i.Span);
            }
            catch (OverflowException)
            {
                throw Fail(Overflow, "Integer overflow.", i.Span);
            }
        }

        return 0;
    }

    private static RuntimeFailure Fail(string code, string message, TextSpan span) =>
        new(new Diagnostic(code, message, DiagnosticSeverity.Error, span));
}
