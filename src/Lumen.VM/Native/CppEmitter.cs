using System.Globalization;
using System.Text;
using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Ir;

namespace Lumen.VM.Native;

public sealed record CppEmitResult(string? Source, IReadOnlyList<Diagnostic> Diagnostics);

/// <summary>Emits the initial, deliberately restricted, integer-only native subset.</summary>
public static class CppEmitter
{
    public static CppEmitResult Emit(IrProgram program)
    {
        if (program.Functions.Count != 1 || program.EntryReturnsErrorUnion || program.TestEntries.Count != 0)
            return Unsupported("functions, error-returning entry points and tests", default);

        var function = program.Main;
        foreach (var type in function.RegisterTypes)
            if (type != LumenType.I32)
                return Unsupported($"register type '{type.Name}'", default);

        var code = new StringBuilder();
        code.Append("""
            #include <cstdint>
            #include <cstdio>
            #include <limits>

            int main() {
            """);
        code.AppendLine();
        for (var register = 0; register < function.RegisterCount; register++)
            code.AppendLine(CultureInfo.InvariantCulture, $"  std::int32_t r{register} = 0;");

        foreach (var instruction in function.Instructions)
        {
            var d = $"r{instruction.Dst.Index}";
            var a = $"r{instruction.A.Index}";
            var b = $"r{instruction.B.Index}";
            switch (instruction.Opcode)
            {
                case Opcode.LoadConst:
                    code.AppendLine(CultureInfo.InvariantCulture, $"  {d} = {instruction.Constant};");
                    break;
                case Opcode.Copy:
                    code.AppendLine($"  {d} = {a};");
                    break;
                case Opcode.Neg:
                case Opcode.Add:
                case Opcode.Sub:
                case Opcode.Mul:
                case Opcode.Div:
                    if (instruction.Opcode == Opcode.Div)
                        code.AppendLine($"  if ({b} == 0) {{ std::fputs(\"LUM2002: Division by zero.\\n\", stderr); return 1; }}");
                    var expression = instruction.Opcode switch
                    {
                        Opcode.Neg => $"-static_cast<std::int64_t>({a})",
                        Opcode.Add => $"static_cast<std::int64_t>({a}) + {b}",
                        Opcode.Sub => $"static_cast<std::int64_t>({a}) - {b}",
                        Opcode.Mul => $"static_cast<std::int64_t>({a}) * {b}",
                        _ => $"static_cast<std::int64_t>({a}) / {b}",
                    };
                    code.AppendLine("  {");
                    code.AppendLine($"    const std::int64_t value = {expression};");
                    code.AppendLine("    if (value < std::numeric_limits<std::int32_t>::min() || value > std::numeric_limits<std::int32_t>::max()) { std::fputs(\"LUM2001: Integer overflow.\\n\", stderr); return 1; }");
                    code.AppendLine($"    {d} = static_cast<std::int32_t>(value);");
                    code.AppendLine("  }");
                    break;
                case Opcode.Print:
                    code.AppendLine($"  std::printf(\"%lld\\n\", static_cast<long long>({a}));");
                    break;
                case Opcode.RetVoid:
                    code.AppendLine("  return 0;");
                    break;
                default:
                    return Unsupported($"IR operation '{instruction.Opcode}'", instruction.Span);
            }
        }
        code.AppendLine("  return 0;");
        code.AppendLine("}");
        return new CppEmitResult(code.ToString(), []);
    }

    private static CppEmitResult Unsupported(string feature, TextSpan span) =>
        new(null, [new Diagnostic("LUM3001", $"C++ backend does not yet support {feature}.", DiagnosticSeverity.Error, span)]);
}
