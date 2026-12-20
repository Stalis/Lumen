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
        var dst = $"r{i.Dst.Index}: {function.RegisterTypes[i.Dst.Index]}";
        return i.Opcode switch
        {
            Opcode.LoadConst => $"{dst} = const {FormatConstant(i.Constant, function.RegisterTypes[i.Dst.Index], program)}",
            Opcode.Copy => $"{dst} = copy r{i.A.Index}",
            Opcode.Neg => $"{dst} = neg r{i.A.Index}",
            Opcode.Sqrt => $"{dst} = sqrt r{i.A.Index}",
            Opcode.Add => $"{dst} = add r{i.A.Index}, r{i.B.Index}",
            Opcode.Sub => $"{dst} = sub r{i.A.Index}, r{i.B.Index}",
            Opcode.Mul => $"{dst} = mul r{i.A.Index}, r{i.B.Index}",
            Opcode.Div => $"{dst} = div r{i.A.Index}, r{i.B.Index}",
            Opcode.Eq => $"{dst} = eq r{i.A.Index}, r{i.B.Index}",
            Opcode.Ne => $"{dst} = ne r{i.A.Index}, r{i.B.Index}",
            Opcode.Lt => $"{dst} = lt r{i.A.Index}, r{i.B.Index}",
            Opcode.Le => $"{dst} = le r{i.A.Index}, r{i.B.Index}",
            Opcode.Gt => $"{dst} = gt r{i.A.Index}, r{i.B.Index}",
            Opcode.Ge => $"{dst} = ge r{i.A.Index}, r{i.B.Index}",
            Opcode.Jump => $"jmp {i.Constant}",
            Opcode.JumpIfFalse => $"jmpf r{i.A.Index}, {i.Constant}",
            Opcode.Print => $"print r{i.A.Index}",
            Opcode.TestCheck => FormatTestCheck(i),
            Opcode.TestErrorCheck => FormatTestErrorCheck(i),
            Opcode.Call =>
                $"{dst} = call {program.Functions[(int)i.Constant].Name}({string.Join(", ", (i.Args ?? []).Select(a => $"r{a.Index}"))})",
            Opcode.Ret => $"ret r{i.A.Index}",
            Opcode.RetVoid => "ret",
            Opcode.NewStruct => $"{dst} = new struct({i.Constant})",
            Opcode.LoadField => $"{dst} = load r{i.A.Index}.{i.Constant}",
            Opcode.StoreField => $"store r{i.A.Index}.{i.Constant} = r{i.B.Index}",
            Opcode.CopyStruct => $"{dst} = copystruct r{i.A.Index}",
            Opcode.NewArray => $"{dst} = new array({i.Constant})",
            Opcode.LoadIndex => $"{dst} = load r{i.A.Index}[r{i.B.Index}]",
            Opcode.StoreIndex => $"store r{i.A.Index}[r{i.B.Index}] = r{i.Dst.Index}",
            Opcode.CopyArray => $"{dst} = copyarray r{i.A.Index}",
            Opcode.MakeOk => i.Constant == 0 ? $"{dst} = ok" : $"{dst} = ok r{i.A.Index}",
            Opcode.MakeErr => $"{dst} = err r{i.A.Index}",
            Opcode.CopyErrorUnion => $"{dst} = copyerrorunion r{i.A.Index}",
            Opcode.IsError => $"{dst} = iserror r{i.A.Index}",
            Opcode.UnwrapOk => $"{dst} = unwrapok r{i.A.Index}",
            Opcode.UnwrapErr => $"{dst} = unwraperr r{i.A.Index}",
            Opcode.BoxInterface => $"{dst} = boxinterface r{i.A.Index}",
            Opcode.CopyInterface => $"{dst} = copyinterface r{i.A.Index}",
            Opcode.CallInterface => $"{dst} = callinterface r{i.A.Index}.{i.Method}({string.Join(", ", (i.Args ?? []).Select(a => $"r{a.Index}"))})",
            Opcode.LoadType => $"{dst} = type {program.Types[(int)i.Constant].Name}",
            Opcode.MakeType => $"{dst} = maketype({i.Constant}, [{string.Join(", ", (i.CapturedNames ?? []).Select((n, idx) => $"{n}=r{i.Args![idx].Index}"))}])",
            Opcode.TypeQuery => $"{dst} = typequery r{i.A.Index}.{i.Method}({string.Join(", ", (i.Args ?? []).Select(a => $"r{a.Index}"))})",
            Opcode.Drop => $"drop r{i.A.Index}",
            Opcode.NewRef => $"{dst} = newref r{i.A.Index}",
            Opcode.LoadRef => $"{dst} = loadref r{i.A.Index}",
            Opcode.StoreRef => $"storeref r{i.A.Index} = r{i.B.Index}",
            Opcode.NewFieldRef => $"{dst} = newfieldref r{i.A.Index}.{i.Constant}",
            Opcode.NewIndexRef => $"{dst} = newindexref r{i.A.Index}[r{i.B.Index}]",
            Opcode.NewShared => $"{dst} = newshared r{i.A.Index}",
            Opcode.MakeWeak => $"{dst} = makeweak r{i.A.Index}",
            Opcode.Retain => $"{dst} = retain r{i.A.Index}",
            Opcode.UnwrapShared => $"{dst} = unwrapshared r{i.A.Index}",
            Opcode.UpgradeWeak => $"{dst} = upgradeweak r{i.A.Index}",
            _ => throw new ArgumentOutOfRangeException(nameof(i), i.Opcode, null),
        };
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
