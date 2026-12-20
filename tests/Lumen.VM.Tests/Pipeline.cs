using Lumen.Parser;
using Lumen.Parser.Parsing;
using Lumen.Semantics;
using Lumen.VM.Interpreter;
using Lumen.VM.Ir;
using Lumen.VM.Lowering;

namespace Lumen.VM.Tests;

internal static class Pipeline
{
    public static IrProgram Lower(string source)
    {
        var result = LowerResult(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Code + " " + d.Message)));
        return result.Program!;
    }

    public static LoweringResult LowerResult(string source)
    {
        var parsed = LumenParser.ParseProgram(source);
        Assert.True(parsed.Succeeded, string.Join("; ", parsed.Diagnostics.Select(d => d.Message)));
        var analyzed = SemanticAnalyzer.Analyze(parsed.Program!, IrComptimeExecutor.Instance);
        return analyzed.Program is { } typed
            ? new LoweringResult(IrLowerer.Lower(typed), [])
            : new LoweringResult(null, analyzed.Diagnostics);
    }

    /// <summary>Runs a program; returns its output and runtime diagnostics.</summary>
    public static (string Output, IReadOnlyList<Diagnostic> Diagnostics) Run(string source)
    {
        var writer = new StringWriter();
        var result = IrInterpreter.Run(Lower(source), writer);
        return (writer.ToString(), result.Diagnostics);
    }
}
