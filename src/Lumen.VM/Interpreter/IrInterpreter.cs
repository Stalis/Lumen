using System.Globalization;
using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Ir;

namespace Lumen.VM.Interpreter;

public sealed record InterpretResult(IReadOnlyList<Diagnostic> Diagnostics, string? UnhandledError = null)
{
    public bool Succeeded => Diagnostics.Count == 0 && UnhandledError is null;
}

public sealed record TestRunResult(string Name, TextSpan Span, InterpretResult Result, string Output, bool IsWhitebox = false);

/// <summary>Reference interpreter for the linear IR. Integers trap on overflow at their type width (provisional).</summary>
public static class IrInterpreter
{
    public const string Overflow = "LUM2001";
    public const string DivisionByZero = "LUM2002";
    public const string CallDepthExceeded = "LUM2003";
    public const string IndexOutOfBounds = "LUM2004";
    public const string MemoryError = "LUM2005";
    public const string MemoryLeak = "LUM2006";
    public const string AssertionFailed = "LUM2007";
    public const string ExternRuntimeUnavailable = "LUM2008";

    private const int MaxCallDepth = 1000;
    private const int MaxComptimeSteps = 1_000_000;

    private sealed class RuntimeFailure(Diagnostic diagnostic) : Exception(diagnostic.Message)
    {
        public Diagnostic Diagnostic { get; } = diagnostic;
    }

    private sealed record InterfaceValue(LumenType Type, long Value);

    private readonly record struct RefSlot(int ArenaIndex, int Offset);

    private sealed class SharedControlBlock(long value, LumenType innerType, bool isBoxedScalar)
    {
        public long Value { get; } = value;
        public LumenType InnerType { get; } = innerType;
        public bool IsBoxedScalar { get; } = isBoxedScalar;
        public int StrongCount { get; set; } = 1;
        public int WeakCount { get; set; }
        public bool PayloadDropped { get; set; }
        public bool Alive { get; set; } = true;
    }

    private sealed class ErrorUnionValue(bool isError, long value, LumenType payloadType)
    {
        public bool IsError { get; } = isError;
        public long Value { get; } = value;
        public LumenType PayloadType { get; } = payloadType;
        public bool Alive { get; set; } = true;
        public bool PayloadMoved { get; set; }
    }

    private sealed class BufferState(int arenaIndex, bool[] initialized, LumenType elementType)
    {
        public int ArenaIndex { get; } = arenaIndex;
        public bool[] Initialized { get; } = initialized;
        public LumenType ElementType { get; } = elementType;
        public bool Alive { get; set; } = true;
    }

    private sealed class ComptimeAbort : Exception;

    private sealed class Runtime(
        IrProgram program,
        TextWriter output,
        IComptimeHost? comptimeHost = null,
        ExternRuntimeRegistry? externRuntime = null)
    {
        public IrProgram Program { get; } = program;
        public TextWriter Output { get; } = output;
        public IComptimeHost? ComptimeHost { get; } = comptimeHost;
        public ExternRuntimeRegistry ExternRuntime { get; } = externRuntime ?? ExternRuntimeRegistry.Empty;
        public int Steps { get; set; }
        public List<string> Strings { get; } = [.. program.Strings];
        public List<LumenType> Types { get; } = [.. program.Types];
        public List<long[]> Arena { get; } = [];
        public List<bool> Alive { get; } = [];
        public HashSet<int> OwnedAllocations { get; } = [];
        public HashSet<int> OwnedSharedBlocks { get; } = [];
        public HashSet<int> OwnedBuffers { get; } = [];
        public HashSet<long> OwnedExternHandles { get; } = [];
        public List<SharedControlBlock> SharedBlocks { get; } = [];
        public List<BufferState> Buffers { get; } = [];
        public List<RefSlot> Refs { get; } = [];
        public List<InterfaceValue> Interfaces { get; } = [];
        public List<ErrorUnionValue> ErrorUnions { get; } = [];
        public List<Diagnostic> RecordedFailures { get; } = [];
        public string? CurrentFilePath { get; set; }
    }

    public static InterpretResult Run(IrProgram program, TextWriter output, ExternRuntimeRegistry? externRuntime = null)
    {
        var runtime = new Runtime(program, output, externRuntime: externRuntime);
        var startedProviders = new List<(IExternRuntimeProvider Provider, IReadOnlyList<ExternDirective> Directives)>();
        try
        {
            if (program.ExternDirectives is { Count: > 0 })
            {
                foreach (var (abi, dirs) in program.ExternDirectives)
                {
                    if (runtime.ExternRuntime.TryGet(abi, out var provider))
                    {
                        provider.OnProgramStart(dirs);
                        startedProviders.Add((provider, dirs));
                    }
                }
            }
            var entryResult = Execute(runtime, program.Main, [], 0);
            string? unhandledError = null;
            if (program.EntryReturnsErrorUnion)
            {
                var eu = runtime.ErrorUnions[(int)entryResult];
                if (eu.IsError)
                {
                    unhandledError = runtime.Strings[(int)eu.Value];
                    runtime.Output.Write(unhandledError);
                    runtime.Output.Write('\n');
                }
                eu.Alive = false;
            }
            var leaked = runtime.OwnedAllocations.Count + runtime.OwnedSharedBlocks.Count + runtime.OwnedBuffers.Count + runtime.OwnedExternHandles.Count;
            if (leaked > 0)
                runtime.RecordedFailures.Add(new Diagnostic(
                    MemoryLeak,
                    $"Resource leak detected: {leaked} owning value(s) were not dropped.",
                    DiagnosticSeverity.Error,
                    default));
            return new InterpretResult(runtime.RecordedFailures, unhandledError);
        }
        catch (RuntimeFailure failure)
        {
            runtime.RecordedFailures.Add(failure.Diagnostic);
            return new InterpretResult(runtime.RecordedFailures);
        }
        finally
        {
            for (var i = startedProviders.Count - 1; i >= 0; i--)
                startedProviders[i].Provider.OnProgramEnd(startedProviders[i].Directives);
        }
    }

    /// <summary>Executes every <c>test "..."</c> block in an isolated runtime with leak detection.</summary>
    public static IReadOnlyList<TestRunResult> RunTests(IrProgram program)
    {
        var results = new List<TestRunResult>(program.TestEntries.Count);
        foreach (var test in program.TestEntries)
        {
            using var output = new StringWriter();
            var runtime = new Runtime(program, output);
            InterpretResult result;
            try
            {
                var entryResult = Execute(runtime, program.Functions[test.FunctionIndex], [], 0);
                string? unhandledError = null;
                var eu = runtime.ErrorUnions[(int)entryResult];
                if (eu.IsError)
                    unhandledError = runtime.Strings[(int)eu.Value];
                eu.Alive = false;

                var leaked = runtime.OwnedAllocations.Count + runtime.OwnedSharedBlocks.Count + runtime.OwnedBuffers.Count;
                if (leaked > 0)
                    runtime.RecordedFailures.Add(new Diagnostic(
                        MemoryLeak,
                        $"Resource leak detected: {leaked} owning value(s) were not dropped.",
                        DiagnosticSeverity.Error,
                        test.Span,
                        FilePath: program.Functions[test.FunctionIndex].FilePath));
                result = new InterpretResult(runtime.RecordedFailures, unhandledError);
            }
            catch (RuntimeFailure failure)
            {
                runtime.RecordedFailures.Add(failure.Diagnostic);
                result = new InterpretResult(runtime.RecordedFailures);
            }
            results.Add(new TestRunResult(test.Name, test.Span, result, output.ToString(), test.IsWhitebox));
        }
        return results;
    }

    internal static ComptimeExecutionResult ExecuteComptime(
        IrProgram program,
        int entryFunctionIndex,
        IReadOnlyList<ComptimeValue> arguments,
        LumenType returnType,
        IComptimeHost host,
        TextSpan callSpan)
    {
        var runtime = new Runtime(program, TextWriter.Null, host);
        try
        {
            var args = arguments.Select(a => Encode(runtime, a)).ToArray();
            var rawResult = Execute(runtime, program.Functions[entryFunctionIndex + 1], args, 0);
            var value = returnType.Kind == TypeKind.Void ? null : Decode(runtime, rawResult, returnType);
            if (returnType.NeedsDrop)
                UntrackReturnedOwnership(runtime, rawResult, returnType);
            var leaked = runtime.OwnedAllocations.Count + runtime.OwnedSharedBlocks.Count + runtime.OwnedBuffers.Count;
            if (leaked > 0)
                return new ComptimeExecutionResult(null, [new Diagnostic(
                    MemoryLeak,
                    $"Resource leak detected: {leaked} owning value(s) were not dropped.",
                    DiagnosticSeverity.Error,
                    callSpan,
                    FilePath: program.Functions[entryFunctionIndex + 1].FilePath)]);
            return new ComptimeExecutionResult(value, []);
        }
        catch (ComptimeAbort)
        {
            return new ComptimeExecutionResult(null, []);
        }
        catch (RuntimeFailure failure)
        {
            return new ComptimeExecutionResult(null, [failure.Diagnostic]);
        }
    }

    // Removes the returned value's owning handles without running deinit(), because ownership is transferred
    // to the host as a decoded ComptimeValue (which may be materialized later at runtime).
    private static void UntrackReturnedOwnership(Runtime runtime, long raw, LumenType type)
    {
        var handle = (int)raw;
        if (type.Struct is { } info)
        {
            runtime.OwnedAllocations.Remove(handle);
            if (handle >= 0 && handle < runtime.Alive.Count && runtime.Alive[handle])
            {
                var data = runtime.Arena[handle];
                for (var idx = 0; idx < info.Fields.Count; idx++)
                {
                    if (info.Fields[idx].Type.NeedsDrop)
                        UntrackReturnedOwnership(runtime, data[idx], info.Fields[idx].Type);
                }
            }
        }
        else if (type.IsArray && type.ElementType is { } element)
        {
            runtime.OwnedAllocations.Remove(handle);
            if (element.NeedsDrop && handle >= 0 && handle < runtime.Alive.Count && runtime.Alive[handle])
            {
                var data = runtime.Arena[handle];
                for (var idx = 0; idx < data.Length; idx++)
                    UntrackReturnedOwnership(runtime, data[idx], element);
            }
        }
        else if (type.IsErrorUnion)
        {
            var eu = runtime.ErrorUnions[handle];
            if (!eu.IsError && eu.PayloadType.NeedsDrop)
                UntrackReturnedOwnership(runtime, eu.Value, eu.PayloadType);
        }
    }

    // Struct values live in 'Arena'; a struct register holds an index into it. DropValue marks Alive[handle] = false
    // and removes handles from OwnedAllocations/OwnedSharedBlocks, though list slots are not reused.
    private static long Execute(Runtime runtime, IrFunction function, long[] args, int depth)
    {
        var prevFilePath = runtime.CurrentFilePath;
        runtime.CurrentFilePath = function.FilePath;
        var registers = new long[function.RegisterCount];
        args.CopyTo(registers, 0);

        for (var pc = 0; pc < function.Instructions.Count; pc++)
        {
            var i = function.Instructions[pc];
            if (runtime.ComptimeHost is not null && ++runtime.Steps > MaxComptimeSteps)
                throw Fail(runtime, SemanticAnalyzer.ComptimeDepthExceeded, "Comptime execution step limit exceeded.", i.Span);
            try
            {
                switch (i.Opcode)
                {
                    case Opcode.Ret:
                        runtime.CurrentFilePath = prevFilePath;
                        return registers[i.A.Index];
                    case Opcode.RetVoid:
                        runtime.CurrentFilePath = prevFilePath;
                        return 0;
                    case Opcode.Jump:
                        pc = (int)i.Constant - 1;
                        break;
                    case Opcode.JumpIfFalse:
                        if (registers[i.A.Index] == 0)
                            pc = (int)i.Constant - 1;
                        break;
                    case Opcode.Call:
                        if (depth + 1 >= MaxCallDepth)
                            throw Fail(runtime,
                                runtime.ComptimeHost is null ? CallDepthExceeded : SemanticAnalyzer.ComptimeDepthExceeded,
                                runtime.ComptimeHost is null ? "Maximum call depth exceeded." : "Maximum comptime call depth exceeded.",
                                i.Span);
                        var callee = runtime.Program.Functions[(int)i.Constant];
                        var callArgs = BuildCallArgs(i, registers);
                        registers[i.Dst.Index] = runtime.ComptimeHost is not null && callee.IsComptime && callee.Name != "$comptime"
                            ? ExecuteComptimeCall(runtime, function, i, callee, callArgs, depth + 1)
                            : Execute(runtime, callee, callArgs, depth + 1);
                        break;
                    case Opcode.CallInterface:
                        if (depth + 1 >= MaxCallDepth)
                            throw Fail(runtime,
                                runtime.ComptimeHost is null ? CallDepthExceeded : SemanticAnalyzer.ComptimeDepthExceeded,
                                runtime.ComptimeHost is null ? "Maximum call depth exceeded." : "Maximum comptime call depth exceeded.",
                                i.Span);
                        registers[i.Dst.Index] = ExecuteInterfaceCall(runtime, i, registers, depth + 1);
                        break;
                    default:
                        ExecuteSimple(runtime, function, i, registers, depth);
                        break;
                }
            }
            catch (DivideByZeroException)
            {
                throw Fail(runtime, DivisionByZero, "Division by zero.", i.Span);
            }
            catch (OverflowException)
            {
                throw Fail(runtime, Overflow, "Integer overflow.", i.Span);
            }
        }

        runtime.CurrentFilePath = prevFilePath;
        return 0;
    }

    private static long[] BuildCallArgs(Instruction i, long[] registers)
    {
        if (i.Args is not { Count: > 0 } argRegs)
            return [];
        var callArgs = new long[argRegs.Count];
        for (var idx = 0; idx < argRegs.Count; idx++)
            callArgs[idx] = registers[argRegs[idx].Index];
        return callArgs;
    }

    private static ComptimeValue[] DecodeCallArgs(Runtime runtime, IrFunction callee, long[] callArgs)
    {
        var decodedArgs = new ComptimeValue[callArgs.Length];
        for (var idx = 0; idx < callArgs.Length; idx++)
            decodedArgs[idx] = Decode(runtime, callArgs[idx], callee.RegisterTypes[idx]);
        return decodedArgs;
    }

    private static long ExecuteInterfaceCall(Runtime runtime, Instruction i, long[] registers, int nextDepth)
    {
        var boxed = runtime.Interfaces[(int)registers[i.A.Index]];
        var method = boxed.Type.Struct!.Methods[i.Method!];
        var interfaceArgs = new long[(i.Args?.Count ?? 0) + 1];
        interfaceArgs[0] = boxed.Value;
        for (var j = 1; j < interfaceArgs.Length; j++)
            interfaceArgs[j] = registers[i.Args![j - 1].Index];
        var irIndex = runtime.Program.FunctionIndexMap is { } map && map.TryGetValue(method.FunctionIndex, out var mapped)
            ? mapped
            : method.FunctionIndex + 1;
        return Execute(runtime, runtime.Program.Functions[irIndex], interfaceArgs, nextDepth);
    }

    private static long ExecuteComptimeCall(Runtime runtime, IrFunction caller, Instruction i, IrFunction callee, long[] callArgs, int nextDepth)
    {
        var decodedArgs = DecodeCallArgs(runtime, callee, callArgs);
        runtime.ComptimeHost!.EnterCall(callee.Name, decodedArgs, out var cached);
        if (cached is not null)
            return Encode(runtime, cached);
        try
        {
            var rawResult = Execute(runtime, callee, callArgs, nextDepth);
            var returnType = caller.RegisterTypes[i.Dst.Index];
            if (returnType.Kind != TypeKind.Void)
                runtime.ComptimeHost.CacheResult(callee.Name, decodedArgs, Decode(runtime, rawResult, returnType));
            return rawResult;
        }
        finally
        {
            runtime.ComptimeHost.ExitCall();
        }
    }

    private static void ExecuteSimple(Runtime runtime, IrFunction function, Instruction i, long[] registers, int depth)
    {
        switch (i.Opcode)
        {
            case Opcode.Drop:
                DropValue(runtime, registers[i.A.Index], function.RegisterTypes[i.A.Index], i.Span, depth);
                break;
            case Opcode.StoreArena:
                ExecuteStoreArena(runtime, function, i, registers, depth);
                break;
            case Opcode.BufferDeinitAt:
                ExecuteBufferDeinitAt(runtime, i, registers, depth);
                break;
            case Opcode.BufferDealloc:
                FreeBuffer(runtime, (int)registers[i.A.Index], dropInitializedSlot: false, i.Span, depth);
                break;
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
                registers[i.Dst.Index] = Compare(i, registers, function.RegisterTypes[i.A.Index], runtime.Strings, runtime.Types);
                break;
            case Opcode.Sqrt:
                registers[i.Dst.Index] = Values.FromDouble(
                    Math.Sqrt(Values.ToDouble(registers[i.A.Index])), function.RegisterTypes[i.Dst.Index]);
                break;
            case Opcode.Print:
            {
                if (runtime.ComptimeHost is not null)
                    throw Fail(runtime, SemanticAnalyzer.ComptimeError, "'print' cannot be called during comptime evaluation.", i.Span);
                var valueType = function.RegisterTypes[i.A.Index];
                string text;
                if (valueType.IsErrorUnion)
                {
                    var eu = runtime.ErrorUnions[(int)registers[i.A.Index]];
                    text = eu.IsError
                        ? runtime.Strings[(int)eu.Value]
                        : eu.PayloadType.Kind == TypeKind.Void
                            ? "ok"
                            : Values.Format(eu.Value, eu.PayloadType, runtime.Strings);
                }
                else if (valueType.IsErrorSet || valueType.Kind == TypeKind.ErrorValue)
                    text = runtime.Strings[(int)registers[i.A.Index]];
                else
                    text = Values.Format(registers[i.A.Index], valueType, runtime.Strings);
                runtime.Output.Write(text);
                runtime.Output.Write('\n');
                break;
            }
            case Opcode.TestCheck:
                ExecuteTestCheck(runtime, function, i, registers);
                break;
            case Opcode.TestErrorCheck:
                ExecuteTestErrorCheck(runtime, i, registers);
                break;
            case Opcode.NewStruct:
            {
                var handle = AllocArena(runtime, new long[i.Constant]);
                if (function.RegisterTypes[i.Dst.Index].NeedsDrop)
                    runtime.OwnedAllocations.Add((int)handle);
                registers[i.Dst.Index] = handle;
                break;
            }
            case Opcode.NewRef:
            {
                var cell = AllocArena(runtime, [registers[i.A.Index]]);
                runtime.Refs.Add(new RefSlot((int)cell, 0));
                registers[i.Dst.Index] = runtime.Refs.Count - 1;
                break;
            }
            case Opcode.NewFieldRef:
            {
                GetLive(runtime, registers[i.A.Index], i.Span);
                runtime.Refs.Add(new RefSlot((int)registers[i.A.Index], (int)i.Constant));
                registers[i.Dst.Index] = runtime.Refs.Count - 1;
                break;
            }
            case Opcode.NewIndexRef:
            {
                var targetArray = GetLive(runtime, registers[i.A.Index], i.Span);
                var elemIdx = CheckBounds(runtime, targetArray.Length, registers[i.B.Index], i.Span);
                runtime.Refs.Add(new RefSlot((int)registers[i.A.Index], elemIdx));
                registers[i.Dst.Index] = runtime.Refs.Count - 1;
                break;
            }
            case Opcode.LoadRef:
            {
                var slot = runtime.Refs[(int)registers[i.A.Index]];
                registers[i.Dst.Index] = GetLive(runtime, slot.ArenaIndex, i.Span)[slot.Offset];
                break;
            }
            case Opcode.NewShared:
                registers[i.Dst.Index] = ExecuteNewShared(runtime, function, i, registers);
                break;
            case Opcode.MakeWeak:
            {
                var cbHandle = (int)registers[i.A.Index];
                GetLiveShared(runtime, cbHandle, i.Span).WeakCount++;
                registers[i.Dst.Index] = cbHandle;
                break;
            }
            case Opcode.Retain:
                registers[i.Dst.Index] = ExecuteRetain(runtime, function, i, registers);
                break;
            case Opcode.UnwrapShared:
            {
                var cb = GetLiveShared(runtime, (int)registers[i.A.Index], i.Span);
                if (cb.StrongCount <= 0 || cb.PayloadDropped)
                    throw Fail(runtime, MemoryError, "Use after free on shared value.", i.Span);
                registers[i.Dst.Index] = cb.Value;
                break;
            }
            case Opcode.UpgradeWeak:
                registers[i.Dst.Index] = ExecuteUpgradeWeak(runtime, function, i, registers);
                break;
            case Opcode.AllocBuffer:
                registers[i.Dst.Index] = ExecuteAllocBuffer(runtime, function, i, registers);
                break;
            case Opcode.BufferCapacity:
                registers[i.Dst.Index] = GetLiveBuffer(runtime, (int)registers[i.A.Index], i.Span).Initialized.Length;
                break;
            case Opcode.BufferInitAt:
                ExecuteBufferInitAt(runtime, i, registers);
                break;
            case Opcode.BufferTakeAt:
                registers[i.Dst.Index] = ExecuteBufferTakeAt(runtime, i, registers);
                break;
            case Opcode.BufferGet:
                registers[i.Dst.Index] = ExecuteBufferGet(runtime, i, registers);
                break;
            case Opcode.UnwrapSlot:
                registers[i.Dst.Index] = ExecuteUnwrapSlot(runtime, i, registers);
                break;
            case Opcode.CallExtern:
                ExecuteCallExtern(runtime, i, registers);
                break;
            case Opcode.StoreRef:
            {
                var slot = runtime.Refs[(int)registers[i.A.Index]];
                GetLive(runtime, slot.ArenaIndex, i.Span)[slot.Offset] = registers[i.B.Index];
                break;
            }
            case Opcode.LoadField:
                registers[i.Dst.Index] = GetLive(runtime, registers[i.A.Index], i.Span)[i.Constant];
                break;
            case Opcode.StoreField:
                GetLive(runtime, registers[i.A.Index], i.Span)[i.Constant] = registers[i.B.Index];
                break;
            case Opcode.CopyStruct:
                registers[i.Dst.Index] = DeepCopy(runtime, registers[i.A.Index], function.RegisterTypes[i.A.Index], i.Span);
                break;
            case Opcode.NewArray:
            {
                var handle = AllocArena(runtime, new long[i.Constant]);
                if (function.RegisterTypes[i.Dst.Index].NeedsDrop)
                    runtime.OwnedAllocations.Add((int)handle);
                registers[i.Dst.Index] = handle;
                break;
            }
            case Opcode.LoadIndex:
            {
                var array = GetLive(runtime, registers[i.A.Index], i.Span);
                var index = CheckBounds(runtime, array.Length, registers[i.B.Index], i.Span);
                registers[i.Dst.Index] = array[index];
                break;
            }
            case Opcode.StoreIndex:
            {
                var array = GetLive(runtime, registers[i.A.Index], i.Span);
                var index = CheckBounds(runtime, array.Length, registers[i.B.Index], i.Span);
                array[index] = registers[i.Dst.Index];
                break;
            }
            case Opcode.CopyArray:
                registers[i.Dst.Index] = DeepCopy(runtime, registers[i.A.Index], function.RegisterTypes[i.A.Index], i.Span);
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
                    ? DeepCopy(runtime, originalEu.Value, originalEu.PayloadType, i.Span)
                    : originalEu.Value;
                runtime.ErrorUnions.Add(new ErrorUnionValue(originalEu.IsError, euPayload, originalEu.PayloadType));
                registers[i.Dst.Index] = runtime.ErrorUnions.Count - 1;
                break;
            }
            case Opcode.IsError:
                registers[i.Dst.Index] = runtime.ErrorUnions[(int)registers[i.A.Index]].IsError ? 1L : 0L;
                break;
            case Opcode.UnwrapOk:
            {
                var okUnion = runtime.ErrorUnions[(int)registers[i.A.Index]];
                if (!okUnion.Alive)
                    throw Fail(runtime, MemoryError, "Use after free detected.", i.Span);
                if (okUnion.PayloadType.NeedsDrop)
                {
                    if (okUnion.PayloadMoved)
                        throw Fail(runtime, MemoryError, "Double move from error union detected.", i.Span);
                    okUnion.PayloadMoved = true;
                    registers[i.Dst.Index] = okUnion.Value;
                }
                else
                    registers[i.Dst.Index] = okUnion.PayloadType.IsStruct || okUnion.PayloadType.IsArray
                        ? DeepCopy(runtime, okUnion.Value, okUnion.PayloadType, i.Span)
                        : okUnion.Value;
                break;
            }
            case Opcode.UnwrapErr:
                registers[i.Dst.Index] = runtime.ErrorUnions[(int)registers[i.A.Index]].Value;
                break;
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
                    ? DeepCopy(runtime, original.Value, original.Type, i.Span)
                    : original.Value;
                runtime.Interfaces.Add(new InterfaceValue(original.Type, payload));
                registers[i.Dst.Index] = runtime.Interfaces.Count - 1;
                break;
            case Opcode.LoadType:
                registers[i.Dst.Index] = i.Constant;
                break;
            case Opcode.MakeType:
            {
                if (runtime.ComptimeHost is null)
                    throw Fail(runtime, SemanticAnalyzer.ComptimeError, "Type construction is only valid during comptime evaluation.", i.Span);
                var names = i.CapturedNames ?? [];
                var args = i.Args ?? [];
                var values = new ComptimeValue[args.Count];
                for (var idx = 0; idx < args.Count; idx++)
                    values[idx] = Decode(runtime, registers[args[idx].Index], function.RegisterTypes[args[idx].Index]);
                var created = runtime.ComptimeHost.CreateType((int)i.Constant, names, values, i.Span)
                    ?? throw new ComptimeAbort();
                runtime.Types.Add(created);
                registers[i.Dst.Index] = runtime.Types.Count - 1;
                break;
            }
            case Opcode.TypeQuery:
            {
                if (runtime.ComptimeHost is null)
                    throw Fail(runtime, SemanticAnalyzer.ComptimeError, "Type metadata can only be accessed during comptime evaluation.", i.Span);
                var queried = runtime.Types[(int)registers[i.A.Index]];
                registers[i.Dst.Index] = ExecuteTypeQuery(runtime, queried, i, registers);
                break;
            }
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

    private static long ExecuteTypeQuery(Runtime runtime, LumenType type, Instruction i, long[] registers)
    {
        static long Bool(bool value) => value ? 1L : 0L;
        static long Usize(int value) => Values.FromInteger(value, LumenType.Usize);

        switch (i.Method)
        {
            case "name": return InternString(runtime, type.Name);
            case "isStruct": return Bool(type.IsStruct);
            case "isInterface": return Bool(type.IsInterface);
            case "isArray": return Bool(type.IsArray);
            case "isInteger": return Bool(type.IsInteger);
            case "isFloat": return Bool(type.IsFloat);
            case "isBool": return Bool(type.IsBool);
            case "isString": return Bool(type.IsString);
            case "isErrorUnion": return Bool(type.IsErrorUnion);
            case "fieldCount": return Usize(type.Struct?.Fields.Count ?? 0);
            case "methodCount":
                return Usize(type.Struct?.Methods.Count ?? type.Interface?.Methods.Count ?? 0);
            case "arrayLength": return Usize(type.IsArray ? type.ArrayLength : 0);
            case "fieldName":
            {
                var fields = type.Struct?.Fields ?? [];
                var index = CheckBounds(runtime, fields.Count, registers[i.Args![0].Index], i.Span);
                return InternString(runtime, fields[index].Name);
            }
            case "fieldType":
            {
                var fields = type.Struct?.Fields ?? [];
                var index = CheckBounds(runtime, fields.Count, registers[i.Args![0].Index], i.Span);
                return InternType(runtime, fields[index].Type);
            }
            case "methodName":
            {
                var names = MethodNames(type);
                var index = CheckBounds(runtime, names.Count, registers[i.Args![0].Index], i.Span);
                return InternString(runtime, names[index]);
            }
            case "methodIsConst":
            {
                var index = CheckBounds(runtime, MethodCount(type), registers[i.Args![0].Index], i.Span);
                var isConst = type.Struct is { } s
                    ? s.Methods.Values.ElementAt(index).IsConst
                    : type.Interface!.Methods.Values.ElementAt(index).IsConst;
                return Bool(isConst);
            }
            case "methodIsStatic":
            {
                var index = CheckBounds(runtime, MethodCount(type), registers[i.Args![0].Index], i.Span);
                var isStatic = type.Struct is { } s && s.Methods.Values.ElementAt(index).IsStatic;
                return Bool(isStatic);
            }
            case "elementType":
                if (!type.IsArray || type.ElementType is null)
                    throw Fail(runtime, SemanticAnalyzer.ComptimeError, $"Type '{type}' is not an array.", i.Span);
                return InternType(runtime, type.ElementType);
            case "payloadType":
                if (!type.IsErrorUnion || type.PayloadType is null)
                    throw Fail(runtime, SemanticAnalyzer.ComptimeError, $"Type '{type}' is not an error union.", i.Span);
                return InternType(runtime, type.PayloadType);
            default:
                throw new InvalidOperationException($"Unknown type metadata query '{i.Method}'.");
        }
    }

    private static int MethodCount(LumenType type) =>
        type.Struct?.Methods.Count ?? type.Interface?.Methods.Count ?? 0;

    private static IReadOnlyList<string> MethodNames(LumenType type) =>
        type.Struct is { } s
            ? s.Methods.Keys.ToArray()
            : type.Interface is { } iface
                ? iface.Methods.Keys.ToArray()
                : [];

    private static long Encode(Runtime runtime, ComptimeValue value) => value switch
    {
        ComptimeValue.TypeValue t => InternType(runtime, t.Value),
        ComptimeValue.IntValue i => Values.FromInteger(i.Value, i.IntType),
        ComptimeValue.FloatValue f => Values.FromDouble(f.Value, f.FloatType),
        ComptimeValue.BoolValue b => b.Value ? 1L : 0L,
        ComptimeValue.StringValue s => InternString(runtime, s.Value),
        ComptimeValue.StructValue st => AllocArena(runtime, st.Fields.Select(f => Encode(runtime, f)).ToArray()),
        ComptimeValue.ArrayValue a => AllocArena(runtime, a.Elements.Select(e => Encode(runtime, e)).ToArray()),
        ComptimeValue.ErrorUnionValue eu => AllocErrorUnion(runtime, eu),
        _ => throw new ArgumentOutOfRangeException(nameof(value), value.GetType().Name, null),
    };

    private static ComptimeValue Decode(Runtime runtime, long raw, LumenType type)
    {
        if (type.IsMetaType)
            return new ComptimeValue.TypeValue(runtime.Types[(int)raw]);
        if (type.IsBool)
            return new ComptimeValue.BoolValue(raw != 0);
        if (type.IsString)
            return new ComptimeValue.StringValue(runtime.Strings[(int)raw]);
        if (type.IsFloat)
            return new ComptimeValue.FloatValue(Values.ToDouble(raw), type);
        if (type.IsInteger)
            return new ComptimeValue.IntValue(Values.ToInteger(raw, type), type);
        if (type.Struct is { } info)
        {
            var data = runtime.Arena[(int)raw];
            var fields = info.Fields.Select((f, idx) => Decode(runtime, data[idx], f.Type)).ToArray();
            return new ComptimeValue.StructValue(type, fields);
        }
        if (type.IsArray && type.ElementType is { } element)
        {
            var data = runtime.Arena[(int)raw];
            var elements = data.Select(item => Decode(runtime, item, element)).ToArray();
            return new ComptimeValue.ArrayValue(type, elements);
        }
        if (type.IsErrorUnion)
        {
            var eu = runtime.ErrorUnions[(int)raw];
            return eu.IsError
                ? new ComptimeValue.ErrorUnionValue(true, null, runtime.Strings[(int)eu.Value], type)
                : new ComptimeValue.ErrorUnionValue(
                    false,
                    eu.PayloadType.Kind == TypeKind.Void ? null : Decode(runtime, eu.Value, eu.PayloadType),
                    null,
                    type);
        }
        throw Fail(runtime, SemanticAnalyzer.ComptimeError, $"Cannot use value of type '{type}' at compile time.", default);
    }

    private static long InternString(Runtime runtime, string value)
    {
        var existing = runtime.Strings.IndexOf(value);
        if (existing >= 0) return existing;
        runtime.Strings.Add(value);
        return runtime.Strings.Count - 1;
    }

    private static long InternType(Runtime runtime, LumenType type)
    {
        var existing = runtime.Types.IndexOf(type);
        if (existing >= 0) return existing;
        runtime.Types.Add(type);
        return runtime.Types.Count - 1;
    }

    private static long AllocArena(Runtime runtime, long[] data)
    {
        runtime.Arena.Add(data);
        runtime.Alive.Add(true);
        return runtime.Arena.Count - 1;
    }

    private static long[] GetLive(Runtime runtime, long handle, TextSpan span)
    {
        var index = (int)handle;
        if (index < 0 || index >= runtime.Arena.Count || !runtime.Alive[index])
            throw Fail(runtime, MemoryError, "Use after free or double free.", span);
        return runtime.Arena[index];
    }

    private static long ExecuteNewShared(Runtime runtime, IrFunction function, Instruction i, long[] registers)
    {
        var innerType = function.RegisterTypes[i.Dst.Index].InnerType!;
        long value = registers[i.A.Index];
        var isBoxedScalar = !innerType.IsStruct && !innerType.IsArray;
        if (isBoxedScalar)
        {
            var cell = AllocArena(runtime, [value]);
            runtime.Refs.Add(new RefSlot((int)cell, 0));
            value = runtime.Refs.Count - 1;
        }
        runtime.SharedBlocks.Add(new SharedControlBlock(value, innerType, isBoxedScalar));
        var cbHandle = runtime.SharedBlocks.Count - 1;
        runtime.OwnedSharedBlocks.Add(cbHandle);
        return cbHandle;
    }

    private static long ExecuteRetain(Runtime runtime, IrFunction function, Instruction i, long[] registers)
    {
        var cbHandle = (int)registers[i.A.Index];
        var cb = GetLiveShared(runtime, cbHandle, i.Span);
        if (function.RegisterTypes[i.Dst.Index].IsWeak)
            cb.WeakCount++;
        else
        {
            if (cb.StrongCount <= 0 || cb.PayloadDropped)
                throw Fail(runtime, MemoryError, "Cannot retain an expired shared value.", i.Span);
            cb.StrongCount++;
        }
        return cbHandle;
    }

    private static long ExecuteUpgradeWeak(Runtime runtime, IrFunction function, Instruction i, long[] registers)
    {
        var cbHandle = (int)registers[i.A.Index];
        var cb = GetLiveShared(runtime, cbHandle, i.Span);
        var payloadType = function.RegisterTypes[i.Dst.Index].PayloadType!;
        if (cb.StrongCount > 0 && !cb.PayloadDropped)
        {
            cb.StrongCount++;
            runtime.ErrorUnions.Add(new ErrorUnionValue(false, cbHandle, payloadType));
        }
        else
        {
            var expiredIdx = InternString(runtime, "WeakError.Expired");
            runtime.ErrorUnions.Add(new ErrorUnionValue(true, expiredIdx, payloadType));
        }
        return runtime.ErrorUnions.Count - 1;
    }

    private static SharedControlBlock GetLiveShared(Runtime runtime, int handle, TextSpan span)
    {
        if (handle < 0 || handle >= runtime.SharedBlocks.Count || !runtime.SharedBlocks[handle].Alive)
            throw Fail(runtime, MemoryError, "Use after free or double free on shared/weak value.", span);
        return runtime.SharedBlocks[handle];
    }

    private static BufferState GetLiveBuffer(Runtime runtime, int handle, TextSpan span)
    {
        if (handle < 0 || handle >= runtime.Buffers.Count || !runtime.Buffers[handle].Alive)
            throw Fail(runtime, MemoryError, "Use after free or double free on memory slot/buffer.", span);
        return runtime.Buffers[handle];
    }

    private static long ExecuteAllocBuffer(Runtime runtime, IrFunction function, Instruction i, long[] registers)
    {
        var dstType = function.RegisterTypes[i.Dst.Index];
        var handleType = i.Constant == 1 ? dstType.PayloadType! : dstType;
        var elementType = handleType.InnerType!;
        var rawCap = registers[i.A.Index];
        if (rawCap < 0 || rawCap > int.MaxValue)
        {
            if (i.Constant == 1)
            {
                var errIdx = InternString(runtime, "AllocError.OutOfMemory");
                runtime.ErrorUnions.Add(new ErrorUnionValue(true, errIdx, handleType));
                return runtime.ErrorUnions.Count - 1;
            }
            throw Fail(runtime, MemoryError, "Invalid buffer capacity.", i.Span);
        }
        var capacity = (int)rawCap;
        var arenaIndex = (int)AllocArena(runtime, new long[capacity]);
        runtime.Buffers.Add(new BufferState(arenaIndex, new bool[capacity], elementType));
        var bufHandle = runtime.Buffers.Count - 1;
        runtime.OwnedBuffers.Add(bufHandle);
        if (i.Constant == 1)
        {
            runtime.ErrorUnions.Add(new ErrorUnionValue(false, bufHandle, handleType));
            return runtime.ErrorUnions.Count - 1;
        }
        return bufHandle;
    }

    private static void ExecuteBufferInitAt(Runtime runtime, Instruction i, long[] registers)
    {
        var bufHandle = (int)registers[i.A.Index];
        var buf = GetLiveBuffer(runtime, bufHandle, i.Span);
        var idx = CheckBounds(runtime, buf.Initialized.Length, registers[i.B.Index], i.Span);
        if (buf.Initialized[idx])
            throw Fail(runtime, MemoryError, "Cannot initialize an already-initialized memory slot.", i.Span);
        var data = GetLive(runtime, buf.ArenaIndex, i.Span);
        data[idx] = registers[i.Args![0].Index];
        buf.Initialized[idx] = true;
        if (i.Constant == 1)
            registers[i.Dst.Index] = bufHandle;
    }

    private static long ExecuteBufferTakeAt(Runtime runtime, Instruction i, long[] registers)
    {
        var buf = GetLiveBuffer(runtime, (int)registers[i.A.Index], i.Span);
        var idx = CheckBounds(runtime, buf.Initialized.Length, registers[i.B.Index], i.Span);
        if (!buf.Initialized[idx])
            throw Fail(runtime, MemoryError, "Cannot take from an uninitialized memory slot.", i.Span);
        var data = GetLive(runtime, buf.ArenaIndex, i.Span);
        var value = data[idx];
        data[idx] = 0;
        buf.Initialized[idx] = false;
        return value;
    }

    private static void ExecuteBufferDeinitAt(Runtime runtime, Instruction i, long[] registers, int depth)
    {
        var bufHandle = (int)registers[i.A.Index];
        var buf = GetLiveBuffer(runtime, bufHandle, i.Span);
        var idx = CheckBounds(runtime, buf.Initialized.Length, registers[i.B.Index], i.Span);
        if (!buf.Initialized[idx])
            throw Fail(runtime, MemoryError, "Cannot deinitialize an uninitialized memory slot.", i.Span);
        var data = GetLive(runtime, buf.ArenaIndex, i.Span);
        var value = data[idx];
        data[idx] = 0;
        buf.Initialized[idx] = false;
        if (buf.ElementType.NeedsDrop)
            DropValue(runtime, value, buf.ElementType, i.Span, depth);
        if (i.Constant == 1)
            registers[i.Dst.Index] = bufHandle;
    }

    private static long ExecuteBufferGet(Runtime runtime, Instruction i, long[] registers)
    {
        var buf = GetLiveBuffer(runtime, (int)registers[i.A.Index], i.Span);
        var idx = CheckBounds(runtime, buf.Initialized.Length, registers[i.B.Index], i.Span);
        if (!buf.Initialized[idx])
            throw Fail(runtime, MemoryError, "Cannot access an uninitialized memory slot.", i.Span);
        if (buf.ElementType.IsStruct || buf.ElementType.IsArray)
            return GetLive(runtime, buf.ArenaIndex, i.Span)[idx];
        runtime.Refs.Add(new RefSlot(buf.ArenaIndex, idx));
        return runtime.Refs.Count - 1;
    }

    private static long ExecuteUnwrapSlot(Runtime runtime, Instruction i, long[] registers)
    {
        var buf = GetLiveBuffer(runtime, (int)registers[i.A.Index], i.Span);
        if (buf.Initialized.Length == 0 || !buf.Initialized[0])
            throw Fail(runtime, MemoryError, "Use of uninitialized memory slot.", i.Span);
        if (buf.ElementType.IsStruct || buf.ElementType.IsArray)
            return GetLive(runtime, buf.ArenaIndex, i.Span)[0];
        runtime.Refs.Add(new RefSlot(buf.ArenaIndex, 0));
        return runtime.Refs.Count - 1;
    }

    private static void FreeBuffer(Runtime runtime, int bufHandle, bool dropInitializedSlot, TextSpan span, int depth)
    {
        var buf = GetLiveBuffer(runtime, bufHandle, span);
        if (dropInitializedSlot)
        {
            if (buf.Initialized.Length > 0 && buf.Initialized[0])
            {
                var data = GetLive(runtime, buf.ArenaIndex, span);
                var val = data[0];
                data[0] = 0;
                buf.Initialized[0] = false;
                if (buf.ElementType.NeedsDrop)
                    DropValue(runtime, val, buf.ElementType, span, depth);
            }
        }
        else if (buf.ElementType.NeedsDrop)
        {
            for (var idx = 0; idx < buf.Initialized.Length; idx++)
            {
                if (buf.Initialized[idx])
                    throw Fail(runtime, MemoryLeak, "Memory buffer deallocated while owning element(s) are still initialized.", span);
            }
        }
        buf.Alive = false;
        runtime.Alive[buf.ArenaIndex] = false;
        runtime.Arena[buf.ArenaIndex] = [];
        runtime.OwnedBuffers.Remove(bufHandle);
    }

    private static void ExecuteCallExtern(Runtime runtime, Instruction i, long[] registers)
    {
        var extFn = runtime.Program.ExternFunctions![(int)i.Constant];
        if (!runtime.ExternRuntime.TryGet(extFn.Abi, out var provider))
        {
            throw Fail(runtime, ExternRuntimeUnavailable,
                $"External function '{extFn.Name}' (ABI \"{extFn.Abi}\") cannot run in the IR interpreter; build natively with 'lumen build' or register an extern runtime provider.",
                i.Span);
        }

        var args = new object?[extFn.ParameterTypes.Count];
        for (var idx = 0; idx < extFn.ParameterTypes.Count; idx++)
        {
            var raw = registers[i.Args![idx].Index];
            var pType = extFn.ParameterTypes[idx];
            args[idx] = UnmarshalFromRegister(runtime, raw, pType);
        }

        var result = provider.Invoke(extFn, args);
        if (extFn.ReturnType.Kind != TypeKind.Void)
        {
            var encoded = MarshalToRegister(runtime, result, extFn.ReturnType, i.Span);
            registers[i.Dst.Index] = encoded;
            if (extFn.ReturnType.ExternType is { IsOwned: true })
                runtime.OwnedExternHandles.Add(encoded);
        }
    }

    private static object? UnmarshalFromRegister(Runtime runtime, long raw, LumenType type)
    {
        if (type.IsBool) return raw != 0;
        if (type.IsString) return runtime.Strings[(int)raw];
        if (type.IsFloat) return BitConverter.Int64BitsToDouble(raw);
        if (type.IsInteger) return type.Signed ? (long)Values.ToInteger(raw, type) : (ulong)Values.ToInteger(raw, type);
        return raw;
    }

    private static long MarshalToRegister(Runtime runtime, object? value, LumenType type, TextSpan span)
    {
        if (type.IsBool) return value is true ? 1 : 0;
        if (type.IsString) return InternString(runtime, value?.ToString() ?? "");
        if (type.IsFloat) return BitConverter.DoubleToInt64Bits(Convert.ToDouble(value, CultureInfo.InvariantCulture));
        if (type.IsInteger) return Values.FromInteger(value is Int128 i128 ? i128 : Convert.ToInt64(value, CultureInfo.InvariantCulture), type);
        if (type.IsExtern) return value is long l ? l : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        throw Fail(runtime, ExternRuntimeUnavailable, $"Unsupported extern return type '{type}' in interpreter runtime provider.", span);
    }

    private static void DropValue(Runtime runtime, long raw, LumenType type, TextSpan span, int depth)
    {
        var handle = (int)raw;
        if (type.ExternType is { IsOwned: true } extType)
        {
            if (runtime.OwnedExternHandles.Remove(raw) && runtime.ExternRuntime.TryGet(extType.Abi, out var extProvider))
                extProvider.Drop(extType, raw);
            return;
        }
        if (type.IsMemoryHandle)
        {
            FreeBuffer(runtime, handle, dropInitializedSlot: type.IsSlot, span, depth);
            return;
        }
        if (type.IsShared)
        {
            var cb = GetLiveShared(runtime, handle, span);
            if (cb.StrongCount <= 0)
                throw Fail(runtime, MemoryError, "Double free detected on shared value.", span);
            cb.StrongCount--;
            if (cb.StrongCount == 0 && !cb.PayloadDropped)
            {
                cb.PayloadDropped = true;
                if (cb.InnerType.NeedsDrop)
                    DropValue(runtime, cb.Value, cb.InnerType, span, depth);
                else if (cb.IsBoxedScalar)
                {
                    var arenaIdx = runtime.Refs[(int)cb.Value].ArenaIndex;
                    runtime.Alive[arenaIdx] = false;
                    runtime.Arena[arenaIdx] = [];
                }
                else if (cb.InnerType.IsStruct || cb.InnerType.IsArray)
                {
                    var arenaIdx = (int)cb.Value;
                    runtime.Alive[arenaIdx] = false;
                    runtime.Arena[arenaIdx] = [];
                }
            }
            if (cb.StrongCount == 0 && cb.WeakCount == 0)
            {
                cb.Alive = false;
                runtime.OwnedSharedBlocks.Remove(handle);
            }
            return;
        }
        if (type.IsWeak)
        {
            var cb = GetLiveShared(runtime, handle, span);
            if (cb.WeakCount <= 0)
                throw Fail(runtime, MemoryError, "Double free detected on weak value.", span);
            cb.WeakCount--;
            if (cb.StrongCount == 0 && cb.WeakCount == 0)
            {
                cb.Alive = false;
                runtime.OwnedSharedBlocks.Remove(handle);
            }
            return;
        }
        if (type.Struct is { } info)
        {
            var data = GetLive(runtime, raw, span);
            if (runtime.Program.Destructors?.TryGetValue(type, out var dtorIndex) == true)
            {
                if (depth + 1 >= MaxCallDepth)
                    throw Fail(runtime,
                        runtime.ComptimeHost is null ? CallDepthExceeded : SemanticAnalyzer.ComptimeDepthExceeded,
                        runtime.ComptimeHost is null ? "Maximum call depth exceeded." : "Maximum comptime call depth exceeded.",
                        span);
                Execute(runtime, runtime.Program.Functions[dtorIndex], [raw], depth + 1);
            }
            for (var idx = info.Fields.Count - 1; idx >= 0; idx--)
            {
                var fieldType = info.Fields[idx].Type;
                if (fieldType.NeedsDrop)
                    DropValue(runtime, data[idx], fieldType, span, depth);
            }
            if (!runtime.Alive[handle])
                throw Fail(runtime, MemoryError, "Double free detected.", span);
            runtime.Alive[handle] = false;
            runtime.Arena[handle] = [];
            runtime.OwnedAllocations.Remove(handle);
        }
        else if (type.IsErrorUnion)
        {
            var eu = runtime.ErrorUnions[handle];
            if (!eu.Alive)
                throw Fail(runtime, MemoryError, "Double free detected.", span);
            if (!eu.IsError && !eu.PayloadMoved && eu.PayloadType.NeedsDrop)
                DropValue(runtime, eu.Value, eu.PayloadType, span, depth);
            eu.Alive = false;
        }
        else if (type.IsArray && type.ElementType is { } element)
        {
            var data = GetLive(runtime, raw, span);
            if (element.NeedsDrop)
            {
                for (var idx = data.Length - 1; idx >= 0; idx--)
                    DropValue(runtime, data[idx], element, span, depth);
            }
            if (!runtime.Alive[handle])
                throw Fail(runtime, MemoryError, "Double free detected.", span);
            runtime.Alive[handle] = false;
            runtime.Arena[handle] = [];
            runtime.OwnedAllocations.Remove(handle);
        }
    }

    private static void ExecuteStoreArena(Runtime runtime, IrFunction function, Instruction i, long[] registers, int depth)
    {
        var targetHandle = (int)registers[i.A.Index];
        var srcHandle = (int)registers[i.B.Index];
        var oldData = GetLive(runtime, targetHandle, i.Span);
        var newData = GetLive(runtime, srcHandle, i.Span);
        if (targetHandle == srcHandle)
            return;

        var valueType = function.RegisterTypes[i.B.Index];
        if (valueType.Struct is { } info)
        {
            if (runtime.Program.Destructors?.TryGetValue(valueType, out var dtorIndex) == true)
            {
                if (depth + 1 >= MaxCallDepth)
                    throw Fail(runtime,
                        runtime.ComptimeHost is null ? CallDepthExceeded : SemanticAnalyzer.ComptimeDepthExceeded,
                        runtime.ComptimeHost is null ? "Maximum call depth exceeded." : "Maximum comptime call depth exceeded.",
                        i.Span);
                Execute(runtime, runtime.Program.Functions[dtorIndex], [targetHandle], depth + 1);
            }
            for (var idx = info.Fields.Count - 1; idx >= 0; idx--)
            {
                var fieldType = info.Fields[idx].Type;
                if (fieldType.NeedsDrop)
                    DropValue(runtime, oldData[idx], fieldType, i.Span, depth);
            }
        }
        else if (valueType.IsArray && valueType.ElementType is { } element && element.NeedsDrop)
        {
            for (var idx = oldData.Length - 1; idx >= 0; idx--)
                DropValue(runtime, oldData[idx], element, i.Span, depth);
        }

        if (!runtime.Alive[targetHandle] || !runtime.Alive[srcHandle])
            throw Fail(runtime, MemoryError, "Use after free or double free.", i.Span);

        runtime.Arena[targetHandle] = newData;
        runtime.Alive[srcHandle] = false;
        runtime.Arena[srcHandle] = [];
        runtime.OwnedAllocations.Remove(srcHandle);
    }

    private static long AllocErrorUnion(Runtime runtime, ComptimeValue.ErrorUnionValue eu)
    {
        var value = eu.IsError
            ? InternString(runtime, eu.ErrorMessage!)
            : eu.Payload is null ? 0L : Encode(runtime, eu.Payload);
        runtime.ErrorUnions.Add(new ErrorUnionValue(eu.IsError, value, eu.UnionType.PayloadType!));
        return runtime.ErrorUnions.Count - 1;
    }

    private static void RecordOrThrow(Runtime runtime, bool fatal, string message, TextSpan span)
    {
        var diag = new Diagnostic(AssertionFailed, message, DiagnosticSeverity.Error, span, FilePath: runtime.CurrentFilePath);
        if (fatal)
            throw new RuntimeFailure(diag);
        runtime.RecordedFailures.Add(diag);
    }

    private static string FormatCheckValue(long raw, LumenType type, IReadOnlyList<string> strings)
    {
        if (type.IsString)
            return $"\"{strings[(int)raw]}\"";
        if (type.IsErrorSet || type.Kind == TypeKind.ErrorValue)
            return strings[(int)raw];
        return Values.Format(raw, type, strings);
    }

    private static void ExecuteTestCheck(Runtime runtime, IrFunction function, Instruction i, long[] registers)
    {
        var kind = (TestCheckKind)(i.Constant & 15);
        var fatal = (i.Constant & 16) != 0;
        var hasMsg = (i.Constant & 32) != 0;
        var args = i.Args ?? [];
        var prefix = fatal ? "Assertion failed" : "Check failed";
        string? customMsg = hasMsg
            ? runtime.Strings[(int)registers[kind == TestCheckKind.Approx ? args[1].Index : args[0].Index]]
            : null;

        switch (kind)
        {
            case TestCheckKind.IsTrue:
                if (registers[i.A.Index] == 0)
                    RecordOrThrow(runtime, fatal, customMsg is null ? $"{prefix}." : $"{prefix}: {customMsg}", i.Span);
                break;
            case TestCheckKind.IsFalse:
                if (registers[i.A.Index] != 0)
                    RecordOrThrow(runtime, fatal, customMsg is null ? $"{prefix}: expected false, got true" : $"{prefix}: {customMsg}", i.Span);
                break;
            case TestCheckKind.Equal:
            case TestCheckKind.NotEqual:
            {
                var leftType = function.RegisterTypes[i.A.Index];
                var rightType = function.RegisterTypes[i.B.Index];
                var eq = Compare(i with { Opcode = Opcode.Eq }, registers, leftType, runtime.Strings, runtime.Types) != 0;
                var passed = kind == TestCheckKind.Equal ? eq : !eq;
                if (!passed)
                {
                    var actual = FormatCheckValue(registers[i.A.Index], leftType, runtime.Strings);
                    var expected = FormatCheckValue(registers[i.B.Index], rightType, runtime.Strings);
                    var detail = kind == TestCheckKind.Equal
                        ? $"expected {expected}, got {actual}"
                        : $"expected value different from {expected}, got {actual}";
                    RecordOrThrow(runtime, fatal, customMsg is null ? $"{prefix}: {detail}" : $"{prefix}: {detail} ({customMsg})", i.Span);
                }
                break;
            }
            case TestCheckKind.Approx:
            {
                var floatType = function.RegisterTypes[i.A.Index];
                var a = Values.ToDouble(registers[i.A.Index]);
                var b = Values.ToDouble(registers[i.B.Index]);
                var eps = Values.ToDouble(registers[args[0].Index]);
                if (double.IsNaN(eps) || eps < 0)
                {
                    var detail = $"tolerance must be non-negative, got {Values.Format(registers[args[0].Index], floatType)}";
                    RecordOrThrow(runtime, fatal, customMsg is null ? $"{prefix}: {detail}" : $"{prefix}: {detail} ({customMsg})", i.Span);
                    break;
                }
                if (double.IsNaN(a) || double.IsNaN(b) || Math.Abs(a - b) > eps)
                {
                    var actual = Values.Format(registers[i.A.Index], floatType);
                    var expected = Values.Format(registers[i.B.Index], floatType);
                    var tolText = Values.Format(registers[args[0].Index], floatType);
                    var detail = $"expected {expected} ± {tolText}, got {actual}";
                    RecordOrThrow(runtime, fatal, customMsg is null ? $"{prefix}: {detail}" : $"{prefix}: {detail} ({customMsg})", i.Span);
                }
                break;
            }
        }
    }

    private static void ExecuteTestErrorCheck(Runtime runtime, Instruction i, long[] registers)
    {
        var kind = (TestErrorCheckKind)(i.Constant & 15);
        var fatal = (i.Constant & 16) != 0;
        var hasMsg = (i.Constant & 32) != 0;
        var prefix = fatal ? "Assertion failed" : "Check failed";
        string? customMsg = hasMsg && i.Args is { Count: > 0 } ? runtime.Strings[(int)registers[i.Args[0].Index]] : null;
        var expected = i.CapturedNames ?? [];

        var eu = runtime.ErrorUnions[(int)registers[i.A.Index]];
        var actualErr = eu.IsError ? runtime.Strings[(int)eu.Value] : null;
        string? detail = null;

        static bool MatchesErrorTag(string actual, string expectedTag)
        {
            if (string.Equals(actual, expectedTag, StringComparison.Ordinal))
                return true;
            if (expectedTag.StartsWith("error.", StringComparison.Ordinal))
            {
                var shortName = expectedTag["error.".Length..];
                return actual.EndsWith("." + shortName, StringComparison.Ordinal);
            }
            return false;
        }

        switch (kind)
        {
            case TestErrorCheckKind.AnyError:
                if (!eu.IsError)
                    detail = "expected an error, got ok";
                break;
            case TestErrorCheckKind.NoError:
                if (eu.IsError)
                    detail = $"expected ok, got error '{actualErr}'";
                break;
            case TestErrorCheckKind.ExactError:
                if (!eu.IsError)
                    detail = $"expected error '{expected[0]}', got ok";
                else if (!MatchesErrorTag(actualErr!, expected[0]))
                    detail = $"expected error '{expected[0]}', got '{actualErr}'";
                break;
            case TestErrorCheckKind.NotError:
                if (!eu.IsError)
                    detail = $"expected an error other than [{string.Join(", ", expected)}], got ok";
                else if (expected.Any(tag => MatchesErrorTag(actualErr!, tag)))
                    detail = $"expected an error other than [{string.Join(", ", expected)}], got '{actualErr}'";
                break;
        }

        if (detail is not null)
            RecordOrThrow(runtime, fatal, customMsg is null ? $"{prefix}: {detail}" : $"{prefix}: {detail} ({customMsg})", i.Span);
    }

    private static long Compare(
        Instruction i,
        long[] registers,
        LumenType type,
        IReadOnlyList<string> strings,
        IReadOnlyList<LumenType> types)
    {
        bool result;
        if (type.IsMetaType)
        {
            var equal = types[(int)registers[i.A.Index]] == types[(int)registers[i.B.Index]];
            result = i.Opcode == Opcode.Eq ? equal : !equal;
        }
        else if (type.IsBool)
        {
            var a = registers[i.A.Index] != 0;
            var b = registers[i.B.Index] != 0;
            result = i.Opcode == Opcode.Eq ? a == b : a != b;
        }
        else if (type.IsString || type.IsErrorSet || type.Kind == TypeKind.ErrorValue)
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
#pragma warning disable S1244 // Lumen equality follows IEEE 754, including NaN and signed zero.
                Opcode.Eq => a == b,
                Opcode.Ne => a != b,
#pragma warning restore S1244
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

    private static int CheckBounds(Runtime runtime, int length, long rawIndex, TextSpan span)
    {
        var index = Values.ToInteger(rawIndex, LumenType.Usize);
        if (index < 0 || index >= length)
            throw Fail(runtime, IndexOutOfBounds, $"Array index {index} is out of bounds for length {length}.", span);
        return (int)index;
    }

    private static long DeepCopy(Runtime runtime, long handle, LumenType type, TextSpan span)
    {
        var copy = (long[])GetLive(runtime, handle, span).Clone();
        if (type.IsArray && type.ElementType is { } element && (element.IsArray || element.IsStruct))
        {
            for (var i = 0; i < copy.Length; i++)
                copy[i] = DeepCopy(runtime, copy[i], element, span);
        }
        else if (type.Struct is { } info)
        {
            for (var i = 0; i < info.Fields.Count; i++)
            {
                var fieldType = info.Fields[i].Type;
                if (fieldType.IsArray || fieldType.IsStruct)
                    copy[i] = DeepCopy(runtime, copy[i], fieldType, span);
            }
        }
        return AllocArena(runtime, copy);
    }

    private static RuntimeFailure Fail(Runtime runtime, string code, string message, TextSpan span) =>
        new(new Diagnostic(code, message, DiagnosticSeverity.Error, span, FilePath: runtime.CurrentFilePath));
}
