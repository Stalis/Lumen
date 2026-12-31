using System.Globalization;
using System.Text;
using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Ir;

namespace Lumen.VM.Native;

public sealed record CppEmitResult(
    string? Source,
    IReadOnlyList<Diagnostic> Diagnostics,
    NativeBuildOptions? BuildOptions = null);

/// <summary>Emits C++23 source code from lowered Lumen IR with pluggable <see cref="IExternCodegenProvider"/> support.</summary>
public static class CppEmitter
{
    public static CppEmitResult Emit(IrProgram program, ExternCodegenRegistry? externRegistry = null)
    {
        var registry = externRegistry ?? ExternCodegenRegistry.Default;
        if (program.EntryReturnsErrorUnion || program.TestEntries.Count != 0)
            return Unsupported("error-returning entry points and tests", default);

        // Resolve and validate all extern ABIs used by this program.
        var activeAbis = new List<string>();
        var abiSet = new HashSet<string>(StringComparer.Ordinal);
        void AddAbi(string abi)
        {
            if (abiSet.Add(abi))
                activeAbis.Add(abi);
        }

        if (program.ExternDirectives is not null)
            foreach (var abi in program.ExternDirectives.Keys)
                AddAbi(abi);
        if (program.ExternTypes is not null)
            foreach (var extType in program.ExternTypes)
                AddAbi(extType.Abi);
        if (program.ExternFunctions is not null)
            foreach (var extFn in program.ExternFunctions)
                AddAbi(extFn.Abi);

        var activeProviders = new Dictionary<string, IExternCodegenProvider>(StringComparer.Ordinal);
        var buildOptions = new NativeBuildOptions();
        foreach (var abi in activeAbis)
        {
            if (!registry.TryGet(abi, out var provider))
                return Unsupported($"extern ABI '{abi}' (no native codegen provider registered)", default);
            activeProviders[abi] = provider;
            var dirs = program.ExternDirectives is not null && program.ExternDirectives.TryGetValue(abi, out var d) ? d : [];
            provider.CollectBuildOptions(dirs, buildOptions);
        }

        // Collect all structs in topological dependency order and validate every register type.
        var structsOrdered = new List<StructInfo>();
        var structIds = new Dictionary<StructInfo, int>();
        var visitingStructs = new HashSet<StructInfo>();

        CppEmitResult? ValidateAndCollectType(LumenType type, TextSpan span)
        {
            if (type.Kind is TypeKind.Void or TypeKind.Bool or TypeKind.String or TypeKind.Int or TypeKind.Float)
                return null;
            if (type.ExternType is { } ext)
            {
                if (!activeProviders.ContainsKey(ext.Abi))
                    return Unsupported($"extern ABI '{ext.Abi}'", span);
                return null;
            }
            if (type.IsBorrow && type.InnerType is { } inner)
                return ValidateAndCollectType(inner, span);
            if (type.Struct is { } s)
            {
                if (structIds.ContainsKey(s))
                    return null;
                if (!visitingStructs.Add(s))
                    return Unsupported($"recursive struct '{s.Name}'", span);
                foreach (var field in s.Fields)
                {
                    var fieldErr = ValidateAndCollectType(field.Type, span);
                    if (fieldErr is not null)
                        return fieldErr;
                }
                visitingStructs.Remove(s);
                structIds[s] = structsOrdered.Count;
                structsOrdered.Add(s);
                return null;
            }
            return Unsupported($"register type '{type.Name}'", span);
        }

        foreach (var fn in program.Functions)
        {
            foreach (var type in fn.RegisterTypes)
            {
                var err = ValidateAndCollectType(type, default);
                if (err is not null)
                    return err;
            }
            foreach (var inst in fn.Instructions)
            {
                if (!IsSupportedOpcode(inst.Opcode))
                    return Unsupported($"IR operation '{inst.Opcode}'", inst.Span);
            }
        }

        if (program.ExternFunctions is not null)
        {
            foreach (var extFn in program.ExternFunctions)
            {
                foreach (var pt in extFn.ParameterTypes)
                    if (ValidateAndCollectType(pt, default) is { } e) return e;
                if (ValidateAndCollectType(extFn.ReturnType, default) is { } re) return re;
                if (extFn.TypeArguments is not null)
                    foreach (var ta in extFn.TypeArguments.Values)
                        if (ValidateAndCollectType(ta, default) is { } te) return te;
            }
        }

        string FormatBaseType(LumenType type)
        {
            if (type.Kind == TypeKind.Void) return "void";
            if (type.IsBool) return "bool";
            if (type.IsString) return "const char*";
            if (type.IsFloat) return type.Bits == 32 ? "float" : "double";
            if (type.IsInteger)
            {
                if (type == LumenType.Usize) return "std::size_t";
                return (type.Signed, type.Bits) switch
                {
                    (true, 8) => "std::int8_t",
                    (true, 16) => "std::int16_t",
                    (true, 32) => "std::int32_t",
                    (true, 64) => "std::int64_t",
                    (false, 8) => "std::uint8_t",
                    (false, 16) => "std::uint16_t",
                    (false, 32) => "std::uint32_t",
                    _ => "std::uint64_t",
                };
            }
            if (type.Struct is { } s) return $"lumen_s_{structIds[s]}";
            if (type.ExternType is { } ext) return activeProviders[ext.Abi].FormatType(ext);
            if (type.IsBorrow && type.InnerType is { } inner)
            {
                var innerCpp = FormatBaseType(inner);
                return type.IsMutable ? $"{innerCpp}*" : $"const {innerCpp}*";
            }
            throw new InvalidOperationException($"Unsupported C++ type '{type.Name}'.");
        }

        // Register storage type: extern values use std::optional<T> so non-default-constructible RAII
        // types can be declared up front and deterministically destroyed on Opcode.Drop via .reset().
        string FormatVarType(LumenType type)
        {
            if (type.ExternType is { } ext)
                return $"std::optional<{activeProviders[ext.Abi].FormatType(ext)}>";
            if (type.IsBorrow && type.InnerType is { ExternType: not null } extInner)
            {
                var opt = $"std::optional<{activeProviders[extInner.ExternType.Abi].FormatType(extInner.ExternType)}>";
                return type.IsMutable ? $"{opt}*" : $"const {opt}*";
            }
            return FormatBaseType(type);
        }

        string FormatParamType(IrFunction fn, int paramIdx)
        {
            var t = fn.RegisterTypes[paramIdx];
            if (paramIdx == 0 && fn.HasBorrowedSelf)
                return $"{FormatVarType(t)}*";
            return FormatVarType(t);
        }

        // Infer C++ return type of each non-main function from its Ret instructions.
        var functionReturnTypes = new LumenType[program.Functions.Count];
        functionReturnTypes[0] = LumenType.Void;
        for (var fnIdx = 1; fnIdx < program.Functions.Count; fnIdx++)
        {
            var fn = program.Functions[fnIdx];
            var retType = LumenType.Void;
            foreach (var inst in fn.Instructions)
            {
                if (inst.Opcode == Opcode.Ret)
                {
                    retType = fn.RegisterTypes[inst.A.Index];
                    break;
                }
            }
            functionReturnTypes[fnIdx] = retType;
        }

        var code = new StringBuilder();
        code.AppendLine("#include <cmath>");
        code.AppendLine("#include <cstddef>");
        code.AppendLine("#include <cstdint>");
        code.AppendLine("#include <cstdio>");
        code.AppendLine("#include <cstdlib>");
        code.AppendLine("#include <limits>");
        code.AppendLine("#include <optional>");
        code.AppendLine("#include <type_traits>");
        code.AppendLine("#include <utility>");
        code.AppendLine();

        // Emit extern headers first so extern types can be used inside Lumen struct definitions.
        var externHeaderOnlyDirectives = new Dictionary<string, IReadOnlyList<ExternDirective>>(StringComparer.Ordinal);
        foreach (var abi in activeAbis)
        {
            var dirs = program.ExternDirectives is not null && program.ExternDirectives.TryGetValue(abi, out var d) ? d : [];
            externHeaderOnlyDirectives[abi] = dirs;
            var headerDirs = dirs.Where(x => x.Key == "header").ToArray();
            if (headerDirs.Length > 0)
                activeProviders[abi].EmitHeadersAndDeclarations(code, headerDirs, [], FormatBaseType);
        }
        if (activeAbis.Count > 0)
            code.AppendLine();

        // Emit Lumen struct definitions in topological order.
        for (var sIdx = 0; sIdx < structsOrdered.Count; sIdx++)
        {
            var s = structsOrdered[sIdx];
            code.AppendLine($"struct lumen_s_{sIdx} {{ // {SanitizeComment(s.Name)}");
            for (var fIdx = 0; fIdx < s.Fields.Count; fIdx++)
                code.AppendLine($"  {FormatVarType(s.Fields[fIdx].Type)} f{fIdx}{{}};");
            code.AppendLine("};");
            code.AppendLine();
        }

        // Emit provider declarations/prototypes (after structs so C prototypes can reference Lumen structs).
        foreach (var abi in activeAbis)
        {
            var dirs = externHeaderOnlyDirectives[abi];
            var nonHeaderDirs = dirs.Where(x => x.Key != "header").ToArray();
            var abiFns = program.ExternFunctions?.Where(f => f.Abi == abi).ToArray() ?? [];
            if (nonHeaderDirs.Length > 0 || abiFns.Length > 0)
                activeProviders[abi].EmitHeadersAndDeclarations(code, nonHeaderDirs, abiFns, FormatBaseType);
        }

        EmitRuntimeHelpers(code);

        // Forward-declare all non-main Lumen functions.
        for (var fnIdx = 1; fnIdx < program.Functions.Count; fnIdx++)
        {
            var fn = program.Functions[fnIdx];
            var retCpp = FormatVarType(functionReturnTypes[fnIdx]);
            var paramList = string.Join(", ", Enumerable.Range(0, fn.ParameterCount).Select(p => $"{FormatParamType(fn, p)} p{p}"));
            code.AppendLine($"static {retCpp} lumen_fn_{fnIdx}({paramList});");
        }
        if (program.Functions.Count > 1)
            code.AppendLine();

        // Emit non-main Lumen functions.
        for (var fnIdx = 1; fnIdx < program.Functions.Count; fnIdx++)
            EmitFunction(code, program, fnIdx, functionReturnTypes, activeProviders, FormatBaseType, FormatVarType, FormatParamType);

        // Emit main() with provider init/shutdown lifecycle hooks.
        EmitFunction(code, program, 0, functionReturnTypes, activeProviders, FormatBaseType, FormatVarType, FormatParamType, activeAbis, externHeaderOnlyDirectives);

        return new CppEmitResult(code.ToString(), [], buildOptions);
    }

    private static void EmitFunction(
        StringBuilder code,
        IrProgram program,
        int fnIndex,
        LumenType[] functionReturnTypes,
        Dictionary<string, IExternCodegenProvider> activeProviders,
        Func<LumenType, string> formatBaseType,
        Func<LumenType, string> formatVarType,
        Func<IrFunction, int, string> formatParamType,
        List<string>? activeAbis = null,
        Dictionary<string, IReadOnlyList<ExternDirective>>? externDirectives = null)
    {
        var function = program.Functions[fnIndex];
        var isMain = fnIndex == 0;

        if (isMain)
        {
            code.AppendLine("int main() {");
        }
        else
        {
            var retCpp = formatVarType(functionReturnTypes[fnIndex]);
            var paramList = string.Join(", ", Enumerable.Range(0, function.ParameterCount).Select(p => $"{formatParamType(function, p)} p{p}"));
            code.AppendLine($"static {retCpp} lumen_fn_{fnIndex}({paramList}) {{ // {SanitizeComment(function.Name)}");
        }

        // Emit provider startup and RAII shutdown guard in main().
        if (isMain && activeAbis is { Count: > 0 } && externDirectives is not null)
        {
            var shutdownBody = new StringBuilder();
            for (var i = activeAbis.Count - 1; i >= 0; i--)
            {
                var abi = activeAbis[i];
                activeProviders[abi].EmitProgramShutdown(shutdownBody, externDirectives[abi]);
            }
            foreach (var abi in activeAbis)
                activeProviders[abi].EmitProgramInit(code, externDirectives[abi]);
            if (shutdownBody.Length > 0)
            {
                code.AppendLine("  struct __LumenShutdownGuard {");
                code.AppendLine("    ~__LumenShutdownGuard() {");
                code.Append(shutdownBody);
                code.AppendLine("    }");
                code.AppendLine("  } __lumen_shutdown_guard;");
            }
        }

        // Classify ref-cell registers and jump targets.
        var newRefRegs = new HashSet<int>();
        var fieldRefRegs = new HashSet<int>();
        var jumpTargets = new HashSet<int>();
        foreach (var inst in function.Instructions)
        {
            if (inst.Opcode == Opcode.NewRef)
                newRefRegs.Add(inst.Dst.Index);
            else if (inst.Opcode == Opcode.NewFieldRef)
                fieldRefRegs.Add(inst.Dst.Index);
            else if (inst.Opcode is Opcode.Jump or Opcode.JumpIfFalse)
                jumpTargets.Add((int)inst.Constant);
        }

        bool IsPointerReg(int idx)
        {
            if (idx == 0 && function.HasBorrowedSelf) return true;
            if (newRefRegs.Contains(idx) || fieldRefRegs.Contains(idx)) return true;
            return function.RegisterTypes[idx].IsBorrow;
        }

        static string MoveExpr(string expr, LumenType type) =>
            type.ExternType is { IsOwned: true }
                ? $"std::exchange({expr}, std::nullopt)"
                : $"std::move({expr})";

        // Declare register variables.
        for (var r = 0; r < function.RegisterCount; r++)
        {
            var t = function.RegisterTypes[r];
            if (t.Kind == TypeKind.Void)
                continue;
            if (r < function.ParameterCount)
            {
                var pType = formatParamType(function, r);
                var init = t.NeedsDrop && !(r == 0 && function.HasBorrowedSelf) ? MoveExpr($"p{r}", t) : $"p{r}";
                code.AppendLine($"  {pType} r{r} = {init};");
            }
            else if (newRefRegs.Contains(r))
            {
                var cellType = formatVarType(t);
                code.AppendLine($"  {cellType} r{r}_storage{{}};");
                code.AppendLine($"  {cellType}* r{r} = &r{r}_storage;");
            }
            else if (fieldRefRegs.Contains(r))
            {
                var cellType = formatVarType(t);
                code.AppendLine($"  {cellType}* r{r} = nullptr;");
            }
            else
            {
                var varType = formatVarType(t);
                if (t.IsBorrow)
                    code.AppendLine($"  {varType} r{r} = nullptr;");
                else if (t.IsString)
                    code.AppendLine($"  {varType} r{r} = \"\";");
                else
                    code.AppendLine($"  {varType} r{r}{{}};");
            }
        }

        for (var pc = 0; pc < function.Instructions.Count; pc++)
        {
            if (jumpTargets.Contains(pc))
                code.AppendLine($"L{pc}:;");

            var instruction = function.Instructions[pc];
            var d = $"r{instruction.Dst.Index}";
            var a = $"r{instruction.A.Index}";
            var b = $"r{instruction.B.Index}";
            switch (instruction.Opcode)
            {
                case Opcode.LoadConst:
                    code.AppendLine($"  {d} = {FormatConstant(instruction.Constant, function.RegisterTypes[instruction.Dst.Index], program)};");
                    break;

                case Opcode.Copy:
                {
                    var dstType = function.RegisterTypes[instruction.Dst.Index];
                    var srcType = function.RegisterTypes[instruction.A.Index];
                    var dstPtr = IsPointerReg(instruction.Dst.Index);
                    var srcPtr = IsPointerReg(instruction.A.Index);
                    if (dstPtr && !srcPtr)
                        code.AppendLine($"  {d} = &{a};");
                    else if (!dstPtr && srcPtr)
                        code.AppendLine($"  {d} = *{a};");
                    else if (dstType.NeedsDrop && !dstPtr)
                        code.AppendLine($"  {d} = {MoveExpr(a, dstType)};");
                    else
                        code.AppendLine($"  {d} = {a};");
                    break;
                }

                case Opcode.Neg:
                {
                    var t = function.RegisterTypes[instruction.Dst.Index];
                    if (t.IsFloat)
                        code.AppendLine($"  {d} = -{a};");
                    else
                        code.AppendLine($"  {d} = __lumen_neg<{formatBaseType(t)}>({a});");
                    break;
                }

                case Opcode.Add:
                case Opcode.Sub:
                case Opcode.Mul:
                case Opcode.Div:
                {
                    var t = function.RegisterTypes[instruction.Dst.Index];
                    if (t.IsFloat)
                    {
                        var op = instruction.Opcode switch
                        {
                            Opcode.Add => "+",
                            Opcode.Sub => "-",
                            Opcode.Mul => "*",
                            _ => "/",
                        };
                        code.AppendLine($"  {d} = {a} {op} {b};");
                    }
                    else
                    {
                        var helper = instruction.Opcode switch
                        {
                            Opcode.Add => "__lumen_add",
                            Opcode.Sub => "__lumen_sub",
                            Opcode.Mul => "__lumen_mul",
                            _ => "__lumen_div",
                        };
                        code.AppendLine($"  {d} = {helper}<{formatBaseType(t)}>({a}, {b});");
                    }
                    break;
                }

                case Opcode.Eq:
                case Opcode.Ne:
                case Opcode.Lt:
                case Opcode.Le:
                case Opcode.Gt:
                case Opcode.Ge:
                {
                    var cmpType = function.RegisterTypes[instruction.A.Index];
                    var op = instruction.Opcode switch
                    {
                        Opcode.Eq => "==",
                        Opcode.Ne => "!=",
                        Opcode.Lt => "<",
                        Opcode.Le => "<=",
                        Opcode.Gt => ">",
                        _ => ">=",
                    };
                    if (cmpType.IsString)
                        code.AppendLine($"  {d} = (std::string_view({a}) {op} std::string_view({b}));");
                    else
                        code.AppendLine($"  {d} = ({a} {op} {b});");
                    break;
                }

                case Opcode.Sqrt:
                    code.AppendLine($"  {d} = static_cast<{formatBaseType(function.RegisterTypes[instruction.Dst.Index])}>(std::sqrt({a}));");
                    break;

                case Opcode.Jump:
                    code.AppendLine($"  goto L{instruction.Constant};");
                    break;

                case Opcode.JumpIfFalse:
                    code.AppendLine($"  if (!{a}) goto L{instruction.Constant};");
                    break;

                case Opcode.Print:
                {
                    var printType = function.RegisterTypes[instruction.A.Index];
                    if (printType.IsBool)
                        code.AppendLine($"  std::puts({a} ? \"true\" : \"false\");");
                    else if (printType.IsString)
                        code.AppendLine($"  std::puts({a});");
                    else if (printType.IsFloat)
                        code.AppendLine($"  std::printf(\"%g\\n\", static_cast<double>({a}));");
                    else if (printType.IsInteger && !printType.Signed)
                        code.AppendLine($"  std::printf(\"%llu\\n\", static_cast<unsigned long long>({a}));");
                    else
                        code.AppendLine($"  std::printf(\"%lld\\n\", static_cast<long long>({a}));");
                    break;
                }

                case Opcode.Call:
                {
                    var calleeIdx = (int)instruction.Constant;
                    var callee = program.Functions[calleeIdx];
                    var argExprs = new List<string>(instruction.Args?.Count ?? 0);
                    if (instruction.Args is { Count: > 0 } argRegs)
                    {
                        for (var idx = 0; idx < argRegs.Count; idx++)
                        {
                            var argIdx = argRegs[idx].Index;
                            var argType = function.RegisterTypes[argIdx];
                            var paramType = callee.RegisterTypes[idx];
                            var argPtr = IsPointerReg(argIdx);
                            var paramWantsPtr = (idx == 0 && callee.HasBorrowedSelf) || paramType.IsBorrow;
                            if (paramWantsPtr && !argPtr)
                                argExprs.Add($"&r{argIdx}");
                            else if (!paramWantsPtr && argPtr)
                                argExprs.Add($"*r{argIdx}");
                            else if (argType.NeedsDrop && !argPtr)
                                argExprs.Add(MoveExpr($"r{argIdx}", argType));
                            else
                                argExprs.Add($"r{argIdx}");
                        }
                    }
                    var callExpr = $"lumen_fn_{calleeIdx}({string.Join(", ", argExprs)})";
                    if (functionReturnTypes[calleeIdx].Kind == TypeKind.Void)
                        code.AppendLine($"  {callExpr};");
                    else
                        code.AppendLine($"  {d} = {callExpr};");
                    break;
                }

                case Opcode.CallExtern:
                {
                    var extFn = program.ExternFunctions![(int)instruction.Constant];
                    var provider = activeProviders[extFn.Abi];
                    var extArgs = new List<ExternCallArg>(extFn.ParameterTypes.Count);
                    for (var idx = 0; idx < extFn.ParameterTypes.Count; idx++)
                    {
                        var argIdx = instruction.Args![idx].Index;
                        var paramType = extFn.ParameterTypes[idx];
                        var argPtr = IsPointerReg(argIdx);
                        string argExpr;
                        if (paramType.IsBorrow && !argPtr)
                            argExpr = $"&r{argIdx}";
                        else if (!paramType.IsBorrow && argPtr)
                            argExpr = $"(*r{argIdx})";
                        else
                            argExpr = $"r{argIdx}";
                        if (paramType.IsBorrow && paramType.InnerType is { IsExtern: true })
                            argExpr = $"(*{argExpr})";
                        extArgs.Add(new ExternCallArg(argExpr, paramType));
                    }
                    var dstVar = extFn.ReturnType.Kind == TypeKind.Void ? null : d;
                    provider.EmitCall(code, extFn, dstVar, extArgs, formatBaseType);
                    break;
                }

                case Opcode.Ret:
                {
                    var retType = function.RegisterTypes[instruction.A.Index];
                    if (isMain)
                        code.AppendLine("  return 0;");
                    else if (retType.NeedsDrop && !IsPointerReg(instruction.A.Index))
                        code.AppendLine($"  return {MoveExpr(a, retType)};");
                    else
                        code.AppendLine($"  return {a};");
                    break;
                }

                case Opcode.RetVoid:
                    code.AppendLine(isMain ? "  return 0;" : "  return;");
                    break;

                case Opcode.NewStruct:
                    code.AppendLine($"  {d} = {formatVarType(function.RegisterTypes[instruction.Dst.Index])}{{}};");
                    break;

                case Opcode.LoadField:
                {
                    var access = IsPointerReg(instruction.A.Index) ? $"{a}->f{instruction.Constant}" : $"{a}.f{instruction.Constant}";
                    var fieldType = function.RegisterTypes[instruction.Dst.Index];
                    code.AppendLine(fieldType.NeedsDrop ? $"  {d} = {MoveExpr(access, fieldType)};" : $"  {d} = {access};");
                    break;
                }

                case Opcode.StoreField:
                {
                    var access = IsPointerReg(instruction.A.Index) ? $"{a}->f{instruction.Constant}" : $"{a}.f{instruction.Constant}";
                    var valType = function.RegisterTypes[instruction.B.Index];
                    code.AppendLine(valType.NeedsDrop ? $"  {access} = {MoveExpr(b, valType)};" : $"  {access} = {b};");
                    break;
                }

                case Opcode.CopyStruct:
                    code.AppendLine(IsPointerReg(instruction.A.Index) ? $"  {d} = *{a};" : $"  {d} = {a};");
                    break;

                case Opcode.NewRef:
                {
                    var valType = function.RegisterTypes[instruction.A.Index];
                    code.AppendLine(valType.NeedsDrop ? $"  *{d} = {MoveExpr(a, valType)};" : $"  *{d} = {a};");
                    break;
                }

                case Opcode.NewFieldRef:
                {
                    var access = IsPointerReg(instruction.A.Index) ? $"{a}->f{instruction.Constant}" : $"{a}.f{instruction.Constant}";
                    code.AppendLine($"  {d} = &({access});");
                    break;
                }

                case Opcode.LoadRef:
                {
                    var dstType = function.RegisterTypes[instruction.Dst.Index];
                    code.AppendLine(dstType.NeedsDrop ? $"  {d} = {MoveExpr($"*{a}", dstType)};" : $"  {d} = *{a};");
                    break;
                }

                case Opcode.StoreRef:
                {
                    var valType = function.RegisterTypes[instruction.B.Index];
                    code.AppendLine(valType.NeedsDrop ? $"  *{a} = {MoveExpr(b, valType)};" : $"  *{a} = {b};");
                    break;
                }

                case Opcode.StoreArena:
                {
                    var valType = function.RegisterTypes[instruction.B.Index];
                    EmitDropExpr(code, program, valType, $"(*{a})", activeProviders, isPointer: false);
                    code.AppendLine(valType.NeedsDrop ? $"  *{a} = {MoveExpr(b, valType)};" : $"  *{a} = {b};");
                    break;
                }

                case Opcode.Drop:
                    EmitDropExpr(code, program, function.RegisterTypes[instruction.A.Index], a, activeProviders, IsPointerReg(instruction.A.Index));
                    break;
            }
        }

        if (jumpTargets.Contains(function.Instructions.Count))
            code.AppendLine($"L{function.Instructions.Count}:;");

        if (isMain)
            code.AppendLine("  return 0;");
        code.AppendLine("}");
        code.AppendLine();
    }

    private static void EmitDropExpr(
        StringBuilder code,
        IrProgram program,
        LumenType type,
        string expr,
        Dictionary<string, IExternCodegenProvider> activeProviders,
        bool isPointer)
    {
        if (type.ExternType is { IsOwned: true } ext)
        {
            var target = isPointer ? $"(*{expr})" : expr;
            activeProviders[ext.Abi].EmitDrop(code, ext, target);
            return;
        }
        if (type.Struct is { } s)
        {
            if (program.Destructors?.TryGetValue(type, out var dtorIdx) == true)
            {
                var ptrExpr = isPointer ? expr : $"&{expr}";
                code.AppendLine($"  lumen_fn_{dtorIdx}({ptrExpr});");
            }
            for (var f = s.Fields.Count - 1; f >= 0; f--)
            {
                if (s.Fields[f].Type.NeedsDrop)
                {
                    var fieldExpr = isPointer ? $"{expr}->f{f}" : $"{expr}.f{f}";
                    EmitDropExpr(code, program, s.Fields[f].Type, fieldExpr, activeProviders, isPointer: false);
                }
            }
        }
    }

    private static void EmitRuntimeHelpers(StringBuilder code)
    {
        code.AppendLine("#include <string_view>");
        code.AppendLine("""
            [[noreturn]] static void __lumen_overflow() {
              std::fputs("LUM2001: Integer overflow.\n", stderr);
              std::exit(1);
            }

            [[noreturn]] static void __lumen_divzero() {
              std::fputs("LUM2002: Division by zero.\n", stderr);
              std::exit(1);
            }

            template <typename T>
            static T __lumen_neg(T a) {
              if constexpr (std::is_signed_v<T>) {
                if (a == std::numeric_limits<T>::min()) __lumen_overflow();
                return static_cast<T>(-a);
              } else {
                if (a != 0) __lumen_overflow();
                return static_cast<T>(0);
              }
            }

            template <typename T>
            static T __lumen_add(T a, T b) {
              if constexpr (std::is_signed_v<T>) {
                if ((b > 0 && a > std::numeric_limits<T>::max() - b) ||
                    (b < 0 && a < std::numeric_limits<T>::min() - b)) __lumen_overflow();
              } else {
                if (a > std::numeric_limits<T>::max() - b) __lumen_overflow();
              }
              return static_cast<T>(a + b);
            }

            template <typename T>
            static T __lumen_sub(T a, T b) {
              if constexpr (std::is_signed_v<T>) {
                if ((b < 0 && a > std::numeric_limits<T>::max() + b) ||
                    (b > 0 && a < std::numeric_limits<T>::min() + b)) __lumen_overflow();
              } else {
                if (a < b) __lumen_overflow();
              }
              return static_cast<T>(a - b);
            }

            template <typename T>
            static T __lumen_mul(T a, T b) {
              if (a == 0 || b == 0) return static_cast<T>(0);
              if constexpr (std::is_signed_v<T>) {
                if (a > 0) {
                  if (b > 0 ? (a > std::numeric_limits<T>::max() / b)
                            : (b < std::numeric_limits<T>::min() / a)) __lumen_overflow();
                } else {
                  if (b > 0 ? (a < std::numeric_limits<T>::min() / b)
                            : (a != 0 && b < std::numeric_limits<T>::max() / a)) __lumen_overflow();
                }
              } else {
                if (a > std::numeric_limits<T>::max() / b) __lumen_overflow();
              }
              return static_cast<T>(a * b);
            }

            template <typename T>
            static T __lumen_div(T a, T b) {
              if (b == 0) __lumen_divzero();
              if constexpr (std::is_signed_v<T>) {
                if (a == std::numeric_limits<T>::min() && b == static_cast<T>(-1)) __lumen_overflow();
              }
              return static_cast<T>(a / b);
            }
            """);
        code.AppendLine();
    }

    private static string FormatConstant(long raw, LumenType type, IrProgram program)
    {
        if (type.IsBool)
            return raw != 0 ? "true" : "false";
        if (type.IsString)
            return EscapeCppString(program.Strings[(int)raw]);
        if (type.IsFloat)
        {
            var d = BitConverter.Int64BitsToDouble(raw);
            if (double.IsNaN(d)) return "std::numeric_limits<double>::quiet_NaN()";
            if (double.IsPositiveInfinity(d)) return "std::numeric_limits<double>::infinity()";
            if (double.IsNegativeInfinity(d)) return "-std::numeric_limits<double>::infinity()";
            var text = d.ToString("R", CultureInfo.InvariantCulture);
            if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e'))
                text += ".0";
            return type.Bits == 32 ? $"{text}f" : text;
        }
        if (type.IsInteger && !type.Signed)
            return $"{unchecked((ulong)raw).ToString(CultureInfo.InvariantCulture)}ULL";
        if (raw == long.MinValue)
            return "std::numeric_limits<std::int64_t>::min()";
        return $"{raw.ToString(CultureInfo.InvariantCulture)}LL";
    }

    private static string EscapeCppString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (var ch in s)
        {
            sb.Append(ch switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\0' => "\\0",
                _ => ch.ToString(),
            });
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static string SanitizeComment(string name) =>
        name.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);

    private static bool IsSupportedOpcode(Opcode opcode) => opcode is
        Opcode.LoadConst or Opcode.Copy or
        Opcode.Neg or Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.Div or
        Opcode.Eq or Opcode.Ne or Opcode.Lt or Opcode.Le or Opcode.Gt or Opcode.Ge or
        Opcode.Jump or Opcode.JumpIfFalse or
        Opcode.Sqrt or Opcode.Print or
        Opcode.Call or Opcode.CallExtern or Opcode.Ret or Opcode.RetVoid or
        Opcode.NewStruct or Opcode.LoadField or Opcode.StoreField or Opcode.CopyStruct or
        Opcode.NewRef or Opcode.LoadRef or Opcode.StoreRef or Opcode.StoreArena or Opcode.NewFieldRef or
        Opcode.Drop;

    private static CppEmitResult Unsupported(string feature, TextSpan span) =>
        new(null, [new Diagnostic("LUM3001", $"C++ backend does not yet support {feature}.", DiagnosticSeverity.Error, span)]);
}
