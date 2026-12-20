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
    public const string IndexOutOfBounds = "LUM2004";

    private const int MaxCallDepth = 1000;

    private sealed class RuntimeFailure(Diagnostic diagnostic) : Exception(diagnostic.Message)
    {
        public Diagnostic Diagnostic { get; } = diagnostic;
    }

    private sealed record InterfaceValue(LumenType Type, long Value);

    private sealed record ErrorUnionValue(bool IsError, long Value, LumenType PayloadType);

    private sealed class Runtime(IrProgram program, TextWriter output)
    {
        public IrProgram Program { get; } = program;
        public TextWriter Output { get; } = output;
        public List<long[]> Arena { get; } = [];
        public List<InterfaceValue> Interfaces { get; } = [];
        public List<ErrorUnionValue> ErrorUnions { get; } = [];
    }

    public static InterpretResult Run(IrProgram program, TextWriter output)
    {
        try
        {
            Execute(new Runtime(program, output), program.Main, [], 0);
            return new InterpretResult([]);
        }
        catch (RuntimeFailure failure)
        {
            return new InterpretResult([failure.Diagnostic]);
        }
    }

    // Struct values live in 'Arena'; a struct register holds an index into it. Entries are never freed: this is a
    // simplification of the reference interpreter, not a statement about Lumen's memory model.
    private static long Execute(Runtime runtime, IrFunction function, long[] args, int depth)
    {
        var registers = new long[function.RegisterCount];
        args.CopyTo(registers, 0);

        for (var pc = 0; pc < function.Instructions.Count; pc++)
        {
            var i = function.Instructions[pc];
            try
            {
                switch (i.Opcode)
                {
                    case Opcode.Ret: return registers[i.A.Index];
                    case Opcode.RetVoid: return 0;
                    case Opcode.Jump:
                        pc = (int)i.Constant - 1;
                        break;
                    case Opcode.JumpIfFalse:
                        if (registers[i.A.Index] == 0)
                            pc = (int)i.Constant - 1;
                        break;
                    case Opcode.Call:
                        if (depth + 1 >= MaxCallDepth)
                            throw Fail(CallDepthExceeded, "Maximum call depth exceeded.", i.Span);
                        registers[i.Dst.Index] = ExecuteCall(runtime, i, registers, depth + 1);
                        break;
                    case Opcode.CallInterface:
                        if (depth + 1 >= MaxCallDepth)
                            throw Fail(CallDepthExceeded, "Maximum call depth exceeded.", i.Span);
                        registers[i.Dst.Index] = ExecuteInterfaceCall(runtime, i, registers, depth + 1);
                        break;
                    default:
                        ExecuteSimple(runtime, function, i, registers);
                        break;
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

    private static long ExecuteCall(Runtime runtime, Instruction i, long[] registers, int nextDepth)
    {
        var callArgs = (i.Args ?? []).Select(a => registers[a.Index]).ToArray();
        return Execute(runtime, runtime.Program.Functions[(int)i.Constant], callArgs, nextDepth);
    }

    private static long ExecuteInterfaceCall(Runtime runtime, Instruction i, long[] registers, int nextDepth)
    {
        var boxed = runtime.Interfaces[(int)registers[i.A.Index]];
        var method = boxed.Type.Struct!.Methods[i.Method!];
        var interfaceArgs = new long[(i.Args?.Count ?? 0) + 1];
        interfaceArgs[0] = boxed.Value;
        for (var j = 1; j < interfaceArgs.Length; j++)
            interfaceArgs[j] = registers[i.Args![j - 1].Index];
        return Execute(runtime, runtime.Program.Functions[method.FunctionIndex + 1], interfaceArgs, nextDepth);
    }

    private static void ExecuteSimple(Runtime runtime, IrFunction function, Instruction i, long[] registers)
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
            case Opcode.Eq:
            case Opcode.Ne:
            case Opcode.Lt:
            case Opcode.Le:
            case Opcode.Gt:
            case Opcode.Ge:
                registers[i.Dst.Index] = Compare(i, registers, function.RegisterTypes[i.A.Index], runtime.Program.Strings);
                break;
            case Opcode.Sqrt:
                registers[i.Dst.Index] = Values.FromDouble(
                    Math.Sqrt(Values.ToDouble(registers[i.A.Index])), function.RegisterTypes[i.Dst.Index]);
                break;
            case Opcode.Print:
            {
                var valueType = function.RegisterTypes[i.A.Index];
                string text;
                if (valueType.IsErrorUnion)
                {
                    var eu = runtime.ErrorUnions[(int)registers[i.A.Index]];
                    text = eu.IsError
                        ? $"error({runtime.Program.Strings[(int)eu.Value]})"
                        : eu.PayloadType.Kind == TypeKind.Void
                            ? "ok"
                            : Values.Format(eu.Value, eu.PayloadType, runtime.Program.Strings);
                }
                else
                    text = Values.Format(registers[i.A.Index], valueType, runtime.Program.Strings);
                runtime.Output.Write(text);
                runtime.Output.Write('\n');
                break;
            }
            case Opcode.NewStruct:
                runtime.Arena.Add(new long[i.Constant]);
                registers[i.Dst.Index] = runtime.Arena.Count - 1;
                break;
            case Opcode.LoadField: registers[i.Dst.Index] = runtime.Arena[(int)registers[i.A.Index]][i.Constant]; break;
            case Opcode.StoreField: runtime.Arena[(int)registers[i.A.Index]][i.Constant] = registers[i.B.Index]; break;
            case Opcode.CopyStruct:
                registers[i.Dst.Index] = DeepCopy(runtime, registers[i.A.Index], function.RegisterTypes[i.A.Index]);
                break;
            case Opcode.NewArray:
                runtime.Arena.Add(new long[i.Constant]);
                registers[i.Dst.Index] = runtime.Arena.Count - 1;
                break;
            case Opcode.LoadIndex:
            {
                var array = runtime.Arena[(int)registers[i.A.Index]];
                var index = CheckBounds(array.Length, registers[i.B.Index], i.Span);
                registers[i.Dst.Index] = array[index];
                break;
            }
            case Opcode.StoreIndex:
            {
                var array = runtime.Arena[(int)registers[i.A.Index]];
                var index = CheckBounds(array.Length, registers[i.B.Index], i.Span);
                array[index] = registers[i.Dst.Index];
                break;
            }
            case Opcode.CopyArray:
                registers[i.Dst.Index] = DeepCopy(runtime, registers[i.A.Index], function.RegisterTypes[i.A.Index]);
                break;
            case Opcode.MakeOk:
            {
                var payloadType = function.RegisterTypes[i.Dst.Index].PayloadType!;
                runtime.ErrorUnions.Add(new ErrorUnionValue(false, i.Constant == 0 ? 0 : registers[i.A.Index], payloadType));
                registers[i.Dst.Index] = runtime.ErrorUnions.Count - 1;
                break;
            }
            case Opcode.MakeErr:
            {
                var payloadType = function.RegisterTypes[i.Dst.Index].PayloadType!;
                runtime.ErrorUnions.Add(new ErrorUnionValue(true, registers[i.A.Index], payloadType));
                registers[i.Dst.Index] = runtime.ErrorUnions.Count - 1;
                break;
            }
            case Opcode.CopyErrorUnion:
            {
                var originalEu = runtime.ErrorUnions[(int)registers[i.A.Index]];
                var euPayload = !originalEu.IsError && (originalEu.PayloadType.IsStruct || originalEu.PayloadType.IsArray)
                    ? DeepCopy(runtime, originalEu.Value, originalEu.PayloadType)
                    : originalEu.Value;
                runtime.ErrorUnions.Add(originalEu with { Value = euPayload });
                registers[i.Dst.Index] = runtime.ErrorUnions.Count - 1;
                break;
            }
            case Opcode.BoxInterface:
                var sourceType = function.RegisterTypes[i.A.Index];
                var sourceValue = registers[i.A.Index];
                runtime.Interfaces.Add(sourceType.IsInterface
                    ? runtime.Interfaces[(int)sourceValue]
                    : new InterfaceValue(sourceType, sourceValue));
                registers[i.Dst.Index] = runtime.Interfaces.Count - 1;
                break;
            case Opcode.CopyInterface:
                var original = runtime.Interfaces[(int)registers[i.A.Index]];
                var payload = original.Type.IsStruct || original.Type.IsArray
                    ? DeepCopy(runtime, original.Value, original.Type)
                    : original.Value;
                runtime.Interfaces.Add(new InterfaceValue(original.Type, payload));
                registers[i.Dst.Index] = runtime.Interfaces.Count - 1;
                break;
            default:
                throw new InvalidOperationException($"Unknown opcode {i.Opcode}.");
        }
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

    private static long Compare(Instruction i, long[] registers, LumenType type, IReadOnlyList<string> strings)
    {
        bool result;
        if (type.IsBool)
        {
            var a = registers[i.A.Index] != 0;
            var b = registers[i.B.Index] != 0;
            result = i.Opcode == Opcode.Eq ? a == b : a != b;
        }
        else if (type.IsString)
        {
            var equal = string.Equals(strings[(int)registers[i.A.Index]], strings[(int)registers[i.B.Index]], StringComparison.Ordinal);
            result = i.Opcode == Opcode.Eq ? equal : !equal;
        }
        else if (type.IsFloat)
        {
            var a = Values.ToDouble(registers[i.A.Index]);
            var b = Values.ToDouble(registers[i.B.Index]);
            result = i.Opcode switch
            {
                Opcode.Eq => a == b,
                Opcode.Ne => a != b,
                Opcode.Lt => a < b,
                Opcode.Le => a <= b,
                Opcode.Gt => a > b,
                _ => a >= b,
            };
        }
        else
        {
            var a = Values.ToInteger(registers[i.A.Index], type);
            var b = Values.ToInteger(registers[i.B.Index], type);
            result = i.Opcode switch
            {
                Opcode.Eq => a == b,
                Opcode.Ne => a != b,
                Opcode.Lt => a < b,
                Opcode.Le => a <= b,
                Opcode.Gt => a > b,
                _ => a >= b,
            };
        }
        return result ? 1L : 0L;
    }

    private static int CheckBounds(int length, long rawIndex, TextSpan span)
    {
        var index = Values.ToInteger(rawIndex, LumenType.Usize);
        if (index < 0 || index >= length)
            throw Fail(IndexOutOfBounds, $"Array index {index} is out of bounds for length {length}.", span);
        return (int)index;
    }

    private static long DeepCopy(Runtime runtime, long handle, LumenType type)
    {
        var copy = (long[])runtime.Arena[(int)handle].Clone();
        if (type.IsArray && type.ElementType is { } element && (element.IsArray || element.IsStruct))
        {
            for (var i = 0; i < copy.Length; i++)
                copy[i] = DeepCopy(runtime, copy[i], element);
        }
        else if (type.Struct is { } info)
        {
            for (var i = 0; i < info.Fields.Count; i++)
            {
                var fieldType = info.Fields[i].Type;
                if (fieldType.IsArray || fieldType.IsStruct)
                    copy[i] = DeepCopy(runtime, copy[i], fieldType);
            }
        }
        runtime.Arena.Add(copy);
        return runtime.Arena.Count - 1;
    }

    private static RuntimeFailure Fail(string code, string message, TextSpan span) =>
        new(new Diagnostic(code, message, DiagnosticSeverity.Error, span));
}
