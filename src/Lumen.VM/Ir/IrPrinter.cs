using System.Globalization;
using System.Text;
using Lumen.Semantics;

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
        sb.Append(function.Name).Append(" (registers: ").Append(function.RegisterCount).Append("):");
        if (function.HeaderComment is { } headerComment)
            sb.Append("  // ").Append(headerComment);
        sb.Append('\n');
        foreach (var i in function.Instructions)
        {
            sb.Append("  ").Append(Format(i, function, program));
            if (i.Opcode == Opcode.Copy && function.RegisterNames[i.Dst.Index] is { } name)
                sb.Append("  ; ").Append(name);
            if (i.Comment is { } comment)
                sb.Append("  // ").Append(comment);
            sb.Append('\n');
        }
    }

    private static string Format(Instruction i, IrFunction function, IrProgram program)
    {
        string Dst() => $"r{i.Dst.Index}: {function.RegisterTypes[i.Dst.Index]}";
        return i.Opcode switch
        {
            Opcode.LoadConst => $"{Dst()} = const {FormatConstant(i.Constant, function.RegisterTypes[i.Dst.Index], program)}",
            Opcode.Copy => $"{Dst()} = copy r{i.A.Index}",
            Opcode.Neg => $"{Dst()} = neg r{i.A.Index}",
            Opcode.Sqrt => $"{Dst()} = sqrt r{i.A.Index}",
            Opcode.Add => $"{Dst()} = add r{i.A.Index}, r{i.B.Index}",
            Opcode.Sub => $"{Dst()} = sub r{i.A.Index}, r{i.B.Index}",
            Opcode.Mul => $"{Dst()} = mul r{i.A.Index}, r{i.B.Index}",
            Opcode.Div => $"{Dst()} = div r{i.A.Index}, r{i.B.Index}",
            Opcode.Eq => $"{Dst()} = eq r{i.A.Index}, r{i.B.Index}",
            Opcode.Ne => $"{Dst()} = ne r{i.A.Index}, r{i.B.Index}",
            Opcode.Lt => $"{Dst()} = lt r{i.A.Index}, r{i.B.Index}",
            Opcode.Le => $"{Dst()} = le r{i.A.Index}, r{i.B.Index}",
            Opcode.Gt => $"{Dst()} = gt r{i.A.Index}, r{i.B.Index}",
            Opcode.Ge => $"{Dst()} = ge r{i.A.Index}, r{i.B.Index}",
            Opcode.Jump => $"jmp {i.Constant}",
            Opcode.JumpIfFalse => $"jmpf r{i.A.Index}, {i.Constant}",
            Opcode.Print => $"print r{i.A.Index}",
            Opcode.TestCheck => FormatTestCheck(i),
            Opcode.TestErrorCheck => FormatTestErrorCheck(i),
            Opcode.Call =>
                $"{Dst()} = call {program.Functions[(int)i.Constant].Name}({string.Join(", ", (i.Args ?? []).Select(a => $"r{a.Index}"))})",
            Opcode.CallExtern => FormatExternCall(i, function, program),
            Opcode.Ret => $"ret r{i.A.Index}",
            Opcode.RetVoid => "ret",
            Opcode.NewStruct => $"{Dst()} = new struct({i.Constant})",
            Opcode.LoadField => $"{Dst()} = load r{i.A.Index}.{i.Constant}",
            Opcode.StoreField => $"store r{i.A.Index}.{i.Constant} = r{i.B.Index}",
            Opcode.CopyStruct => $"{Dst()} = copystruct r{i.A.Index}",
            Opcode.NewArray => $"{Dst()} = new array({i.Constant})",
            Opcode.LoadIndex => $"{Dst()} = load r{i.A.Index}[r{i.B.Index}]",
            Opcode.StoreIndex => $"store r{i.A.Index}[r{i.B.Index}] = r{i.Dst.Index}",
            Opcode.CopyArray => $"{Dst()} = copyarray r{i.A.Index}",
            Opcode.MakeOk => i.Constant == 0 ? $"{Dst()} = ok" : $"{Dst()} = ok r{i.A.Index}",
            Opcode.MakeErr => $"{Dst()} = err r{i.A.Index}",
            Opcode.CopyErrorUnion => $"{Dst()} = copyerrorunion r{i.A.Index}",
            Opcode.IsError => $"{Dst()} = iserror r{i.A.Index}",
            Opcode.UnwrapOk => $"{Dst()} = unwrapok r{i.A.Index}",
            Opcode.UnwrapErr => $"{Dst()} = unwraperr r{i.A.Index}",
            Opcode.BoxInterface => $"{Dst()} = boxinterface r{i.A.Index}",
            Opcode.CopyInterface => $"{Dst()} = copyinterface r{i.A.Index}",
            Opcode.CallInterface => $"{Dst()} = callinterface r{i.A.Index}.{i.Method}({string.Join(", ", (i.Args ?? []).Select(a => $"r{a.Index}"))})",
            Opcode.LoadType => $"{Dst()} = type {program.Types[(int)i.Constant].Name}",
            Opcode.MakeType => $"{Dst()} = maketype({i.Constant}, [{string.Join(", ", (i.CapturedNames ?? []).Select((n, idx) => $"{n}=r{i.Args![idx].Index}"))}])",
            Opcode.TypeQuery => $"{Dst()} = typequery r{i.A.Index}.{i.Method}({string.Join(", ", (i.Args ?? []).Select(a => $"r{a.Index}"))})",
            Opcode.Drop => $"drop r{i.A.Index}",
            Opcode.NewRef => $"{Dst()} = newref r{i.A.Index}",
            Opcode.LoadRef => $"{Dst()} = loadref r{i.A.Index}",
            Opcode.StoreRef => $"storeref r{i.A.Index} = r{i.B.Index}",
            Opcode.StoreArena => $"storearena r{i.A.Index} = r{i.B.Index}",
            Opcode.NewFieldRef => $"{Dst()} = newfieldref r{i.A.Index}.{i.Constant}",
            Opcode.NewIndexRef => $"{Dst()} = newindexref r{i.A.Index}[r{i.B.Index}]",
            Opcode.NewShared => $"{Dst()} = newshared r{i.A.Index}",
            Opcode.MakeWeak => $"{Dst()} = makeweak r{i.A.Index}",
            Opcode.Retain => $"{Dst()} = retain r{i.A.Index}",
            Opcode.UnwrapShared => $"{Dst()} = unwrapshared r{i.A.Index}",
            Opcode.UpgradeWeak => $"{Dst()} = upgradeweak r{i.A.Index}",
            Opcode.AllocBuffer => $"{Dst()} = allocbuffer r{i.A.Index}{(i.Constant == 1 ? " (fallible)" : "")}",
            Opcode.BufferCapacity => $"{Dst()} = bufcap r{i.A.Index}",
            Opcode.BufferInitAt => i.Constant == 1
                ? $"{Dst()} = bufinit r{i.A.Index}[r{i.B.Index}] = r{i.Args![0].Index}"
                : $"bufinit r{i.A.Index}[r{i.B.Index}] = r{i.Args![0].Index}",
            Opcode.BufferTakeAt => $"{Dst()} = buftake r{i.A.Index}[r{i.B.Index}]",
            Opcode.BufferDeinitAt => i.Constant == 1
                ? $"{Dst()} = bufdeinit r{i.A.Index}[r{i.B.Index}]"
                : $"bufdeinit r{i.A.Index}[r{i.B.Index}]",
            Opcode.BufferGet => $"{Dst()} = bufget r{i.A.Index}[r{i.B.Index}]",
            Opcode.BufferDealloc => $"bufdealloc r{i.A.Index}",
            Opcode.UnwrapSlot => $"{Dst()} = unwrapslot r{i.A.Index}",
            _ => throw new ArgumentOutOfRangeException(nameof(i), i.Opcode, null),
        };
    }

    private static string FormatExternCall(Instruction i, IrFunction function, IrProgram program)
    {
        var ext = program.ExternFunctions![(int)i.Constant];
        var args = string.Join(", ", (i.Args ?? []).Select(a => $"r{a.Index}"));
        var call = $"callextern \"{ext.Abi}\" {ext.Name}({args})";
        return ext.ReturnType.Kind == TypeKind.Void
            ? call
            : $"r{i.Dst.Index}: {function.RegisterTypes[i.Dst.Index]} = {call}";
    }

    private static string FormatConstant(long raw, LumenType type, IrProgram program)
    {
        if (type.IsBool)
            return raw != 0 ? "true" : "false";
        if (type.IsString)
            return QuoteString(program.Strings[(int)raw]);
        return type.IsFloat
            ? Values.Format(raw, type)
            : Values.ToInteger(raw, type).ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatTestCheck(Instruction i)
    {
        var kind = (TestCheckKind)(i.Constant & 15);
        var fatal = (i.Constant & 16) != 0;
        var hasMsg = (i.Constant & 32) != 0;
        var op = fatal ? "require" : "check";
        var args = i.Args ?? [];
        var extra = kind == TestCheckKind.Approx
            ? $", r{i.B.Index}, r{args[0].Index}{(hasMsg ? $", r{args[1].Index}" : "")}"
            : kind is TestCheckKind.Equal or TestCheckKind.NotEqual
                ? $", r{i.B.Index}{(hasMsg ? $", r{args[0].Index}" : "")}"
                : hasMsg ? $", r{args[0].Index}" : "";
        return $"{op}.{kind.ToString().ToLowerInvariant()} r{i.A.Index}{extra}";
    }

    private static string FormatTestErrorCheck(Instruction i)
    {
        var kind = (TestErrorCheckKind)(i.Constant & 15);
        var fatal = (i.Constant & 16) != 0;
        var hasMsg = (i.Constant & 32) != 0;
        var op = fatal ? "require" : "check";
        var tags = i.CapturedNames is { Count: > 0 } ? $" [{string.Join(", ", i.CapturedNames)}]" : "";
        var msg = hasMsg && i.Args is { Count: > 0 } ? $", r{i.Args[0].Index}" : "";
        return $"{op}.{kind.ToString().ToLowerInvariant()} r{i.A.Index}{tags}{msg}";
    }

    private static string QuoteString(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
        {
            sb.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\0' => "\\0",
                _ => c.ToString(),
            });
        }
        return sb.Append('"').ToString();
    }
}
