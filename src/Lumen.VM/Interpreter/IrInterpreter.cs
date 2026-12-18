using System.Globalization;
using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Ir;

namespace Lumen.VM.Interpreter;

public sealed record InterpretResult(IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

/// <summary>Reference interpreter for the linear IR. Integers trap on overflow at their type width (provisional).</summary>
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
            Execute(program, program.Main, [], output, 0, []);
            return new InterpretResult([]);
        }
        catch (RuntimeFailure failure)
        {
            return new InterpretResult([failure.Diagnostic]);
        }
    }

    // Struct values live in 'arena'; a struct register holds an index into it. Entries are never freed: this is a
    // simplification of the reference interpreter, not a statement about Lumen's memory model.
    private static long Execute(
        IrProgram program, IrFunction function, long[] args, TextWriter output, int depth, List<long[]> arena)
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
                    case Opcode.Neg:
                    case Opcode.Add:
                    case Opcode.Sub:
                    case Opcode.Mul:
                    case Opcode.Div:
                        registers[i.Dst.Index] = Arithmetic(i, registers, function.RegisterTypes[i.Dst.Index]);
                        break;
                    case Opcode.Sqrt:
                        registers[i.Dst.Index] = Values.FromDouble(
                            Math.Sqrt(Values.ToDouble(registers[i.A.Index])), function.RegisterTypes[i.Dst.Index]);
                        break;
                    case Opcode.Print:
                        output.Write(Values.Format(registers[i.A.Index], function.RegisterTypes[i.A.Index]));
                        output.Write('\n');
                        break;
                    case Opcode.Call:
                        if (depth + 1 >= MaxCallDepth)
                            throw Fail(CallDepthExceeded, "Maximum call depth exceeded.", i.Span);
                        var callArgs = (i.Args ?? []).Select(a => registers[a.Index]).ToArray();
                        registers[i.Dst.Index] =
                            Execute(program, program.Functions[(int)i.Constant], callArgs, output, depth + 1, arena);
                        break;
                    case Opcode.NewStruct:
                        arena.Add(new long[i.Constant]);
                        registers[i.Dst.Index] = arena.Count - 1;
                        break;
                    case Opcode.LoadField: registers[i.Dst.Index] = arena[(int)registers[i.A.Index]][i.Constant]; break;
                    case Opcode.StoreField: arena[(int)registers[i.A.Index]][i.Constant] = registers[i.B.Index]; break;
                    case Opcode.CopyStruct:
                        arena.Add((long[])arena[(int)registers[i.A.Index]].Clone());
                        registers[i.Dst.Index] = arena.Count - 1;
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

    private static long Arithmetic(Instruction i, long[] registers, LumenType type)
    {
        if (type.IsFloat)
        {
            var a = Values.ToDouble(registers[i.A.Index]);
            var b = i.Opcode == Opcode.Neg ? 0 : Values.ToDouble(registers[i.B.Index]);
            return Values.FromDouble(
                i.Opcode switch
                {
                    Opcode.Neg => -a,
                    Opcode.Add => a + b,
                    Opcode.Sub => a - b,
                    Opcode.Mul => a * b,
                    _ => a / b, // IEEE 754: division by zero yields infinity or NaN
                },
                type);
        }

        // Int128 holds every intermediate result of 64-bit operands; range-check against the type's width.
        var x = Values.ToInteger(registers[i.A.Index], type);
        var y = i.Opcode == Opcode.Neg ? 0 : Values.ToInteger(registers[i.B.Index], type);
        if (i.Opcode == Opcode.Div && y == 0)
            throw new DivideByZeroException();

        var result = i.Opcode switch
        {
            Opcode.Neg => -x,
            Opcode.Add => x + y,
            Opcode.Sub => x - y,
            Opcode.Mul => x * y,
            _ => x / y,
        };

        if (result < type.MinValue || result > type.MaxValue)
            throw new OverflowException();
        return Values.FromInteger(result, type);
    }

    private static RuntimeFailure Fail(string code, string message, TextSpan span) =>
        new(new Diagnostic(code, message, DiagnosticSeverity.Error, span));
}
