using Lumen.Parser.Parsing;
using Lumen.VM;

namespace Lumen.Semantics.Tests;

internal static class Analyze
{
    public static AnalysisResult Run(string source)
    {
        var parsed = LumenParser.ParseProgram(source);
        Assert.True(parsed.Succeeded, string.Join("; ", parsed.Diagnostics.Select(d => d.Message)));
        return SemanticAnalyzer.Analyze(parsed.Program!, IrComptimeExecutor.Instance);
    }

    public static TypedProgram Ok(string source)
    {
        var result = Run(source);
        Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics.Select(d => d.Code + " " + d.Message)));
        return result.Program!;
    }

    public static IReadOnlyList<string> Codes(string source) =>
        Run(source).Diagnostics.Select(d => d.Code).ToArray();
}
