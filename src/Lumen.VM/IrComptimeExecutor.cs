using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Interpreter;
using Lumen.VM.Lowering;

namespace Lumen.VM;

/// <summary>Executes compile-time Lumen code on the shared IR lowerer and reference interpreter.</summary>
public sealed class IrComptimeExecutor : IComptimeExecutor
{
    public static readonly IrComptimeExecutor Instance = new();

    private IrComptimeExecutor() { }

    public ComptimeExecutionResult Execute(
        TypedProgram program,
        int entryFunctionIndex,
        IReadOnlyList<ComptimeValue> arguments,
        LumenType returnType,
        IComptimeHost host,
        TextSpan callSpan)
    {
        var ir = IrLowerer.Lower(program, includeComptime: true);
        return IrInterpreter.ExecuteComptime(ir, entryFunctionIndex, arguments, returnType, host, callSpan);
    }
}
