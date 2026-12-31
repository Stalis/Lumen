using System.Globalization;
using Lumen.Parser;
using Lumen.Parser.Syntax;

namespace Lumen.Semantics;

public sealed record AnalysisResult(TypedProgram? Program, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Program is not null;
}

/// <summary>
/// Resolves names and types. Semantics are provisional (docs/language/types-and-control-flow.md): literals take their type from
/// context and default to i32/f64, there are no implicit conversions, functions are top-level and hoisted,
/// no shadowing, print is the only built-in.
/// </summary>
public static class SemanticAnalyzer
{
    public const string UnknownName = "LUM1001";
    public const string DuplicateName = "LUM1002";
    public const string UnknownFunction = "LUM1003";
    public const string WrongArgumentCount = "LUM1004";
    public const string LiteralOutOfRange = "LUM1005";
    public const string BuiltinNameReserved = "LUM1006";
    public const string NoValue = "LUM1007";
    public const string UnknownType = "LUM1008";
    public const string MissingReturn = "LUM1010";
    public const string ReturnOutsideFunction = "LUM1011";
    public const string NestedFunction = "LUM1012";
    public const string ReturnValueMismatch = "LUM1013";
    public const string ControlFlowOutsideLoop = "LUM1014";
    public const string TryOutsideErrorFunction = "LUM1015";
    public const string UnknownField = "LUM1030";
    public const string UnknownMethod = "LUM1031";
    public const string WrongFieldCount = "LUM1032";
    public const string NotAssignable = "LUM1033";
    public const string StaticMisuse = "LUM1034";
    public const string StructNotSupported = "LUM1035";
    public const string DuplicateMember = "LUM1036";
    public const string SelfOutsideMethod = "LUM1037";
    public const string TypeMismatch = "LUM1020";
    public const string OperandMismatch = "LUM1021";
    public const string NegateUnsigned = "LUM1022";
    public const string InvalidImport = "LUM1040";
    public const string ConstViolation = "LUM1041";
    public const string InferenceCycle = "LUM1042";
    public const string InvalidConstructor = "LUM1043";
    public const string ComptimeError = "LUM1050";
    public const string ComptimeDepthExceeded = "LUM1051";
    public const string InvalidDestructor = "LUM1060";
    public const string UseAfterMove = "LUM1061";
    public const string CannotMove = "LUM1062";
    public const string BorrowError = "LUM1063";
    public const string BorrowViolation = "LUM1064";
    public const string TestError = "LUM1070";
    public const string ExternError = "LUM1080";
    public const string ExternTypeError = "LUM1081";

    private const string PrintName = "print";
    private const string AssertName = "assert";
    private const string ErrorName = "error";

    private static readonly HashSet<string> TestOnlyBuiltinNames = new(StringComparer.Ordinal)
    {
        "check",
        "require",
        "checkFalse",
        "requireFalse",
        "checkEq",
        "requireEq",
        "checkNe",
        "requireNe",
        "checkApprox",
        "requireApprox",
        "checkThrows",
        "requireThrows",
        "checkThrowsAs",
        "requireThrowsAs",
        "checkThrowsNot",
        "requireThrowsNot",
        "checkNothrow",
        "requireNothrow",
    };

    private static bool IsReservedBuiltin(string name) =>
        name is PrintName or AssertName or ErrorName;

    /// <summary>ParameterTypes excludes the receiver; SelfType is set for instance methods.</summary>
    private sealed record Signature(
        int Index,
        string Name,
        FunctionDeclaration Declaration,
        IReadOnlyList<LumenType> ParameterTypes,
        LumenType ReturnType,
        LumenType? SelfType = null,
        bool IsConst = false,
        LumenType? ConstructorType = null,
        IReadOnlyDictionary<string, ComptimeValue>? ComptimeEnv = null,
        bool IsComptime = false,
        HashSet<int>? InferredBorrowParams = null,
        bool MovesSelf = false);

    private sealed record GenericFunctionTemplate(
        string Name,
        FunctionDeclaration Declaration,
        LumenType? SelfType,
        bool IsConst,
        IReadOnlyDictionary<string, ComptimeValue>? BaseEnv,
        bool MovesSelf = false);

    private sealed record GenericExternTemplate(
        string Name,
        string Abi,
        ExternFunctionDeclaration Declaration,
        IReadOnlyList<ExternDirective> Directives,
        IExternSemanticsProvider Provider);

    public static AnalysisResult Analyze(
        ProgramSyntax program,
        IComptimeExecutor? comptimeExecutor = null,
        IReadOnlyDictionary<string, string>? moduleFilePaths = null,
        ExternSemanticsRegistry? externRegistry = null)
    {
        var registry = externRegistry ?? ExternSemanticsRegistry.Default;
        var diagnostics = new List<Diagnostic>();
        string? currentFilePath = null;
        string? FilePathFor(string? name) => ResolveModuleFilePath(name, moduleFilePaths) ?? currentFilePath;
        string? SwapFilePath(string? next)
        {
            var prev = currentFilePath;
            currentFilePath = next;
            return prev;
        }
        const int maxGenericInstantiationDepth = 64;
        const int maxGenericInstantiations = 512;

        var signatures = new Dictionary<string, Signature>(StringComparer.Ordinal);
        var genericFunctions = new Dictionary<string, GenericFunctionTemplate>(StringComparer.Ordinal);
        var genericMethods = new Dictionary<string, GenericFunctionTemplate>(StringComparer.Ordinal);
        var genericInstances = new Dictionary<string, Signature>(StringComparer.Ordinal);
        var externFunctions = new Dictionary<string, ExternFunctionInfo>(StringComparer.Ordinal);
        var genericExternFunctions = new Dictionary<string, GenericExternTemplate>(StringComparer.Ordinal);
        var genericExternInstances = new Dictionary<string, ExternFunctionInfo>(StringComparer.Ordinal);
        var orderedExternFunctions = new List<ExternFunctionInfo>();
        var externTypes = new List<ExternTypeInfo>();
        var externDirectives = new Dictionary<string, List<ExternDirective>>(StringComparer.Ordinal);
        var validExternBlocks = new List<(ExternBlockDeclaration Block, IExternSemanticsProvider Provider, List<ExternDirective> Directives)>();
        var genericInstantiationDepth = 0;
        var allOwnershipDecisions = new List<OwnershipDecision>();
        var inferredParamModes = new Dictionary<int, OwnershipMode[]>();
        var nameToSigIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var ordered = new List<Signature>();
        var compiled = new List<TypedFunction?>();
        var pendingCompile = new Queue<int>();
        var queuedForCompile = new HashSet<int>();
        var comptimeFunctions = new Dictionary<string, FunctionDeclaration>(StringComparer.Ordinal);
        var pendingImplements = new List<(StructInfo Info, IReadOnlyList<InterfaceReference> Implements, IReadOnlyDictionary<string, ComptimeValue>? Env)>();
        var topLevelComptimeEnv = new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);
        var structs = DeclareTypes(program, diagnostics, moduleFilePaths, out var declaredStructs, out var declaredInterfaces, out var declaredErrorSets, out var otherConsts, out var types);
        var pendingConsts = otherConsts.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var evaluatingConsts = new HashSet<string>(StringComparer.Ordinal);
        var evaluatedConsts = new HashSet<string>(StringComparer.Ordinal);

        int AddSignature(Signature signature)
        {
            var idx = ordered.Count;
            signature = signature with { Index = idx };
            ordered.Add(signature);
            compiled.Add(null);
            signatures[signature.Name] = signature;
            nameToSigIndex[signature.Name] = idx;
            return idx;
        }

        Signature ApplyInferredBorrows(int sigIndex, OwnershipMode[] modes, bool[] flags)
        {
            inferredParamModes[sigIndex] = modes;
            var sig = ordered[sigIndex];
            HashSet<int>? inferredBorrows = null;
            LumenType[]? updatedParams = null;
            for (var p = 0; p < sig.ParameterTypes.Count; p++)
            {
                if (!flags[p] || modes[p] == OwnershipMode.Owned)
                    continue;
                updatedParams ??= [.. sig.ParameterTypes];
                updatedParams[p] = LumenType.Borrow(sig.ParameterTypes[p], modes[p] == OwnershipMode.BorrowMut);
                inferredBorrows ??= [];
                inferredBorrows.Add(p);
            }
            if (updatedParams is not null)
            {
                sig = sig with { ParameterTypes = updatedParams, InferredBorrowParams = inferredBorrows };
                ordered[sigIndex] = sig;
                signatures[sig.Name] = sig;
            }
            return sig;
        }

        void EnqueueCompile(int signatureIndex)
        {
            if (queuedForCompile.Add(signatureIndex))
                pendingCompile.Enqueue(signatureIndex);
        }

        var hasMath = false;
        var hasMem = false;
        foreach (var import in program.Statements.OfType<ImportDeclaration>())
        {
            if (import.Module == "std" && import.Name == "math" && !hasMath)
                hasMath = true;
            else if (import.Module == "std" && import.Name == "mem" && !hasMem)
                hasMem = true;
            else
                Report(diagnostics, InvalidImport, $"Unknown or duplicate import '{import.Module}:{import.Name}'.", import.Span);
        }
        ErrorSetInfo? allocErrorSet = null;
        if (hasMath)
        {
            foreach (var declaration in program.Statements.OfType<ConstStatement>().Where(c => c.Name == "sqrt"))
                Report(diagnostics, DuplicateName, "'sqrt' is imported and cannot be declared.", declaration.Span, filePath: FilePathFor(declaration.Name));
        }
        if (hasMem)
        {
            allocErrorSet = new ErrorSetInfo("AllocError");
            allocErrorSet.Tags.Add("OutOfMemory");
            if (!types.TryAdd("AllocError", allocErrorSet.Type))
                Report(diagnostics, DuplicateName, "'AllocError' is imported and cannot be declared.", default);
            foreach (var declaration in program.Statements.OfType<ConstStatement>().Where(c => c.Name is "alloc" or "allocBuffer" or "emptyBuffer" or "AllocError" or "UninitSlot" or "Slot" or "RawBuffer"))
                Report(diagnostics, DuplicateName, $"'{declaration.Name}' is imported and cannot be declared.", declaration.Span, filePath: FilePathFor(declaration.Name));
        }

        // Collect extern blocks: validate ABIs, directives, and register opaque extern types before resolving structs/functions.
        var pendingExternValidation = new List<(ExternFunctionInfo Info, IExternSemanticsProvider Provider, TextSpan Span, string? FilePath)>();
        foreach (var block in program.Statements.OfType<ExternBlockDeclaration>())
        {
            var blockFilePath = block.Types.Count > 0
                ? FilePathFor(block.Types[0].Name)
                : block.Functions.Count > 0
                    ? FilePathFor(block.Functions[0].Name)
                    : currentFilePath;
            var prevFilePath = SwapFilePath(blockFilePath);
            try
            {
                if (!registry.TryGet(block.Abi, out var provider))
                {
                    Report(diagnostics, ExternError, $"Unknown extern ABI '{block.Abi}'.", block.Span, filePath: currentFilePath);
                    continue;
                }

                var blockDirs = new List<ExternDirective>(block.Directives.Count);
                if (!externDirectives.TryGetValue(block.Abi, out var abiDirs))
                {
                    abiDirs = [];
                    externDirectives[block.Abi] = abiDirs;
                }
                foreach (var dirSyntax in block.Directives)
                {
                    var dir = new ExternDirective(dirSyntax.Key, dirSyntax.Value, dirSyntax.Span);
                    provider.ValidateDirective(dir, (code, msg, sp) => Report(diagnostics, code, msg, sp, filePath: currentFilePath));
                    blockDirs.Add(dir);
                    if (!abiDirs.Any(d => d.Key == dir.Key && d.Value == dir.Value))
                        abiDirs.Add(dir);
                }

                foreach (var extTypeDecl in block.Types)
                {
                    var typeFilePath = FilePathFor(extTypeDecl.Name);
                    if (IsReservedBuiltin(extTypeDecl.Name))
                    {
                        Report(diagnostics, BuiltinNameReserved, $"'{extTypeDecl.Name}' is a built-in and cannot be declared.", extTypeDecl.Span, filePath: typeFilePath);
                        continue;
                    }
                    if (types.ContainsKey(extTypeDecl.Name) || LumenType.TryParse(extTypeDecl.Name) is not null || pendingConsts.ContainsKey(extTypeDecl.Name))
                    {
                        Report(diagnostics, DuplicateName, $"'{extTypeDecl.Name}' is already declared.", extTypeDecl.Span, filePath: typeFilePath);
                        continue;
                    }
                    var extType = new ExternTypeInfo(extTypeDecl.Name, block.Abi, extTypeDecl.NativeName ?? extTypeDecl.Name, extTypeDecl.IsOwned, blockDirs);
                    provider.ValidateType(extType, extTypeDecl.Span, (code, msg, sp) => Report(diagnostics, code, msg, sp, filePath: typeFilePath));
                    types.Add(extTypeDecl.Name, extType.Type);
                    externTypes.Add(extType);
                }

                validExternBlocks.Add((block, provider, blockDirs));
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        // Collect comptime functions before resolving fields and signatures so type positions can call them.
        foreach (var declaration in program.Statements.OfType<FunctionDeclaration>().Where(f => f.IsComptime))
        {
            var declFilePath = FilePathFor(declaration.Name);
            if (IsReservedBuiltin(declaration.Name) || hasMath && declaration.Name == "sqrt"
                || hasMem && declaration.Name is "alloc" or "allocBuffer" or "emptyBuffer" or "AllocError" or "UninitSlot" or "Slot" or "RawBuffer")
            {
                Report(diagnostics, BuiltinNameReserved, $"'{declaration.Name}' is a built-in and cannot be declared.", declaration.Span, filePath: declFilePath);
                continue;
            }
            if (comptimeFunctions.ContainsKey(declaration.Name) || types.ContainsKey(declaration.Name) || LumenType.TryParse(declaration.Name) is not null)
            {
                Report(diagnostics, DuplicateName, $"'{declaration.Name}' is already declared.", declaration.Span, filePath: declFilePath);
                continue;
            }
            comptimeFunctions[declaration.Name] = declaration;
        }

        ComptimeContext comptime = null!;

        void RegisterStructMethods(
            string structName,
            StructInfo info,
            IReadOnlyList<MethodDeclaration> methods,
            IReadOnlyDictionary<string, ComptimeValue>? env)
        {
            var prevFilePath = SwapFilePath(FilePathFor(structName));
            try
            {
                foreach (var method in methods)
                {
                    var function = method.Function;
                    var isConstructor = function.Name == "construct" && function.Initializers is { Count: > 0 };
                    if (function.Name == "construct" && !isConstructor)
                        Report(diagnostics, InvalidConstructor, "A construct method requires an initializer list.", method.Span, filePath: currentFilePath);
                    if (isConstructor && (method.IsStatic || function.ReturnType is not null || function.ExpressionBody is not null))
                        Report(diagnostics, InvalidConstructor, "A constructor must be an instance block method without a return annotation.", method.Span, filePath: currentFilePath);
                    if (method.IsConst && (method.IsStatic || function.Name == "construct"))
                        Report(diagnostics, ConstViolation, "'const' requires a non-constructor instance method.", method.Span, filePath: currentFilePath);
                    if (method.MovesSelf && (method.IsStatic || method.IsConst || isConstructor || function.Name == "deinit"))
                        Report(diagnostics, InvalidDestructor, "'move self' is only allowed on non-static, non-const instance methods.", method.Span, filePath: currentFilePath);
                    if (function.Name == "deinit" && (method.IsStatic || method.IsConst || function.Parameters.Count > 0 || function.ReturnType is not null || function.ExpressionBody is not null || function.Initializers is { Count: > 0 }))
                        Report(diagnostics, InvalidDestructor, "'deinit' must be a non-static, non-const instance block method with no parameters and no return type.", method.Span, filePath: currentFilePath);
                    if (info.Methods.ContainsKey(function.Name))
                    {
                        Report(diagnostics, DuplicateMember, $"'{structName}.{function.Name}' is already declared.", method.Span, filePath: currentFilePath);
                        continue;
                    }

                    var qualified = $"{structName}.{function.Name}";
                    if (function.Parameters.Any(p => p.IsComptime))
                    {
                        if (isConstructor || function.Name == "deinit")
                        {
                            Report(diagnostics, ComptimeError, $"'{function.Name}' cannot have comptime parameters.", method.Span, filePath: currentFilePath);
                            continue;
                        }
                        genericMethods[qualified] = new GenericFunctionTemplate(
                            qualified, function, method.IsStatic ? null : info.Type, method.IsConst, env, method.MovesSelf);
                        info.Methods[function.Name] = new StructMethod(function.Name, method.IsStatic, -1, method.IsPublic, method.IsConst, method.MovesSelf);
                        continue;
                    }

                    var parameterTypes = function.Parameters
                        .Select(p => comptime.ResolveType(p.Type, env))
                        .ToArray();
                    var returnType = isConstructor ? info.Type : function.ReturnType is null
                        ? LumenType.Void
                        : comptime.ResolveType(function.ReturnType, env);

                    var signature = new Signature(
                        ordered.Count, qualified, function, parameterTypes, returnType,
                        method.IsStatic || isConstructor ? null : info.Type, method.IsConst,
                        isConstructor ? info.Type : null, env, MovesSelf: method.MovesSelf);
                    var methodIndex = AddSignature(signature);
                    info.Methods[function.Name] = new StructMethod(function.Name, method.IsStatic || isConstructor, methodIndex, method.IsPublic, method.IsConst, method.MovesSelf);
                }
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        void RegisterStructFields(StructInfo info, IReadOnlyList<FieldDeclaration> fields, IReadOnlyDictionary<string, ComptimeValue>? env)
        {
            var prevFilePath = SwapFilePath(FilePathFor(info.Name));
            try
            {
                foreach (var field in fields)
                {
                    if (info.FieldIndex(field.Name) >= 0)
                    {
                        Report(diagnostics, DuplicateMember, $"Field '{field.Name}' is already declared.", field.Span, filePath: currentFilePath);
                        continue;
                    }

                    var type = comptime.ResolveType(field.Type, env);
                    if (type.IsInterface || type.IsErrorUnion || type.IsBorrow)
                    {
                        Report(diagnostics, StructNotSupported, "Struct fields cannot have interface, error union, or borrow types.", field.Span, filePath: currentFilePath);
                        type = LumenType.Error;
                    }

                    info.Fields.Add(new StructField(field.Name, type));
                }
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        void CheckStructCycles(StructInfo info, TextSpan span)
        {
            foreach (var field in info.Fields)
            {
                if (HasCyclicLayout(field.Type, info, []))
                {
                    Report(diagnostics, StructNotSupported, $"Struct '{info.Name}' has a cyclic value layout with infinite size.", span, filePath: FilePathFor(info.Name));
                    return;
                }
            }
        }

        void RegisterInterfaceMethods(InterfaceInfo info, IReadOnlyList<InterfaceMethodSignature> methods, IReadOnlyDictionary<string, ComptimeValue>? env)
        {
            var prevFilePath = SwapFilePath(FilePathFor(info.Name));
            try
            {
                foreach (var method in methods)
                {
                    if (info.Methods.ContainsKey(method.Name))
                    {
                        Report(diagnostics, DuplicateMember, $"'{info.Name}.{method.Name}' is already declared.", method.Span, filePath: currentFilePath);
                        continue;
                    }
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var parameter in method.Parameters)
                    {
                        if (parameter.IsComptime)
                            Report(diagnostics, ComptimeError, "Interface methods cannot have comptime parameters.", parameter.Span, filePath: currentFilePath);
                        if (!names.Add(parameter.Name))
                            Report(diagnostics, DuplicateName, $"'{parameter.Name}' is already declared.", parameter.Span, filePath: currentFilePath);
                    }
                    var parameters = method.Parameters.Select(p => comptime.ResolveType(p.Type, env)).ToArray();
                    var result = method.ReturnType is null ? LumenType.Void : comptime.ResolveType(method.ReturnType, env);
                    info.Methods.Add(method.Name, new InterfaceMethod(method.Name, parameters, result, method.IsConst));
                }
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        (Signature Signature, IReadOnlyList<Expression> RuntimeArgs)? InstantiateGeneric(
            GenericFunctionTemplate template,
            IReadOnlyList<Expression> callArgs,
            IReadOnlyDictionary<string, ComptimeValue>? callerEnv,
            TextSpan callSpan,
            Func<Expression, LumenType?> inferArgType)
        {
            if (genericInstantiationDepth >= maxGenericInstantiationDepth)
            {
                Report(diagnostics, ComptimeError,
                    $"Maximum generic instantiation depth ({maxGenericInstantiationDepth}) exceeded while instantiating '{template.Name}'.",
                    callSpan, filePath: currentFilePath);
                return null;
            }

            genericInstantiationDepth++;
            try
            {
                var allParams = template.Declaration.Parameters;
                var comptimeParams = allParams.Where(p => p.IsComptime).ToList();
                var runtimeParams = allParams.Where(p => !p.IsComptime).ToList();

                var instanceEnv = template.BaseEnv is null
                    ? new Dictionary<string, ComptimeValue>(StringComparer.Ordinal)
                    : new Dictionary<string, ComptimeValue>(template.BaseEnv, StringComparer.Ordinal);
                var comptimeValues = new List<ComptimeValue>(comptimeParams.Count);
                List<Expression> runtimeArgs;

                var templateFilePath = FilePathFor(template.Name);
                if (callArgs.Count == allParams.Count)
                {
                    runtimeArgs = new List<Expression>(runtimeParams.Count);
                    for (var i = 0; i < allParams.Count; i++)
                    {
                        var p = allParams[i];
                        if (p.IsComptime)
                        {
                            LumenType pType;
                            var prevFilePath = SwapFilePath(templateFilePath);
                            try
                            {
                                pType = comptime.ResolveType(p.Type, instanceEnv, allowMetaType: true);
                            }
                            finally
                            {
                                SwapFilePath(prevFilePath);
                            }
                            if (pType.Kind == TypeKind.Error)
                                return null;
                            var value = comptime.EvaluateValue(callArgs[i], callerEnv, pType);
                            if (value is null)
                                return null;
                            if (!instanceEnv.TryAdd(p.Name, value))
                            {
                                Report(diagnostics, DuplicateName, $"'{p.Name}' is already declared.", p.Span, filePath: templateFilePath);
                                return null;
                            }
                            comptimeValues.Add(value);
                        }
                        else
                        {
                            runtimeArgs.Add(callArgs[i]);
                        }
                    }
                }
                else if (callArgs.Count == runtimeParams.Count)
                {
                    runtimeArgs = [.. callArgs];
                    var comptimeParamMap = comptimeParams.ToDictionary(p => p.Name, StringComparer.Ordinal);
                    var inferred = new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);

                    bool MatchTypePattern(TypeSyntax pattern, LumenType actual)
                    {
                        switch (pattern)
                        {
                            case NamedTypeSyntax n when comptimeParamMap.ContainsKey(n.Name):
                                var candidate = new ComptimeValue.TypeValue(actual);
                                if (inferred.TryGetValue(n.Name, out var prev))
                                    return prev is ComptimeValue.TypeValue pt && pt.Value == actual;
                                inferred[n.Name] = candidate;
                                return true;
                            case BorrowTypeSyntax b when actual.IsBorrow && actual.InnerType is { } bInner:
                                return MatchTypePattern(b.Target, bInner);
                            case RcTypeSyntax rc when actual.IsRc && actual.InnerType is { } rInner:
                                return MatchTypePattern(rc.Target, rInner);
                            case ArrayTypeSyntax arr when actual.IsArray && actual.ElementType is { } elem:
                                if (arr.Length is NameExpression lenName && comptimeParamMap.ContainsKey(lenName.Name))
                                {
                                    var lenVal = new ComptimeValue.IntValue(actual.ArrayLength, LumenType.Usize);
                                    if (inferred.TryGetValue(lenName.Name, out var prevLen))
                                    {
                                        if (prevLen is not ComptimeValue.IntValue pi || pi.Value != actual.ArrayLength)
                                            return false;
                                    }
                                    else
                                        inferred[lenName.Name] = lenVal;
                                }
                                return MatchTypePattern(arr.Element, elem);
                            default:
                                return true;
                        }
                    }

                    for (var i = 0; i < runtimeParams.Count; i++)
                    {
                        var argType = inferArgType(runtimeArgs[i]);
                        if (argType is null || argType.Kind == TypeKind.Error)
                            return null;
                        if (!MatchTypePattern(runtimeParams[i].Type, argType))
                        {
                            Report(diagnostics, TypeMismatch, $"Conflicting inferred comptime arguments for '{template.Name}'.", callSpan);
                            return null;
                        }
                    }

                    foreach (var p in comptimeParams)
                    {
                        if (!inferred.TryGetValue(p.Name, out var value))
                        {
                            Report(diagnostics, WrongArgumentCount,
                                $"Cannot infer comptime parameter '{p.Name}' of '{template.Name}'; pass it explicitly.",
                                callSpan);
                            return null;
                        }
                        instanceEnv[p.Name] = value;
                        comptimeValues.Add(value);
                    }
                }
                else
                {
                    Report(diagnostics, WrongArgumentCount,
                        $"'{template.Name}' takes {allParams.Count} argument(s) (or {runtimeParams.Count} when comptime parameters are inferred), got {callArgs.Count}.",
                        callSpan);
                    return null;
                }

                var cacheKey = $"{template.Name}<{string.Join(", ", comptimeValues.Select(v => v.FormatKey()))}>";
                if (genericInstances.TryGetValue(cacheKey, out var existingSig))
                    return (existingSig, runtimeArgs);
                if (genericInstances.Count >= maxGenericInstantiations)
                {
                    Report(diagnostics, ComptimeError,
                        $"Maximum generic instantiation limit ({maxGenericInstantiations}) exceeded while instantiating '{template.Name}'.",
                        callSpan, filePath: currentFilePath);
                    return null;
                }
                var canonicalName = $"{template.Name}<{string.Join(", ", comptimeValues.Select(v => v.FormatDisplay()))}>";

                LumenType[] resolvedParams;
                LumenType resolvedReturn;
                var prevSigFilePath = SwapFilePath(templateFilePath);
                try
                {
                    resolvedParams = runtimeParams
                        .Select(p => comptime.ResolveType(p.Type, instanceEnv))
                        .ToArray();
                    resolvedReturn = template.Declaration.ReturnType is null
                        ? LumenType.Void
                        : comptime.ResolveType(template.Declaration.ReturnType, instanceEnv);
                }
                finally
                {
                    SwapFilePath(prevSigFilePath);
                }
                var syntheticDecl = template.Declaration with { Name = canonicalName, Parameters = runtimeParams };
                var newSig = new Signature(
                    ordered.Count, canonicalName, syntheticDecl, resolvedParams, resolvedReturn,
                    template.SelfType, template.IsConst, null, instanceEnv, MovesSelf: template.MovesSelf);
                var idx = AddSignature(newSig);
                newSig = ordered[idx];
                genericInstances[cacheKey] = newSig;

                // Run single-function ownership inference so generic functions auto-borrow owning types just like concrete ones.
                var candidateInfo = new OwnershipInference.ParamCandidate(
                    canonicalName, syntheticDecl, newSig.ParameterTypes, nameToSigIndex, structs);
                var (infModes, infFlags, infDecisions) = OwnershipInference.Infer(
                    [candidateInfo], inferredParamModes, candidateIndexOffset: idx);
                allOwnershipDecisions.AddRange(infDecisions);
                newSig = ApplyInferredBorrows(idx, infModes[0], infFlags[0]);

                newSig = ResolveSignature(newSig);
                genericInstances[cacheKey] = newSig;
                EnqueueCompile(idx);
                return (newSig, runtimeArgs);
            }
            finally
            {
                genericInstantiationDepth--;
            }
        }

        (ExternFunctionInfo Info, IReadOnlyList<Expression> RuntimeArgs)? InstantiateGenericExtern(
            GenericExternTemplate template,
            IReadOnlyList<Expression> callArgs,
            IReadOnlyDictionary<string, ComptimeValue>? callerEnv,
            TextSpan callSpan,
            Func<Expression, LumenType?> probeArgType)
        {
            var allParams = template.Declaration.Parameters;
            var comptimeParams = allParams.Where(p => p.IsComptime).ToList();
            var runtimeParams = allParams.Where(p => !p.IsComptime).ToList();
            var instanceEnv = new Dictionary<string, ComptimeValue>(topLevelComptimeEnv, StringComparer.Ordinal);
            var typeArgMap = new Dictionary<string, LumenType>(StringComparer.Ordinal);
            var comptimeValues = new List<ComptimeValue>(comptimeParams.Count);
            List<Expression> runtimeArgs;
            var templateFilePath = FilePathFor(template.Name);

            if (callArgs.Count == allParams.Count)
            {
                runtimeArgs = new List<Expression>(runtimeParams.Count);
                for (var i = 0; i < allParams.Count; i++)
                {
                    var p = allParams[i];
                    if (p.IsComptime)
                    {
                        var resolvedType = comptime.ResolveTypeArgument(callArgs[i], callerEnv);
                        if (resolvedType.Kind == TypeKind.Error)
                            return null;
                        var tv = new ComptimeValue.TypeValue(resolvedType);
                        if (!instanceEnv.TryAdd(p.Name, tv))
                        {
                            Report(diagnostics, DuplicateName, $"'{p.Name}' is already declared.", p.Span, filePath: templateFilePath);
                            return null;
                        }
                        typeArgMap[p.Name] = resolvedType;
                        comptimeValues.Add(tv);
                    }
                    else
                    {
                        runtimeArgs.Add(callArgs[i]);
                    }
                }
            }
            else if (callArgs.Count == runtimeParams.Count)
            {
                runtimeArgs = [.. callArgs];
                var comptimeParamMap = new Dictionary<string, Parameter>(StringComparer.Ordinal);
                foreach (var p in comptimeParams)
                    comptimeParamMap.TryAdd(p.Name, p);
                var inferred = new Dictionary<string, LumenType>(StringComparer.Ordinal);

                bool MatchExternPattern(TypeSyntax pattern, LumenType actual)
                {
                    switch (pattern)
                    {
                        case NamedTypeSyntax n when comptimeParamMap.ContainsKey(n.Name):
                            if (inferred.TryGetValue(n.Name, out var prev))
                                return prev == actual;
                            inferred[n.Name] = actual;
                            return true;
                        case BorrowTypeSyntax b when actual.IsBorrow && actual.InnerType is { } bInner:
                            return MatchExternPattern(b.Target, bInner);
                        default:
                            return true;
                    }
                }

                for (var i = 0; i < runtimeParams.Count; i++)
                {
                    var actualType = probeArgType(callArgs[i]);
                    if (actualType is null || actualType.Kind == TypeKind.Error)
                        return null;
                    if (!MatchExternPattern(runtimeParams[i].Type, actualType))
                    {
                        Report(diagnostics, TypeMismatch, $"Conflicting inferred type arguments when calling '{template.Name}'.", callArgs[i].Span);
                        return null;
                    }
                }

                foreach (var p in comptimeParams)
                {
                    if (!inferred.TryGetValue(p.Name, out var inferredType))
                    {
                        Report(diagnostics, WrongArgumentCount, $"Cannot infer comptime parameter '{p.Name}' of extern function '{template.Name}'; pass it explicitly.", callSpan);
                        return null;
                    }
                    var tv = new ComptimeValue.TypeValue(inferredType);
                    instanceEnv[p.Name] = tv;
                    typeArgMap[p.Name] = inferredType;
                    comptimeValues.Add(tv);
                }
            }
            else
            {
                Report(diagnostics, WrongArgumentCount,
                    $"'{template.Name}' takes {allParams.Count} argument(s) (or {runtimeParams.Count} when type arguments are inferred), got {callArgs.Count}.",
                    callSpan);
                return null;
            }

            var cacheKey = $"{template.Name}<{string.Join(", ", comptimeValues.Select(v => v.FormatKey()))}>";
            if (genericExternInstances.TryGetValue(cacheKey, out var cached))
                return (cached, runtimeArgs);

            var canonicalName = $"{template.Name}<{string.Join(", ", comptimeValues.Select(v => v.FormatDisplay()))}>";
            LumenType[] resolvedParams;
            LumenType resolvedReturn;
            var prevSigFilePath = SwapFilePath(templateFilePath);
            try
            {
                resolvedParams = runtimeParams
                    .Select(p => comptime.ResolveType(p.Type, instanceEnv))
                    .ToArray();
                resolvedReturn = template.Declaration.ReturnType is null
                    ? LumenType.Void
                    : comptime.ResolveType(template.Declaration.ReturnType, instanceEnv);
            }
            finally
            {
                SwapFilePath(prevSigFilePath);
            }

            var nativeBinding = template.Declaration.NativeBinding ?? template.Name;
            var hasTemplate = nativeBinding.Contains('{');
            var info = new ExternFunctionInfo(
                orderedExternFunctions.Count,
                canonicalName,
                template.Abi,
                nativeBinding,
                resolvedParams,
                resolvedReturn,
                template.Directives,
                typeArgMap,
                hasTemplate);
            template.Provider.ValidateFunction(info, callSpan, (code, msg, sp) => Report(diagnostics, code, msg, sp, filePath: currentFilePath));
            orderedExternFunctions.Add(info);
            genericExternInstances[cacheKey] = info;
            return (info, runtimeArgs);
        }

        var resolving = new HashSet<int>();
        var resolved = new HashSet<int>();
        Signature ResolveSignature(Signature signature)
        {
            signature = ordered[signature.Index];
            if (signature.Declaration.ExpressionBody is null || signature.Declaration.ReturnType is not null || resolved.Contains(signature.Index))
                return signature;
            if (!resolving.Add(signature.Index))
            {
                Report(diagnostics, InferenceCycle, $"Cannot infer cyclic return type for '{signature.Name}'.", signature.Declaration.Span, filePath: FilePathFor(signature.Name));
                return signature with { ReturnType = LumenType.Error };
            }

            var prevFilePath = SwapFilePath(FilePathFor(signature.Name));
            try
            {
                var inference = new FunctionAnalyzer(signatures, structs, comptime, diagnostics, signature.Declaration,
                    LumenType.Void, hasMath, signature.IsConst, ResolveSignature, signature.ComptimeEnv, signature.IsComptime, EnqueueCompile,
                    genericFunctions, genericMethods, InstantiateGeneric, filePath: currentFilePath, hasMem: hasMem, allocErrorSet: allocErrorSet,
                    externFunctions: externFunctions, genericExternFunctions: genericExternFunctions, instantiateGenericExtern: InstantiateGenericExtern);
                if (signature.SelfType is { } selfType) inference.DeclareSelf(selfType, signature.MovesSelf);
                for (var i = 0; i < signature.Declaration.Parameters.Count; i++)
                    inference.DeclareParameter(signature.Declaration.Parameters[i].Name, signature.ParameterTypes[i]);
                var type = inference.ExpressionType(signature.Declaration.ExpressionBody);
                signature = signature with { ReturnType = type };
                ordered[signature.Index] = signature;
                signatures[signature.Name] = signature;
                resolving.Remove(signature.Index);
                resolved.Add(signature.Index);
                return signature;
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        TypedFunction CompileFunction(int fnIndex)
        {
            if (compiled[fnIndex] is { } existing)
                return existing;
            var signature = ResolveSignature(ordered[fnIndex]);
            var declaration = signature.Declaration;
            var fnFilePath = FilePathFor(signature.Name);
            var prevFilePath = SwapFilePath(fnFilePath);
            try
            {
                var analyzer = new FunctionAnalyzer(signatures, structs, comptime, diagnostics, declaration,
                    signature.ConstructorType is null ? signature.ReturnType : LumenType.Void, hasMath, signature.IsConst,
                    ResolveSignature, signature.ComptimeEnv, signature.IsComptime, EnqueueCompile,
                    genericFunctions, genericMethods, InstantiateGeneric, filePath: currentFilePath, hasMem: hasMem, allocErrorSet: allocErrorSet,
                    externFunctions: externFunctions, genericExternFunctions: genericExternFunctions, instantiateGenericExtern: InstantiateGenericExtern);

                var parameters = new List<TypedParameter>();
                if (signature.SelfType is { } selfType)
                {
                    parameters.Add(new TypedParameter("self", selfType));
                    analyzer.DeclareSelf(selfType, signature.MovesSelf);
                }

                for (var i = 0; i < declaration.Parameters.Count; i++)
                {
                    var parameter = declaration.Parameters[i];
                    parameters.Add(new TypedParameter(parameter.Name, signature.ParameterTypes[i]));
                    if (hasMath && parameter.Name == "sqrt" || signature.ConstructorType is not null && parameter.Name == "self"
                        || !analyzer.DeclareParameter(parameter.Name, signature.ParameterTypes[i]))
                        Report(diagnostics, DuplicateName, $"'{parameter.Name}' is already declared.", parameter.Span, filePath: currentFilePath);
                }

                var body = new List<TypedStatement>();
                if (signature.ConstructorType is { } constructorType)
                {
                    var values = new TypedExpression?[constructorType.Struct!.Fields.Count];
                    foreach (var initializer in declaration.Initializers!)
                    {
                        var index = constructorType.Struct.FieldIndex(initializer.Name);
                        if (index < 0)
                        {
                            Report(diagnostics, UnknownField, $"Unknown field '{initializer.Name}'.", initializer.Span, filePath: currentFilePath);
                            continue;
                        }
                        if (values[index] is not null)
                        {
                            Report(diagnostics, DuplicateMember, $"Field '{initializer.Name}' is initialized more than once.", initializer.Span, filePath: currentFilePath);
                            continue;
                        }
                        var value = analyzer.Initializer(initializer.Value, constructorType.Struct.Fields[index].Type);
                        var name = $"$init{index}";
                        body.Add(new TypedLet(name, value, initializer.Span));
                        values[index] = new TypedName(name, constructorType.Struct.Fields[index].Type, initializer.Span);
                    }
                    for (var i = 0; i < values.Length; i++)
                        if (values[i] is null)
                        {
                            Report(diagnostics, InvalidConstructor, $"Field '{constructorType.Struct.Fields[i].Name}' is not initialized.", declaration.Span, filePath: currentFilePath);
                            values[i] = new TypedError(declaration.Span);
                        }
                    body.Add(new TypedLet("self", new TypedStructLiteral(values.Select(v => v!).ToArray(), constructorType, declaration.Span), declaration.Span));
                    analyzer.DeclareSelf(constructorType);
                    if (declaration.Body.OfType<ReturnStatement>().Any())
                        Report(diagnostics, InvalidConstructor, "Constructors cannot return explicitly.", declaration.Span, filePath: currentFilePath);
                }
                if (declaration.ExpressionBody is { } expression)
                    body.Add(analyzer.ExpressionReturn(expression));
                body.AddRange(analyzer.AnalyzeStatements(declaration.Body));

                var isVoidErrorUnion = signature.ReturnType.IsErrorUnion && signature.ReturnType.PayloadType!.Kind == TypeKind.Void;
                if (declaration.ReturnType is not null && declaration.ExpressionBody is null && !isVoidErrorUnion && !AlwaysReturns(declaration.Body))
                    Report(diagnostics, MissingReturn, $"Function '{declaration.Name}' must end with a return statement.", declaration.Span, filePath: currentFilePath);

                if (isVoidErrorUnion && !AlwaysReturns(declaration.Body))
                    body.Add(new TypedReturn(new TypedWrapOk(null, signature.ReturnType, declaration.Span), declaration.Span));
                if (signature.ConstructorType is { } resultType)
                    body.Add(new TypedReturn(new TypedName("self", resultType, declaration.Span), declaration.Span));

                var result = new TypedFunction(signature.Name, parameters, signature.ReturnType, body, declaration.Span, signature.IsComptime, signature.SelfType is not null, FilePath: fnFilePath, MovesSelf: signature.MovesSelf);
                compiled[fnIndex] = result;
                return result;
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        void DrainCompileQueue()
        {
            while (pendingCompile.Count > 0)
                CompileFunction(pendingCompile.Dequeue());
        }

        TypedProgram BuildComptimeProgram()
        {
            DrainCompileQueue();
            var list = new List<TypedFunction>(ordered.Count);
            for (var i = 0; i < ordered.Count; i++)
            {
                if (compiled[i] is { } fn)
                    list.Add(fn);
                else
                {
                    var sig = ordered[i];
                    var dummyParams = new List<TypedParameter>();
                    if (sig.SelfType is { } st) dummyParams.Add(new TypedParameter("self", st));
                    for (var p = 0; p < sig.Declaration.Parameters.Count; p++)
                        dummyParams.Add(new TypedParameter(sig.Declaration.Parameters[p].Name, sig.ParameterTypes[p]));
                    list.Add(new TypedFunction(sig.Name, dummyParams, sig.ReturnType, [], sig.Declaration.Span, sig.IsComptime, sig.SelfType is not null, FilePath: FilePathFor(sig.Name), MovesSelf: sig.MovesSelf));
                }
            }
            return new TypedProgram(list, []);
        }

        int EnsureComptimeFunction(string callee, LumenType? returnType, IReadOnlyDictionary<string, ComptimeValue>? paramEnv)
        {
            if (signatures.TryGetValue(callee, out var existing))
            {
                EnqueueCompile(existing.Index);
                if (returnType is not null)
                    CompileFunction(existing.Index);
                return existing.Index;
            }
            var decl = comptimeFunctions[callee];
            var prevFilePath = SwapFilePath(FilePathFor(callee));
            try
            {
                var paramTypes = new List<LumenType>(decl.Parameters.Count);
                var localEnv = new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);
                foreach (var p in decl.Parameters)
                {
                    var pt = comptime.ResolveType(p.Type, localEnv, allowMetaType: true);
                    if (ContainsUnsupportedComptimeType(pt))
                    {
                        Report(diagnostics, ComptimeError, "Comptime functions do not support 'shared', 'weak', borrow, or interface types.", p.Span, filePath: currentFilePath);
                        return -1;
                    }
                    paramTypes.Add(pt);
                    if (paramEnv is not null && paramEnv.TryGetValue(p.Name, out var boundVal))
                        localEnv[p.Name] = boundVal;
                }
                var resolvedReturn = returnType ?? (decl.ReturnType is null
                    ? LumenType.Void
                    : comptime.ResolveType(decl.ReturnType, localEnv, allowMetaType: true));
                if (ContainsUnsupportedComptimeType(resolvedReturn))
                {
                    Report(diagnostics, ComptimeError, "Comptime functions do not support 'shared', 'weak', borrow, or interface types.", decl.ReturnType?.Span ?? decl.Span, filePath: currentFilePath);
                    return -1;
                }
                var sig = new Signature(ordered.Count, callee, decl, paramTypes, resolvedReturn, IsComptime: true);
                var idx = AddSignature(sig);
                EnqueueCompile(idx);
                if (returnType is not null)
                    CompileFunction(idx);
                return idx;
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        (int Index, LumenType ReturnType)? CompileThunk(
            Expression expression,
            LumenType? expectedType,
            IReadOnlyDictionary<string, ComptimeValue>? env)
        {
            var diagnosticsBefore = diagnostics.Count;
            var thunkFilePath = currentFilePath;
            var thunkDecl = new FunctionDeclaration("$comptime", [], null, [], expression.Span, expression, IsComptime: true);
            var analyzer = new FunctionAnalyzer(signatures, structs, comptime, diagnostics, thunkDecl,
                expectedType ?? LumenType.Void, hasMath, isConst: false, ResolveSignature, env, isComptime: true, EnqueueCompile,
                filePath: thunkFilePath, hasMem: hasMem, allocErrorSet: allocErrorSet,
                externFunctions: externFunctions, genericExternFunctions: genericExternFunctions, instantiateGenericExtern: InstantiateGenericExtern);

            TypedExpression typedExpr;
            LumenType returnType;
            if (expectedType is not null)
            {
                typedExpr = analyzer.Initializer(expression, expectedType);
                returnType = expectedType;
            }
            else
            {
                typedExpr = analyzer.FinalizeExpression(expression);
                returnType = typedExpr.Type;
            }

            if (diagnostics.Count > diagnosticsBefore || returnType.Kind == TypeKind.Error)
                return null;

            var sig = new Signature(ordered.Count, "$comptime", thunkDecl, [], returnType, ComptimeEnv: env, IsComptime: true);
            var idx = AddSignature(sig);
            compiled[idx] = new TypedFunction("$comptime", [], returnType, [new TypedReturn(typedExpr, expression.Span)], expression.Span, IsComptime: true, FilePath: thunkFilePath);
            return (idx, returnType);
        }

        comptime = new ComptimeContext(
            comptimeExecutor,
            comptimeFunctions,
            types,
            diagnostics,
            EnsureComptimeFunction,
            CompileThunk,
            BuildComptimeProgram,
            (info, expr, env) =>
            {
                structs[info.Name] = info;
                RegisterStructFields(info, expr.Fields, env);
                CheckStructCycles(info, expr.Span);
                RegisterStructMethods(info.Name, info, expr.Methods, env);
                if (expr.Implements is { Count: > 0 })
                    pendingImplements.Add((info, expr.Implements, env));
            },
            (info, expr, env) => RegisterInterfaceMethods(info, expr.Methods, env),
            (string name, out ComptimeValue? outVal) => TryEvaluateConst(name, out outVal),
            getCurrentFilePath: () => currentFilePath,
            swapFilePath: SwapFilePath,
            resolveSymbolFilePath: FilePathFor,
            hasMem: hasMem);

        // Validate comptime function parameter declarations up front (even without call sites).
        foreach (var declaration in comptimeFunctions.Values)
        {
            var prevFilePath = SwapFilePath(FilePathFor(declaration.Name));
            try
            {
                var paramNames = new HashSet<string>(StringComparer.Ordinal);
                var paramEnv = new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);
                foreach (var parameter in declaration.Parameters)
                {
                    if (!paramNames.Add(parameter.Name))
                        Report(diagnostics, DuplicateName, $"'{parameter.Name}' is already declared.", parameter.Span, filePath: currentFilePath);
                    var paramType = comptime.ResolveType(parameter.Type, paramEnv, allowMetaType: true);
                    if (ContainsUnsupportedComptimeType(paramType))
                        Report(diagnostics, ComptimeError, "Comptime functions do not support 'shared', 'weak', borrow, or interface types.", parameter.Span, filePath: currentFilePath);
                    if (paramType.Kind == TypeKind.MetaType)
                        paramEnv[parameter.Name] = new ComptimeValue.TypeValue(LumenType.Error);
                }
                if (declaration.ReturnType is not null)
                {
                    var retType = comptime.ResolveType(declaration.ReturnType, paramEnv, allowMetaType: true);
                    if (ContainsUnsupportedComptimeType(retType))
                        Report(diagnostics, ComptimeError, "Comptime functions do not support 'shared', 'weak', borrow, or interface types.", declaration.ReturnType.Span, filePath: currentFilePath);
                }
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        bool TryEvaluateConst(string name, out ComptimeValue? value)
        {
            if (topLevelComptimeEnv.TryGetValue(name, out value))
                return true;
            if (evaluatedConsts.Contains(name))
            {
                value = null;
                return false;
            }
            if (!pendingConsts.TryGetValue(name, out var constant))
            {
                value = null;
                return false;
            }
            var prevFilePath = SwapFilePath(FilePathFor(name));
            if (!evaluatingConsts.Add(name))
            {
                Report(diagnostics, ComptimeDepthExceeded, $"Cyclic const declaration '{name}'.", constant.Span, filePath: currentFilePath);
                SwapFilePath(prevFilePath);
                value = null;
                return false;
            }
            try
            {
                var declared = constant.Type is null
                    ? null
                    : comptime.ResolveType(constant.Type, topLevelComptimeEnv, allowMetaType: true);
                if (declared is { Kind: TypeKind.Error })
                {
                    evaluatedConsts.Add(name);
                    value = null;
                    return false;
                }
                var evaluated = comptime.EvaluateValue(constant.Initializer, topLevelComptimeEnv, declared);
                evaluatedConsts.Add(name);
                if (evaluated is null)
                {
                    value = null;
                    return false;
                }
                if (evaluated is ComptimeValue.TypeValue typeValue)
                {
                    types[constant.Name] = typeValue.Value;
                    if (typeValue.Value.Struct is { } aliasedStruct)
                        structs[constant.Name] = aliasedStruct;
                    value = evaluated;
                    return true;
                }
                topLevelComptimeEnv[constant.Name] = evaluated;
                value = evaluated;
                return true;
            }
            finally
            {
                evaluatingConsts.Remove(name);
                SwapFilePath(prevFilePath);
            }
        }

        foreach (var (declaration, expr) in declaredErrorSets)
        {
            var errFilePath = FilePathFor(declaration.Name);
            var info = types[declaration.Name].ErrorSet!;
            foreach (var tag in expr.Tags)
            {
                if (!info.Tags.Add(tag.Name))
                    Report(diagnostics, DuplicateMember, $"Error tag '{tag.Name}' is already declared in '{info.Name}'.", tag.Span, filePath: errFilePath);
            }
        }

        // Register declared struct fields and interface/struct methods before evaluating consts that construct or call them.
        // Scalar/type consts referenced by field types (e.g. 'const Size = 4; arr: [Size]u8') resolve lazily on demand.
        foreach (var (declaration, expr) in declaredStructs)
            RegisterStructFields(structs[declaration.Name], expr.Fields, topLevelComptimeEnv);

        foreach (var (declaration, _) in declaredStructs)
            CheckStructCycles(structs[declaration.Name], declaration.Span);

        foreach (var (declaration, expr) in declaredInterfaces)
            RegisterInterfaceMethods(types[declaration.Name].Interface!, expr.Methods, topLevelComptimeEnv);

        // Pass 1: collect top-level runtime functions and their signatures so they can be called before their declaration.
        foreach (var declaration in program.Statements.OfType<FunctionDeclaration>().Where(f => !f.IsComptime))
        {
            var prevFilePath = SwapFilePath(FilePathFor(declaration.Name));
            try
            {
                if (IsReservedBuiltin(declaration.Name) || hasMath && declaration.Name == "sqrt")
                {
                    Report(diagnostics, BuiltinNameReserved, $"'{declaration.Name}' is a built-in and cannot be declared.", declaration.Span, filePath: currentFilePath);
                    continue;
                }

                if (signatures.ContainsKey(declaration.Name) || comptimeFunctions.ContainsKey(declaration.Name) || genericFunctions.ContainsKey(declaration.Name) || types.ContainsKey(declaration.Name))
                {
                    Report(diagnostics, DuplicateName, $"'{declaration.Name}' is already declared.", declaration.Span, filePath: currentFilePath);
                    continue;
                }

                if (declaration.Parameters.Any(p => p.IsComptime))
                {
                    genericFunctions[declaration.Name] = new GenericFunctionTemplate(
                        declaration.Name, declaration, null, false, topLevelComptimeEnv);
                    continue;
                }

                var parameterTypes = declaration.Parameters
                    .Select(p => comptime.ResolveType(p.Type, env: topLevelComptimeEnv))
                    .ToArray();
                var returnType = declaration.ReturnType is null
                    ? LumenType.Void
                    : comptime.ResolveType(declaration.ReturnType, env: topLevelComptimeEnv);

                AddSignature(new Signature(ordered.Count, declaration.Name, declaration, parameterTypes, returnType));
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        // Register extern functions after user types & runtime functions are declared.
        foreach (var (block, provider, blockDirs) in validExternBlocks)
        {
            foreach (var extFn in block.Functions)
            {
                var fnFilePath = FilePathFor(extFn.Name);
                var prevFilePath = SwapFilePath(fnFilePath);
                try
                {
                    if (IsReservedBuiltin(extFn.Name) || hasMath && extFn.Name == "sqrt"
                        || hasMem && extFn.Name is "alloc" or "allocBuffer" or "emptyBuffer")
                    {
                        Report(diagnostics, BuiltinNameReserved, $"'{extFn.Name}' is a built-in and cannot be declared.", extFn.Span, filePath: currentFilePath);
                        continue;
                    }
                    if (signatures.ContainsKey(extFn.Name) || comptimeFunctions.ContainsKey(extFn.Name)
                        || genericFunctions.ContainsKey(extFn.Name) || types.ContainsKey(extFn.Name)
                        || externFunctions.ContainsKey(extFn.Name) || genericExternFunctions.ContainsKey(extFn.Name))
                    {
                        Report(diagnostics, DuplicateName, $"'{extFn.Name}' is already declared.", extFn.Span, filePath: currentFilePath);
                        continue;
                    }

                    if (extFn.Parameters.Any(p => p.IsComptime))
                    {
                        if (!provider.SupportsGenerics)
                        {
                            Report(diagnostics, ExternTypeError, $"Extern \"{block.Abi}\" does not support generic comptime parameters on '{extFn.Name}'.", extFn.Span, filePath: currentFilePath);
                            continue;
                        }
                        foreach (var cp in extFn.Parameters.Where(p => p.IsComptime))
                        {
                            var cpType = comptime.ResolveType(cp.Type, topLevelComptimeEnv, allowMetaType: true);
                            if (cpType.Kind != TypeKind.Error && !cpType.IsMetaType)
                                Report(diagnostics, ExternTypeError, $"Extern generic parameter '{cp.Name}' must have type 'type', got '{cpType}'.", cp.Span, filePath: currentFilePath);
                        }
                        genericExternFunctions[extFn.Name] = new GenericExternTemplate(extFn.Name, block.Abi, extFn, blockDirs, provider);
                        continue;
                    }

                    var paramTypes = extFn.Parameters
                        .Select(p => comptime.ResolveType(p.Type, topLevelComptimeEnv))
                        .ToArray();
                    var retType = extFn.ReturnType is null
                        ? LumenType.Void
                        : comptime.ResolveType(extFn.ReturnType, topLevelComptimeEnv);
                    var nativeBinding = extFn.NativeBinding ?? extFn.Name;
                    var info = new ExternFunctionInfo(
                        orderedExternFunctions.Count,
                        extFn.Name,
                        block.Abi,
                        nativeBinding,
                        paramTypes,
                        retType,
                        blockDirs,
                        HasTemplateBinding: nativeBinding.Contains('{'));
                    pendingExternValidation.Add((info, provider, extFn.Span, currentFilePath));
                    orderedExternFunctions.Add(info);
                    externFunctions[extFn.Name] = info;
                }
                finally
                {
                    SwapFilePath(prevFilePath);
                }
            }
        }

        // Collect top-level unit tests ('test "name" { ... }') and 'whitebox { ... }' tests as implicit '() -> !void' functions.
        var tests = new List<(string Name, int SigIndex, TextSpan Span, bool IsWhitebox)>();
        var testNames = new HashSet<string>(StringComparer.Ordinal);
        void RegisterTest(TestDeclaration test, bool isWhitebox)
        {
            if (!testNames.Add(test.Name))
            {
                Report(diagnostics, TestError, $"Duplicate test name '{test.Name}'.", test.Span);
                return;
            }
            var testFnName = $"$test_{tests.Count}";
            var synthetic = new FunctionDeclaration(
                testFnName,
                [],
                new ErrorUnionTypeSyntax(new NamedTypeSyntax("void", test.Span), test.Span),
                test.Body,
                test.Span);
            var sigIdx = AddSignature(new Signature(
                ordered.Count,
                testFnName,
                synthetic,
                [],
                LumenType.ErrorUnion(LumenType.Void)));
            tests.Add((test.Name, sigIdx, test.Span, isWhitebox));
        }

        foreach (var stmt in program.Statements)
        {
            if (stmt is TestDeclaration test)
                RegisterTest(test, isWhitebox: false);
            else if (stmt is WhiteboxBlockDeclaration wb)
                foreach (var wbTest in wb.Tests)
                    RegisterTest(wbTest, isWhitebox: true);
        }

        // Methods become ordinary functions named 'Type.method'; instance methods get an explicit receiver.
        foreach (var (declaration, expr) in declaredStructs)
        {
            var info = structs[declaration.Name];
            RegisterStructMethods(declaration.Name, info, expr.Methods, topLevelComptimeEnv);
            if (expr.Implements is { Count: > 0 })
                pendingImplements.Add((info, expr.Implements, topLevelComptimeEnv));
        }

        // Validate extern functions after struct methods (including deinit) are registered so NeedsDrop is accurate.
        foreach (var (info, provider, span, filePath) in pendingExternValidation)
        {
            var prevFilePath = SwapFilePath(filePath);
            try
            {
                provider.ValidateFunction(info, span, (code, msg, sp) => Report(diagnostics, code, msg, sp, filePath: currentFilePath));
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        foreach (var constant in otherConsts)
            TryEvaluateConst(constant.Name, out _);

        for (var i = 0; i < ordered.Count; i++)
            ResolveSignature(ordered[i]);

        // Infer ownership modes for unannotated owning (NeedsDrop) parameters before analyzing bodies.
        var candidates = ordered
            .Select(s => new OwnershipInference.ParamCandidate(
                s.Name, s.Declaration, s.ParameterTypes, nameToSigIndex, structs))
            .ToList();
        var (inferredModes, isInferredParam, ownershipDecisions) = OwnershipInference.Infer(candidates);
        allOwnershipDecisions.AddRange(ownershipDecisions);
        for (var i = 0; i < ordered.Count; i++)
            ApplyInferredBorrows(i, inferredModes[i], isInferredParam[i]);

        var main = new FunctionAnalyzer(signatures, structs, comptime, diagnostics, current: null, LumenType.Void, hasMath, resolveSignature: ResolveSignature, comptimeEnv: topLevelComptimeEnv, enqueueCompile: EnqueueCompile,
            genericFunctions: genericFunctions, genericMethods: genericMethods, instantiateGeneric: InstantiateGeneric, hasMem: hasMem, allocErrorSet: allocErrorSet,
            externFunctions: externFunctions, genericExternFunctions: genericExternFunctions, instantiateGenericExtern: InstantiateGenericExtern);
        var topLevelStatements = program.Statements
            .Where(s => s is not (FunctionDeclaration or ConstStatement or ImportDeclaration or ExternBlockDeclaration or TestDeclaration or WhiteboxBlockDeclaration))
            .ToList();
        var topLevel = main.AnalyzeStatements(topLevelStatements);

        for (var fnIndex = 0; fnIndex < ordered.Count; fnIndex++)
            CompileFunction(fnIndex);

        var functions = compiled.Select(f => f!).ToList();

        // Check implements clauses after all declared and comptime-generated structs/methods have been analyzed.
        foreach (var (info, implemented, env) in pendingImplements)
        {
            var prevFilePath = SwapFilePath(FilePathFor(info.Name));
            try
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ifaceRef in implemented)
                {
                    if (!seen.Add(ifaceRef.Name))
                    {
                        Report(diagnostics, DuplicateName, $"Interface '{ifaceRef.Name}' is already listed in implements.", ifaceRef.Span, filePath: currentFilePath);
                        continue;
                    }
                    TypeSyntax ifaceSyntax = ifaceRef.TypeArguments is { Count: > 0 } typeArgs
                        ? new CallTypeSyntax(ifaceRef.Name, typeArgs, ifaceRef.Span)
                        : new NamedTypeSyntax(ifaceRef.Name, ifaceRef.Span);
                    var ifaceType = comptime.ResolveType(ifaceSyntax, env);
                    if (ifaceType.Kind == TypeKind.Error)
                        continue;
                    if (ifaceType.Interface is not { } ifaceInfo)
                    {
                        Report(diagnostics, TypeMismatch, $"'{ifaceRef.Name}' is not an interface.", ifaceRef.Span, filePath: currentFilePath);
                        continue;
                    }
                    if (!Implements(info.Type, ifaceInfo, signatures, ResolveSignature))
                        Report(diagnostics, TypeMismatch, $"'{info.Name}' does not implement interface '{ifaceInfo.Name}'.", ifaceRef.Span, filePath: currentFilePath);
                }
            }
            finally
            {
                SwapFilePath(prevFilePath);
            }
        }

        var entryFunctionIndex = -1;
        if (signatures.TryGetValue("main", out var mainSig))
        {
            if (tests.Count > 0)
            {
                Report(diagnostics, TestError, "'fn main()' is not allowed in '*.test.lumen' files.", mainSig.Declaration.Span,
                    hint: "replace 'main' with 'test \"name\" { ... }'");
            }
            else
            {
                if (mainSig.ParameterTypes.Count != 0)
                    Report(diagnostics, TypeMismatch, "'main' must not take any parameters.", mainSig.Declaration.Span);
                var validMainReturn = mainSig.ReturnType.Kind == TypeKind.Void
                    || (mainSig.ReturnType.IsErrorUnion && mainSig.ReturnType.PayloadType!.Kind == TypeKind.Void);
                if (!validMainReturn)
                    Report(diagnostics, TypeMismatch, "'main' must return 'void' or '!void'.", mainSig.Declaration.Span);
                entryFunctionIndex = mainSig.Index;
            }
        }

        var typedTests = tests.Count == 0
            ? null
            : tests.Select(t => new TypedTest(t.Name, t.SigIndex, t.Span, t.IsWhitebox)).ToArray();

        IReadOnlyDictionary<string, IReadOnlyList<ExternDirective>>? readonlyExternDirectives = externDirectives.Count == 0
            ? null
            : externDirectives.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<ExternDirective>)kv.Value, StringComparer.Ordinal);

        return diagnostics.Count > 0
            ? new AnalysisResult(null, diagnostics)
            : new AnalysisResult(new TypedProgram(
                functions, topLevel, entryFunctionIndex, allOwnershipDecisions, typedTests,
                orderedExternFunctions.Count == 0 ? null : orderedExternFunctions,
                externTypes.Count == 0 ? null : externTypes,
                readonlyExternDirectives), []);
    }

    // Declares top-level const struct, interface, and error set names before resolving fields, methods, or comptime calls.
    private static Dictionary<string, StructInfo> DeclareTypes(
        ProgramSyntax program,
        List<Diagnostic> diagnostics,
        IReadOnlyDictionary<string, string>? moduleFilePaths,
        out List<(ConstStatement Declaration, StructTypeExpression Expression)> declaredStructs,
        out List<(ConstStatement Declaration, InterfaceTypeExpression Expression)> declaredInterfaces,
        out List<(ConstStatement Declaration, ErrorSetTypeExpression Expression)> declaredErrorSets,
        out List<ConstStatement> otherConsts,
        out Dictionary<string, LumenType> types)
    {
        var structs = new Dictionary<string, StructInfo>(StringComparer.Ordinal);
        types = new Dictionary<string, LumenType>(StringComparer.Ordinal);
        declaredStructs = [];
        declaredInterfaces = [];
        declaredErrorSets = [];
        otherConsts = [];
        var constNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var declaration in program.Statements.OfType<ConstStatement>())
        {
            var name = declaration.Name;
            var filePath = ResolveModuleFilePath(name, moduleFilePaths);
            if (IsReservedBuiltin(name))
            {
                Report(diagnostics, BuiltinNameReserved, $"'{name}' is a built-in and cannot be declared.", declaration.Span, filePath: filePath);
                continue;
            }
            if (LumenType.TryParse(name) is not null || !constNames.Add(name))
            {
                Report(diagnostics, DuplicateName, $"'{name}' is already declared.", declaration.Span, filePath: filePath);
                continue;
            }
            if (declaration.Initializer is StructTypeExpression structExpr)
            {
                var info = new StructInfo(name);
                structs.Add(name, info);
                types.Add(name, info.Type);
                declaredStructs.Add((declaration, structExpr));
            }
            else if (declaration.Initializer is InterfaceTypeExpression interfaceExpr)
            {
                var info = new InterfaceInfo(name);
                types.Add(name, info.Type);
                declaredInterfaces.Add((declaration, interfaceExpr));
            }
            else if (declaration.Initializer is ErrorSetTypeExpression errorSetExpr)
            {
                var info = new ErrorSetInfo(name);
                types.Add(name, info.Type);
                declaredErrorSets.Add((declaration, errorSetExpr));
            }
            else
                otherConsts.Add(declaration);
        }

        return structs;
    }

    internal static string UnescapeString(string raw)
    {
        var inner = raw.AsSpan(1, raw.Length - 2);
        if (!inner.Contains('\\'))
            return inner.ToString();
        var sb = new System.Text.StringBuilder(inner.Length);
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] != '\\')
            {
                sb.Append(inner[i]);
                continue;
            }
            sb.Append(inner[++i] switch
            {
                '\\' => '\\',
                '"' => '"',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                '0' => '\0',
                var c => throw new InvalidOperationException($"Unexpected escape '\\{c}'."),
            });
        }
        return sb.ToString();
    }

    internal static bool ContainsUnsupportedComptimeType(LumenType type) =>
        ContainsUnsupportedComptimeType(type, []);

    private static bool ContainsUnsupportedComptimeType(LumenType type, HashSet<StructInfo> visited)
    {
        if (type.IsRc || type.IsBorrow || type.IsInterface || type.IsMemoryHandle || type.IsExtern)
            return true;
        if (type.IsArray && type.ElementType is { } elem)
            return ContainsUnsupportedComptimeType(elem, visited);
        if (type.IsErrorUnion && type.PayloadType is { } payload)
            return ContainsUnsupportedComptimeType(payload, visited);
        if (type.Struct is { } s)
        {
            if (!visited.Add(s))
                return false;
            return s.Fields.Any(f => ContainsUnsupportedComptimeType(f.Type, visited));
        }
        return false;
    }

    private static bool HasCyclicLayout(LumenType current, StructInfo root, HashSet<StructInfo> visited)
    {
        if (current.IsRc || current.IsMemoryHandle)
            return false;
        if (current.Struct is { } s)
        {
            if (ReferenceEquals(s, root))
                return true;
            if (!visited.Add(s))
                return false;
            foreach (var field in s.Fields)
                if (HasCyclicLayout(field.Type, root, visited))
                    return true;
        }
        else if (current.IsArray && current.ElementType is { } elem)
            return HasCyclicLayout(elem, root, visited);
        return false;
    }

    private static bool AlwaysReturns(IReadOnlyList<Statement> statements) =>
        statements.Count > 0 && AlwaysReturns(statements[^1]);

    private static bool AlwaysReturns(Statement statement) => statement switch
    {
        ReturnStatement => true,
        IfStatement { ElseBody: { } elseBody } i => AlwaysReturns(i.ThenBody) && AlwaysReturns(elseBody),
        _ => false,
    };

    private static string DisplayName(string name)
    {
        if (!name.StartsWith("$m", StringComparison.Ordinal))
            return name;
        var underscore = name.IndexOf('_');
        return underscore > 2 ? name[(underscore + 1)..] : name;
    }

    internal static string? ResolveModuleFilePath(
        string? symbolName,
        IReadOnlyDictionary<string, string>? moduleFilePaths)
    {
        if (symbolName is null || moduleFilePaths is null || moduleFilePaths.Count == 0)
            return null;
        if (!symbolName.StartsWith("$m", StringComparison.Ordinal))
            return null;
        var underscore = symbolName.IndexOf('_');
        if (underscore <= 2)
            return null;
        return moduleFilePaths.TryGetValue(symbolName[..(underscore + 1)], out var path) ? path : null;
    }

    private static void Report(
        List<Diagnostic> diagnostics,
        string code,
        string message,
        TextSpan span,
        IReadOnlyList<DiagnosticLabel>? labels = null,
        string? hint = null,
        string? filePath = null) =>
        diagnostics.Add(new Diagnostic(code, message, DiagnosticSeverity.Error, span, labels, hint, filePath));

    private static bool Implements(
        LumenType source,
        InterfaceInfo target,
        Dictionary<string, Signature> signatures,
        Func<Signature, Signature>? resolveSignature)
    {
        foreach (var required in target.Methods.Values)
        {
            IReadOnlyList<LumenType> parameters;
            LumenType result;
            bool constant;
            if (source.Struct is { } structure)
            {
                if (!structure.Methods.TryGetValue(required.Name, out var method) || method.IsStatic || method.Name == "construct" || method.FunctionIndex < 0)
                    return false;
                var signature = signatures[$"{structure.Name}.{method.Name}"];
                signature = resolveSignature?.Invoke(signature) ?? signature;
                parameters = signature.ParameterTypes;
                result = signature.ReturnType;
                constant = method.IsConst;
            }
            else if (source.Interface is { } sourceInterface)
            {
                if (!sourceInterface.Methods.TryGetValue(required.Name, out var method))
                    return false;
                parameters = method.ParameterTypes;
                result = method.ReturnType;
                constant = method.IsConst;
            }
            else
                return false;

            if (required.IsConst && !constant || result != required.ReturnType
                || !parameters.SequenceEqual(required.ParameterTypes))
                return false;
        }
        return source.IsStruct || source.IsInterface || source.IsInteger || source.IsFloat || source.IsBool || source.IsString;
    }

    private sealed class FunctionAnalyzer(
        Dictionary<string, Signature> signatures,
        Dictionary<string, StructInfo> structs,
        ComptimeContext comptime,
        List<Diagnostic> diagnostics,
        FunctionDeclaration? current,
        LumenType returnType,
        bool hasMath,
        bool isConst = false,
        Func<Signature, Signature>? resolveSignature = null,
        IReadOnlyDictionary<string, ComptimeValue>? comptimeEnv = null,
        bool isComptime = false,
        Action<int>? enqueueCompile = null,
        Dictionary<string, GenericFunctionTemplate>? genericFunctions = null,
        Dictionary<string, GenericFunctionTemplate>? genericMethods = null,
        Func<GenericFunctionTemplate, IReadOnlyList<Expression>, IReadOnlyDictionary<string, ComptimeValue>?, TextSpan, Func<Expression, LumenType?>, (Signature Signature, IReadOnlyList<Expression> RuntimeArgs)?>? instantiateGeneric = null,
        string? filePath = null,
        bool hasMem = false,
        ErrorSetInfo? allocErrorSet = null,
        Dictionary<string, ExternFunctionInfo>? externFunctions = null,
        Dictionary<string, GenericExternTemplate>? genericExternFunctions = null,
        Func<GenericExternTemplate, IReadOnlyList<Expression>, IReadOnlyDictionary<string, ComptimeValue>?, TextSpan, Func<Expression, LumenType?>, (ExternFunctionInfo Info, IReadOnlyList<Expression> RuntimeArgs)?>? instantiateGenericExtern = null)
    {
        private sealed record ActiveBorrow(string BorrowVar, string TargetRoot, string? FieldPath, bool IsMutable, TextSpan Span = default);
        private sealed record BorrowOrigin(string TargetRoot, string? FieldPath, int TargetScopeDepth, bool IsMutable);

        private readonly Dictionary<string, LumenType> _scope = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _varDepth = new(StringComparer.Ordinal);
        private readonly Stack<List<string>> _blockLocals = new();
        private List<ActiveBorrow> _activeBorrows = [];
        private Dictionary<string, BorrowOrigin> _borrowOrigins = new(StringComparer.Ordinal);
        private HashSet<string> _moved = new(StringComparer.Ordinal);
        private Dictionary<string, TextSpan> _movedSpans = new(StringComparer.Ordinal);
        private readonly Stack<HashSet<string>> _loopOuterVars = new();
        private bool _skipMovedCheck;
        private bool _inPlaceExpr;

        private static readonly HashSet<string> EmptyLiveSet = new(StringComparer.Ordinal);

        private bool _hasSelf;
        private bool _movesSelf;
        private bool _hasBorrowInScope;
        private int _loopDepth;
        private HashSet<string> _liveAfterCurrentStmt = EmptyLiveSet;

        private void ReleaseDeadBorrows(Statement currentStatement)
        {
            if (_activeBorrows.Count == 0)
                return;
            var usedInCurrent = NllLiveness.CollectStatementVars(currentStatement);
            _activeBorrows.RemoveAll(b =>
                !_liveAfterCurrentStmt.Contains(b.BorrowVar) && !usedInCurrent.Contains(b.BorrowVar));
        }

        public List<TypedStatement> AnalyzeStatements(IReadOnlyList<Statement> statements, HashSet<string>? liveAfterBlock = null)
        {
            var savedLive = _liveAfterCurrentStmt;
            var typed = new List<TypedStatement>();
            HashSet<string>[]? liveAfterAll = null;
            try
            {
                for (var i = 0; i < statements.Count; i++)
                {
                    if (_activeBorrows.Count > 0 || _hasBorrowInScope)
                    {
                        liveAfterAll ??= NllLiveness.ComputeLiveAfterAll(statements, liveAfterBlock);
                        _liveAfterCurrentStmt = liveAfterAll[i];
                    }
                    else
                    {
                        _liveAfterCurrentStmt = EmptyLiveSet;
                    }
                    ReleaseDeadBorrows(statements[i]);
                    if (Statement(statements[i]) is { } result)
                        typed.Add(result);
                }
            }
            finally
            {
                _liveAfterCurrentStmt = savedLive;
            }
            return typed;
        }

        private int CurrentDepth => _blockLocals.Count;

        private static string? CombinePaths(string? a, string? b) =>
            a is null ? b : b is null ? a : a + b;

        private static bool PathsOverlap(string? a, string? b)
        {
            if (a is null || b is null || a == b)
                return true;
            return a.StartsWith(b + ".", StringComparison.Ordinal)
                || a.StartsWith(b + "[", StringComparison.Ordinal)
                || b.StartsWith(a + ".", StringComparison.Ordinal)
                || b.StartsWith(a + "[", StringComparison.Ordinal);
        }

        private static (string Root, string? FieldPath)? PathOf(TypedExpression expr)
        {
            switch (expr)
            {
                case TypedName n:
                    return (n.Name, null);
                case TypedField f:
                    if (PathOf(f.Target) is not { } fp) return null;
                    return (fp.Root, $"{fp.FieldPath}.{f.Index}");
                case TypedIndex i:
                    if (PathOf(i.Target) is not { } ip) return null;
                    return i.Index is TypedInt ci
                        ? (ip.Root, $"{ip.FieldPath}[{ci.Value}]")
                        : (ip.Root, ip.FieldPath);
                case TypedDeref d:
                    return PathOf(d.Operand);
                case TypedBorrow b:
                    return PathOf(b.Operand);
                default:
                    return null;
            }
        }

        private bool IsThroughReadOnlyBorrow(TypedExpression expr) => expr switch
        {
            TypedName n => _scope.TryGetValue(n.Name, out var t) && t.IsBorrow && !t.IsMutable,
            TypedField f => f.Target.Type.IsBorrow ? !f.Target.Type.IsMutable : IsThroughReadOnlyBorrow(f.Target),
            TypedIndex i => i.Target.Type.IsBorrow ? !i.Target.Type.IsMutable : IsThroughReadOnlyBorrow(i.Target),
            TypedDeref d => (d.Operand.Type.IsBorrow && !d.Operand.Type.IsMutable) || IsThroughReadOnlyBorrow(d.Operand),
            _ => false,
        };

        private ActiveBorrow? FindActiveBorrow(string root, string? fieldPath = null, bool? mutableOnly = null) =>
            _activeBorrows.FirstOrDefault(b =>
                b.TargetRoot == root
                && PathsOverlap(b.FieldPath, fieldPath)
                && (mutableOnly is null || b.IsMutable == mutableOnly.Value));

        private bool HasActiveBorrow(string root, string? fieldPath = null, bool? mutableOnly = null) =>
            FindActiveBorrow(root, fieldPath, mutableOnly) is not null;

        private static IReadOnlyList<DiagnosticLabel>? BorrowLabels(ActiveBorrow? borrow) =>
            borrow is { Span.Length: > 0 } b
                ? [new DiagnosticLabel(b.Span, b.IsMutable ? "mutable borrow created here" : "borrow created here")]
                : null;

        private void CheckNotMutablyBorrowed(TypedExpression expr)
        {
            if (_inPlaceExpr)
                return;
            if (PathOf(expr) is not { } path)
                return;
            if (FindActiveBorrow(path.Root, path.FieldPath, mutableOnly: true) is { } active)
                Error(BorrowViolation, $"Cannot read '{path.Root}' while it is mutably borrowed.", expr.Span, BorrowLabels(active));
        }

        private List<BorrowOrigin> OriginsOf(TypedExpression expr)
        {
            if (expr is TypedBorrow b && PathOf(b.Operand) is { } bp)
            {
                if (_borrowOrigins.TryGetValue(bp.Root, out var baseOrigin))
                    return [new BorrowOrigin(baseOrigin.TargetRoot, CombinePaths(baseOrigin.FieldPath, bp.FieldPath), baseOrigin.TargetScopeDepth, b.IsMutable)];
                var depth = _varDepth.TryGetValue(bp.Root, out var d) ? d : -1;
                return [new BorrowOrigin(bp.Root, bp.FieldPath, depth, b.IsMutable)];
            }
            if (expr is TypedName n && _borrowOrigins.TryGetValue(n.Name, out var origin))
                return [origin];
            if (expr is TypedWrapOk { Value: { } wrapped } && expr.Type.IsBorrowErrorUnion)
            {
                var isMut = expr.Type.IsMutableBorrowLike;
                return OriginsOf(wrapped)
                    .Select(o => o with { IsMutable = isMut })
                    .ToList();
            }
            if (expr is TypedTry tryExpr && tryExpr.Type.IsBorrow)
                return OriginsOf(tryExpr.Operand);
            if (expr is TypedCatch catchExpr && catchExpr.Type.IsBorrowLike)
            {
                var isMut = catchExpr.Type.IsMutableBorrowLike;
                var origins = new List<BorrowOrigin>();
                foreach (var o in OriginsOf(catchExpr.Target))
                    origins.Add(o with { IsMutable = isMut });
                foreach (var o in OriginsOf(catchExpr.Fallback))
                    origins.Add(o with { IsMutable = isMut });
                return origins;
            }
            if (expr is TypedBufferOp { Kind: BufferOpKind.BufferGet or BufferOpKind.BufferGetMut } bufOp)
            {
                var isMut = bufOp.Kind == BufferOpKind.BufferGetMut;
                var recOrigins = bufOp.Buffer.Type.IsBorrow ? OriginsOf(bufOp.Buffer) : [];
                if (recOrigins.Count > 0)
                    return recOrigins.Select(ro => new BorrowOrigin(ro.TargetRoot, null, ro.TargetScopeDepth, isMut)).ToList();
                if (ReceiverOriginOf(bufOp.Buffer, isMut) is { } ro)
                    return [new BorrowOrigin(ro.TargetRoot, null, ro.TargetScopeDepth, isMut)];
                return [];
            }
            if (expr is TypedExternCall extCall && extCall.Type.IsBorrowLike)
            {
                var isMut = extCall.Type.IsMutableBorrowLike;
                var origins = new List<BorrowOrigin>();
                foreach (var arg in extCall.Arguments)
                {
                    if (!arg.Type.IsBorrowLike)
                        continue;
                    foreach (var ao in OriginsOf(arg))
                        origins.Add(new BorrowOrigin(ao.TargetRoot, null, ao.TargetScopeDepth, isMut));
                }
                return origins;
            }
            if (expr is TypedCall call && call.Type.IsBorrowLike)
            {
                var isMut = call.Type.IsMutableBorrowLike;
                var origins = new List<BorrowOrigin>();
                var startIdx = 0;
                if (call.HasSelf && call.Arguments.Count > 0)
                {
                    startIdx = 1;
                    var receiver = call.Arguments[0];
                    var recOrigins = receiver.Type.IsBorrowLike ? OriginsOf(receiver) : [];
                    if (recOrigins.Count > 0)
                    {
                        foreach (var ro in recOrigins)
                            origins.Add(new BorrowOrigin(ro.TargetRoot, null, ro.TargetScopeDepth, isMut));
                    }
                    else if (ReceiverOriginOf(receiver, isMut) is { } ro)
                    {
                        origins.Add(new BorrowOrigin(ro.TargetRoot, null, ro.TargetScopeDepth, isMut));
                    }
                }
                for (var i = startIdx; i < call.Arguments.Count; i++)
                {
                    var arg = call.Arguments[i];
                    if (!arg.Type.IsBorrowLike)
                        continue;
                    foreach (var ao in OriginsOf(arg))
                        origins.Add(new BorrowOrigin(ao.TargetRoot, null, ao.TargetScopeDepth, isMut));
                }
                return origins;
            }
            if (expr is TypedInterfaceCall ic && ic.Type.IsBorrowLike)
            {
                var isMut = ic.Type.IsMutableBorrowLike;
                var origins = new List<BorrowOrigin>();
                var recOrigins = ic.Receiver.Type.IsBorrowLike ? OriginsOf(ic.Receiver) : [];
                if (recOrigins.Count > 0)
                {
                    foreach (var ro in recOrigins)
                        origins.Add(new BorrowOrigin(ro.TargetRoot, null, ro.TargetScopeDepth, isMut));
                }
                else if (ReceiverOriginOf(ic.Receiver, isMut) is { } ro)
                {
                    origins.Add(new BorrowOrigin(ro.TargetRoot, null, ro.TargetScopeDepth, isMut));
                }
                foreach (var arg in ic.Arguments)
                {
                    if (!arg.Type.IsBorrowLike)
                        continue;
                    foreach (var ao in OriginsOf(arg))
                        origins.Add(new BorrowOrigin(ao.TargetRoot, null, ao.TargetScopeDepth, isMut));
                }
                return origins;
            }
            return [];
        }

        private static BorrowOrigin DeepestOrigin(List<BorrowOrigin> origins)
        {
            var deepest = origins[0];
            for (var i = 1; i < origins.Count; i++)
                if (origins[i].TargetScopeDepth > deepest.TargetScopeDepth)
                    deepest = origins[i];
            return deepest;
        }

        private BorrowOrigin? OriginOf(TypedExpression expr)
        {
            var origins = OriginsOf(expr);
            return origins.Count == 0 ? null : DeepestOrigin(origins);
        }

        private BorrowOrigin? ReceiverOriginOf(TypedExpression receiver, bool isMutable)
        {
            if (PathOf(receiver) is not { } path)
                return null;
            if (_borrowOrigins.TryGetValue(path.Root, out var baseOrigin))
                return new BorrowOrigin(baseOrigin.TargetRoot, CombinePaths(baseOrigin.FieldPath, path.FieldPath), baseOrigin.TargetScopeDepth, isMutable);
            var depth = _varDepth.TryGetValue(path.Root, out var d) ? d : -1;
            return new BorrowOrigin(path.Root, path.FieldPath, depth, isMutable);
        }

        private void AddActiveBorrow(ActiveBorrow borrow)
        {
            if (!_activeBorrows.Contains(borrow))
                _activeBorrows.Add(borrow);
        }

        private void RecordBorrows(string borrowVar, TypedExpression init, List<BorrowOrigin> origins, bool isMutable)
        {
            var deepest = DeepestOrigin(origins);
            _borrowOrigins[borrowVar] = deepest with { IsMutable = isMutable };
            foreach (var origin in origins)
                AddActiveBorrow(new ActiveBorrow(borrowVar, origin.TargetRoot, origin.FieldPath, isMutable, init.Span));
            // When reborrowing through a local/param borrow variable (e.g. &*r1 or &mut r1.f or id(r1)),
            // also block conflicting direct access via r1 while borrowVar is active.
            if (init is TypedBorrow b && PathOf(b.Operand) is { } direct && direct.Root != borrowVar)
                AddActiveBorrow(new ActiveBorrow(borrowVar, direct.Root, direct.FieldPath, isMutable, init.Span));
            else if (init is TypedExternCall extCall)
            {
                foreach (var arg in extCall.Arguments)
                {
                    if (arg.Type.IsBorrow && PathOf(arg) is { } argDirect && argDirect.Root != borrowVar && !origins.Any(o => o.TargetRoot == argDirect.Root))
                        AddActiveBorrow(new ActiveBorrow(borrowVar, argDirect.Root, null, isMutable, init.Span));
                }
            }
            else if (init is TypedCall call)
            {
                foreach (var arg in call.Arguments)
                {
                    if (arg.Type.IsBorrow && PathOf(arg) is { } argDirect && argDirect.Root != borrowVar && !origins.Any(o => o.TargetRoot == argDirect.Root))
                        AddActiveBorrow(new ActiveBorrow(borrowVar, argDirect.Root, null, isMutable, init.Span));
                }
            }
            else if (init is TypedInterfaceCall ic)
            {
                if (ic.Receiver.Type.IsBorrow && PathOf(ic.Receiver) is { } recDirect && recDirect.Root != borrowVar && !origins.Any(o => o.TargetRoot == recDirect.Root))
                    AddActiveBorrow(new ActiveBorrow(borrowVar, recDirect.Root, null, isMutable, init.Span));
                foreach (var arg in ic.Arguments)
                {
                    if (arg.Type.IsBorrow && PathOf(arg) is { } argDirect && argDirect.Root != borrowVar && !origins.Any(o => o.TargetRoot == argDirect.Root))
                        AddActiveBorrow(new ActiveBorrow(borrowVar, argDirect.Root, null, isMutable, init.Span));
                }
            }
        }

        private void RemoveBorrowsFor(string varName)
        {
            _activeBorrows.RemoveAll(b => b.BorrowVar == varName);
            _borrowOrigins.Remove(varName);
        }

        private static List<ActiveBorrow> MergeBorrows(List<ActiveBorrow> a, List<ActiveBorrow> b)
        {
            var merged = new List<ActiveBorrow>(a);
            foreach (var item in b)
                if (!merged.Contains(item))
                    merged.Add(item);
            return merged;
        }

        private static Dictionary<string, BorrowOrigin> MergeOrigins(Dictionary<string, BorrowOrigin> a, Dictionary<string, BorrowOrigin> b)
        {
            var merged = new Dictionary<string, BorrowOrigin>(a, StringComparer.Ordinal);
            foreach (var (key, origin) in b)
            {
                if (!merged.TryGetValue(key, out var existing) || origin.TargetScopeDepth > existing.TargetScopeDepth)
                    merged[key] = origin;
            }
            return merged;
        }

        private static TypedName? MutableBorrowSourceName(TypedExpression expr) => expr switch
        {
            TypedName src when src.Type.IsMutableBorrowLike => src,
            TypedWrapOk { Value: TypedName src } when src.Type.IsMutableBorrowLike => src,
            TypedTry { Operand: TypedName src } when src.Type.IsMutableBorrowLike => src,
            _ => null,
        };

        private void ConsumeBorrow(string newVar, TypedExpression init, bool? targetIsMutable = null)
        {
            if (MutableBorrowSourceName(init) is { } src && src.Name != newVar)
            {
                if (_moved.Contains(src.Name))
                    return;
                if (_loopOuterVars.TryPeek(out var outer) && outer.Contains(src.Name))
                {
                    Error(UseAfterMove, $"Cannot move '{src.Name}' inside a loop because it is declared outside the loop.", init.Span);
                    return;
                }
                var isMutable = targetIsMutable ?? true;
                // Moving a &mut borrow (or !&mut T) transfers exclusivity (or narrows to &T) from src to newVar.
                for (var idx = 0; idx < _activeBorrows.Count; idx++)
                {
                    if (_activeBorrows[idx].BorrowVar == src.Name)
                        _activeBorrows[idx] = _activeBorrows[idx] with { BorrowVar = newVar, IsMutable = isMutable };
                }
                if (_borrowOrigins.Remove(src.Name, out var origin))
                    _borrowOrigins[newVar] = origin with { IsMutable = isMutable };
                _moved.Add(src.Name);
                _movedSpans[src.Name] = init.Span;
            }
        }

        private void ConsumeValue(TypedExpression expr, bool reportIfMoved = false)
        {
            if (!expr.Type.NeedsDrop || expr.Type.IsRc)
                return;
            if (expr is TypedName name)
            {
                if (_moved.Contains(name.Name))
                {
                    if (reportIfMoved)
                    {
                        IReadOnlyList<DiagnosticLabel>? labels = _movedSpans.TryGetValue(name.Name, out var movedAt) && movedAt.Length > 0
                            ? [new DiagnosticLabel(movedAt, "value moved here")]
                            : null;
                        Error(UseAfterMove, $"Use of moved value '{name.Name}'.", name.Span, labels,
                            $"pass '&{name.Name}' to borrow instead of moving");
                    }
                    return;
                }
                if (FindActiveBorrow(name.Name) is { } active)
                {
                    Error(BorrowError, $"Cannot move '{name.Name}' while it is borrowed.", name.Span, BorrowLabels(active));
                    return;
                }
                if (name.Name == "self" && _hasSelf && !_movesSelf)
                {
                    Error(CannotMove, "Cannot move out of 'self'.", name.Span);
                    return;
                }
                if (_loopOuterVars.TryPeek(out var outer) && outer.Contains(name.Name))
                {
                    Error(UseAfterMove, $"Cannot move '{name.Name}' inside a loop because it is declared outside the loop.", name.Span);
                    return;
                }
                _moved.Add(name.Name);
                _movedSpans[name.Name] = name.Span;
            }
            else if (expr is TypedField or TypedIndex or TypedDeref)
            {
                Error(CannotMove, "Cannot move an owning value out of a borrowed value, field, or array element.", expr.Span);
            }
        }

        public bool DeclareParameter(string name, LumenType type)
        {
            if (!_scope.TryAdd(name, type))
                return false;
            if (type.IsBorrowLike)
            {
                _varDepth[name] = -1;
                _borrowOrigins[name] = new BorrowOrigin(name, null, -1, type.IsMutableBorrowLike);
                _hasBorrowInScope = true;
            }
            else
            {
                _varDepth[name] = 0;
            }
            return true;
        }

        public void DeclareSelf(LumenType type, bool movesSelf = false)
        {
            _scope["self"] = type;
            _varDepth["self"] = movesSelf ? 0 : -1;
            _hasSelf = true;
            _movesSelf = movesSelf;
        }

        private void Error(
            string code,
            string message,
            TextSpan span,
            IReadOnlyList<DiagnosticLabel>? labels = null,
            string? hint = null) =>
            Report(diagnostics, code, message, span, labels, hint, filePath);

        public LumenType ExpressionType(Expression expression) => Finalize(Infer(expression, allowVoid: false)).Type;

        public TypedExpression FinalizeExpression(Expression expression) => Finalize(Infer(expression, allowVoid: false));

        public TypedExpression Initializer(Expression expression, LumenType type)
        {
            var value = Coerce(Infer(expression, allowVoid: false), type);
            ConsumeValue(value);
            return value;
        }

        public TypedReturn ExpressionReturn(Expression expression)
        {
            var value = Coerce(Infer(expression, allowVoid: false), returnType);
            ConsumeValue(value);
            if (value.Type.IsBorrowLike && OriginOf(value) is { TargetScopeDepth: >= 0 })
                Error(BorrowError, "Cannot return a borrow to a local variable.", expression.Span,
                    hint: "return an owned value or wrap it in 'shared(...)' instead");
            return new TypedReturn(value, expression.Span);
        }

        // ---- Statements ----------------------------------------------------------------------

        public TypedStatement? Statement(Statement statement)
        {
            switch (statement)
            {
                case LetStatement let:
                    return Let(let);
                case ExpressionStatement expr:
                    var value = Finalize(Infer(expr.Expression, allowVoid: true));
                    return new TypedExpressionStatement(value, expr.Span);
                case ReturnStatement ret:
                    return Return(ret);
                case IfStatement ifStatement:
                    return If(ifStatement);
                case LoopStatement loopStatement:
                    return Loop(loopStatement);
                case BreakStatement brk:
                    if (_loopDepth == 0)
                    {
                        Error(ControlFlowOutsideLoop, "'break' is only allowed inside a loop.", brk.Span);
                        return null;
                    }
                    return new TypedBreak(brk.Span);
                case ContinueStatement cont:
                    if (_loopDepth == 0)
                    {
                        Error(ControlFlowOutsideLoop, "'continue' is only allowed inside a loop.", cont.Span);
                        return null;
                    }
                    return new TypedContinue(cont.Span);
                case CatchStatement catchStatement:
                    return CatchStmt(catchStatement);
                case AssignStatement assign:
                    return Assign(assign);
                case FunctionDeclaration nested:
                    Error(NestedFunction, "Functions can only be declared at the top level.", nested.Span);
                    return null;
                case ConstStatement nestedConst:
                    if (nestedConst.Initializer is StructTypeExpression or InterfaceTypeExpression or ErrorSetTypeExpression)
                        Error(NestedFunction, "Types can only be declared at the top level.", nestedConst.Span);
                    else
                        Error(ComptimeError, "'const' declarations are currently only supported at the top level.", nestedConst.Span);
                    return null;
                default:
                    throw new ArgumentOutOfRangeException(nameof(statement), statement.GetType().Name, null);
            }
        }

        private TypedStatement? Let(LetStatement let)
        {
            TypedExpression init;
            LumenType? declared = null;
            if (let.Type is not null)
            {
                declared = comptime.ResolveType(let.Type, comptimeEnv, allowMetaType: isComptime);
                init = Coerce(Infer(let.Initializer, allowVoid: false), declared);
            }
            else
                init = Finalize(Infer(let.Initializer, allowVoid: false));

            if (IsReservedBuiltin(let.Name) || hasMath && let.Name == "sqrt")
                Error(BuiltinNameReserved, $"'{let.Name}' is a built-in and cannot be declared.", let.Span);
            else if (_scope.ContainsKey(let.Name))
                Error(DuplicateName, $"'{let.Name}' is already declared.", let.Span);
            else
            {
                // Declared even if the initializer failed, to avoid cascading unknown-name errors.
                var type = declared ?? init.Type;
                _scope[let.Name] = type;
                _varDepth[let.Name] = CurrentDepth;
                _moved.Remove(let.Name);
                _movedSpans.Remove(let.Name);
                ConsumeValue(init);
                if (type.IsBorrowLike)
                {
                    _hasBorrowInScope = true;
                    if (MutableBorrowSourceName(init) is not null)
                        ConsumeBorrow(let.Name, init, type.IsMutableBorrowLike);
                    else if (OriginsOf(init) is { Count: > 0 } origins)
                    {
                        var deepest = DeepestOrigin(origins);
                        if (deepest.TargetScopeDepth > CurrentDepth)
                            Error(BorrowError, $"Borrow '{let.Name}' would outlive its referent '{deepest.TargetRoot}'.", let.Span);
                        else
                            RecordBorrows(let.Name, init, origins, type.IsMutableBorrowLike);
                    }
                }
                if (_blockLocals.TryPeek(out var added))
                    added.Add(let.Name);
                return new TypedLet(let.Name, init, let.Span);
            }

            return null;
        }

        private TypedStatement? Assign(AssignStatement assign)
        {
            var isPlainNameTarget = assign.Target is NameExpression && assign.Operator is null;
            TypedExpression target;
            var targetWasMoved = false;
            var savedInPlace = _inPlaceExpr;
            _inPlaceExpr = true;
            try
            {
                if (isPlainNameTarget)
                {
                    _skipMovedCheck = true;
                    try { target = Infer(assign.Target, allowVoid: false); }
                    finally { _skipMovedCheck = false; }
                    if (target is TypedName tn)
                        targetWasMoved = _moved.Contains(tn.Name);
                }
                else
                    target = Infer(assign.Target, allowVoid: false);
            }
            finally { _inPlaceExpr = savedInPlace; }

            List<ActiveBorrow>? temporarilyReleased = null;
            if (isPlainNameTarget && target is TypedName borrowLhs && target.Type.IsBorrowLike
                && !NllLiveness.CollectExpressionVars(assign.Value).Contains(borrowLhs.Name))
            {
                temporarilyReleased = _activeBorrows.Where(b => b.BorrowVar == borrowLhs.Name).ToList();
                if (temporarilyReleased.Count > 0)
                    _activeBorrows.RemoveAll(b => b.BorrowVar == borrowLhs.Name);
                else
                    temporarilyReleased = null;
            }

            void RestoreTemporaryRelease()
            {
                if (temporarilyReleased is not null)
                    _activeBorrows.AddRange(temporarilyReleased);
            }

            var value = Infer(assign.Value, allowVoid: false);
            if (target is TypedError)
            {
                RestoreTemporaryRelease();
                return null;
            }

            if (target is not (TypedName or TypedField or TypedIndex or TypedDeref) || target is TypedName { Name: "self" } && _hasSelf)
            {
                RestoreTemporaryRelease();
                Error(NotAssignable, "The left side of an assignment must be a variable, field, array element, or dereference.", assign.Target.Span);
                return null;
            }

            if (target is TypedDeref deref && (!deref.Operand.Type.IsShared && !deref.Operand.Type.IsSlot && !deref.Operand.Type.IsMutable || IsThroughReadOnlyBorrow(deref.Operand)))
            {
                RestoreTemporaryRelease();
                Error(BorrowViolation, "Cannot mutate through a read-only borrow.", assign.Target.Span, hint: "use '&mut' to allow mutation");
                return null;
            }

            if (target is TypedField or TypedIndex && IsThroughReadOnlyBorrow(target))
            {
                RestoreTemporaryRelease();
                Error(BorrowViolation, "Cannot mutate through a read-only borrow.", assign.Target.Span, hint: "use '&mut' to allow mutation");
                return null;
            }

            if (target is TypedName targetLocal && !target.Type.IsBorrowLike && FindActiveBorrow(targetLocal.Name) is { } activeReassign)
            {
                RestoreTemporaryRelease();
                Error(BorrowViolation, $"Cannot reassign '{targetLocal.Name}' while it is borrowed.", assign.Target.Span, BorrowLabels(activeReassign));
                return null;
            }

            if (target is TypedField or TypedIndex or TypedDeref && PathOf(target) is { } mutatedPath && FindActiveBorrow(mutatedPath.Root, mutatedPath.FieldPath) is { } activeMut)
            {
                RestoreTemporaryRelease();
                Error(BorrowViolation, $"Cannot mutate '{mutatedPath.Root}' while it is borrowed.", assign.Target.Span, BorrowLabels(activeMut));
                return null;
            }

            if (isConst && target is TypedField or TypedIndex && IsOnSelf(target))
            {
                RestoreTemporaryRelease();
                Error(ConstViolation, "A const method cannot modify receiver fields.", assign.Target.Span);
                return null;
            }

            if (assign.Operator is not null && (target.Type.IsStruct || target.Type.IsInterface))
            {
                RestoreTemporaryRelease();
                Error(StructNotSupported, "Compound assignment is not supported for structs or interfaces.", assign.Span);
                return null;
            }

            if (assign.Operator is not null && !target.Type.IsInteger && !target.Type.IsFloat)
            {
                RestoreTemporaryRelease();
                Error(TypeMismatch, $"Compound assignment is not supported for type '{target.Type}'.", assign.Span);
                return null;
            }

            var coerced = Coerce(value, target.Type);
            if (coerced is TypedError)
            {
                RestoreTemporaryRelease();
                return null;
            }
            if (assign.Operator is null)
            {
                ConsumeValue(coerced);
                if (target.Type.IsBorrowLike && target is TypedName borrowTarget
                    && !(coerced is TypedName selfBorrow && selfBorrow.Name == borrowTarget.Name)
                    && OriginsOf(coerced) is { Count: > 0 } origins)
                {
                    var deepest = DeepestOrigin(origins);
                    var targetDepth = _varDepth.TryGetValue(borrowTarget.Name, out var td) ? td : -1;
                    if (deepest.TargetScopeDepth > targetDepth)
                    {
                        RestoreTemporaryRelease();
                        Error(BorrowError, $"Borrow assigned to '{borrowTarget.Name}' does not live long enough.", assign.Span);
                        return null;
                    }
                    RemoveBorrowsFor(borrowTarget.Name);
                    if (MutableBorrowSourceName(coerced) is not null)
                        ConsumeBorrow(borrowTarget.Name, coerced, target.Type.IsMutableBorrowLike);
                    else
                        RecordBorrows(borrowTarget.Name, coerced, origins, target.Type.IsMutableBorrowLike);
                }
                if (target is TypedName lhsName)
                {
                    if (!(targetWasMoved && coerced is TypedName rhsName && rhsName.Name == lhsName.Name))
                    {
                        _moved.Remove(lhsName.Name);
                        _movedSpans.Remove(lhsName.Name);
                    }
                }
            }
            return new TypedAssign(target, assign.Operator, coerced, assign.Span);
        }

        private TypedStatement? Return(ReturnStatement ret)
        {
            var value = ret.Value is null ? null : Infer(ret.Value, allowVoid: false);

            if (current is null)
            {
                Error(ReturnOutsideFunction, "'return' is only allowed inside a function.", ret.Span);
                return null;
            }

            if (returnType.IsErrorUnion && returnType.PayloadType!.Kind == TypeKind.Void && ret.Value is null)
                return new TypedReturn(new TypedWrapOk(null, returnType, ret.Span), ret.Span);

            var returnsValue = returnType.Kind != TypeKind.Void;
            if (returnsValue != (ret.Value is not null))
            {
                Error(
                    ReturnValueMismatch,
                    returnsValue
                        ? $"Function '{current.Name}' must return a value."
                        : $"Function '{current.Name}' does not return a value.",
                    ret.Span);
                return null;
            }

            var coercedReturn = value is null ? null : Coerce(value, returnType);
            if (coercedReturn is not null)
            {
                ConsumeValue(coercedReturn);
                if (coercedReturn.Type.IsBorrowLike && OriginOf(coercedReturn) is { TargetScopeDepth: >= 0 })
                {
                    Error(BorrowError, "Cannot return a borrow to a local variable.", ret.Span,
                        hint: "return an owned value or wrap it in 'shared(...)' instead");
                    return null;
                }
            }
            return new TypedReturn(coercedReturn, ret.Span);
        }

        private TypedStatement If(IfStatement ifStatement)
        {
            var condition = Coerce(Infer(ifStatement.Condition, allowVoid: false), LumenType.Bool);
            var beforeMoved = new HashSet<string>(_moved, StringComparer.Ordinal);
            var beforeMovedSpans = new Dictionary<string, TextSpan>(_movedSpans, StringComparer.Ordinal);
            var beforeBorrows = new List<ActiveBorrow>(_activeBorrows);
            var beforeOrigins = new Dictionary<string, BorrowOrigin>(_borrowOrigins, StringComparer.Ordinal);

            var thenBody = Block(ifStatement.ThenBody);
            var thenReturns = AlwaysReturns(ifStatement.ThenBody);
            var afterThenMoved = new HashSet<string>(_moved, StringComparer.Ordinal);
            var afterThenMovedSpans = new Dictionary<string, TextSpan>(_movedSpans, StringComparer.Ordinal);
            var afterThenBorrows = new List<ActiveBorrow>(_activeBorrows);
            var afterThenOrigins = new Dictionary<string, BorrowOrigin>(_borrowOrigins, StringComparer.Ordinal);

            List<TypedStatement>? elseBody = null;
            if (ifStatement.ElseBody is not null)
            {
                _moved = new HashSet<string>(beforeMoved, StringComparer.Ordinal);
                _movedSpans = new Dictionary<string, TextSpan>(beforeMovedSpans, StringComparer.Ordinal);
                _activeBorrows = new List<ActiveBorrow>(beforeBorrows);
                _borrowOrigins = new Dictionary<string, BorrowOrigin>(beforeOrigins, StringComparer.Ordinal);
                elseBody = Block(ifStatement.ElseBody);
                var elseReturns = AlwaysReturns(ifStatement.ElseBody);
                if (thenReturns && !elseReturns)
                {
                    // Keep state from else branch.
                }
                else if (!thenReturns && elseReturns)
                {
                    _moved = afterThenMoved;
                    _movedSpans = afterThenMovedSpans;
                    _activeBorrows = afterThenBorrows;
                    _borrowOrigins = afterThenOrigins;
                }
                else
                {
                    _moved.UnionWith(afterThenMoved);
                    foreach (var (k, v) in afterThenMovedSpans)
                        _movedSpans.TryAdd(k, v);
                    _activeBorrows = MergeBorrows(_activeBorrows, afterThenBorrows);
                    _borrowOrigins = MergeOrigins(_borrowOrigins, afterThenOrigins);
                }
            }
            else
            {
                _moved = beforeMoved;
                _movedSpans = beforeMovedSpans;
                _activeBorrows = beforeBorrows;
                _borrowOrigins = beforeOrigins;
                if (!thenReturns)
                {
                    _moved.UnionWith(afterThenMoved);
                    foreach (var (k, v) in afterThenMovedSpans)
                        _movedSpans.TryAdd(k, v);
                    _activeBorrows = MergeBorrows(_activeBorrows, afterThenBorrows);
                    _borrowOrigins = MergeOrigins(_borrowOrigins, afterThenOrigins);
                }
            }

            return new TypedIf(condition, thenBody, elseBody, ifStatement.Span);
        }

        private void PopBlockLocals(List<string> added)
        {
            _blockLocals.Pop();
            foreach (var name in added)
            {
                _scope.Remove(name);
                _varDepth.Remove(name);
                _moved.Remove(name);
                _movedSpans.Remove(name);
                RemoveBorrowsFor(name);
            }
        }

        private TypedStatement Loop(LoopStatement loop)
        {
            var outerAdded = new List<string>();
            _blockLocals.Push(outerAdded);
            try
            {
                var init = loop.Init is null ? null : Statement(loop.Init);

                var loopLiveAfter = new HashSet<string>(_liveAfterCurrentStmt, StringComparer.Ordinal);
                if (loop.Condition is not null) loopLiveAfter.UnionWith(NllLiveness.CollectExpressionVars(loop.Condition));
                if (loop.Step is not null) loopLiveAfter.UnionWith(NllLiveness.CollectStatementVars(loop.Step));
                loopLiveAfter.UnionWith(NllLiveness.CollectBlockVars(loop.Body));

                var outerSnapshot = new HashSet<string>(_scope.Keys, StringComparer.Ordinal);
                var beforeMoved = new HashSet<string>(_moved, StringComparer.Ordinal);
                var beforeMovedSpans = new Dictionary<string, TextSpan>(_movedSpans, StringComparer.Ordinal);
                var beforeBorrows = new List<ActiveBorrow>(_activeBorrows);
                var beforeOrigins = new Dictionary<string, BorrowOrigin>(_borrowOrigins, StringComparer.Ordinal);
                var diagCountBeforePass1 = diagnostics.Count;

                var savedLive = _liveAfterCurrentStmt;
                _liveAfterCurrentStmt = loopLiveAfter;
                _loopOuterVars.Push(outerSnapshot);
                TypedExpression? condition;
                List<TypedStatement> body;
                TypedStatement? step;
                try
                {
                    condition = loop.Condition is null
                        ? null
                        : Coerce(Infer(loop.Condition, allowVoid: false), LumenType.Bool);
                    _loopDepth++;
                    try
                    {
                        body = Block(loop.Body, loopLiveAfter);
                    }
                    finally
                    {
                        _loopDepth--;
                    }
                    step = loop.Step is null ? null : Statement(loop.Step);

                    var mergedMoved = new HashSet<string>(_moved, StringComparer.Ordinal);
                    mergedMoved.UnionWith(beforeMoved);
                    var mergedMovedSpans = new Dictionary<string, TextSpan>(_movedSpans, StringComparer.Ordinal);
                    foreach (var (k, v) in beforeMovedSpans)
                        mergedMovedSpans.TryAdd(k, v);
                    var mergedBorrows = MergeBorrows(_activeBorrows, beforeBorrows);
                    var mergedOrigins = MergeOrigins(_borrowOrigins, beforeOrigins);

                    if (diagnostics.Count == diagCountBeforePass1 && mergedBorrows.Count > beforeBorrows.Count)
                    {
                        _moved = new HashSet<string>(mergedMoved, StringComparer.Ordinal);
                        _movedSpans = new Dictionary<string, TextSpan>(mergedMovedSpans, StringComparer.Ordinal);
                        _activeBorrows = new List<ActiveBorrow>(mergedBorrows);
                        _borrowOrigins = new Dictionary<string, BorrowOrigin>(mergedOrigins, StringComparer.Ordinal);

                        if (loop.Condition is not null)
                            _ = Coerce(Infer(loop.Condition, allowVoid: false), LumenType.Bool);
                        _loopDepth++;
                        try
                        {
                            _ = Block(loop.Body, loopLiveAfter);
                        }
                        finally
                        {
                            _loopDepth--;
                        }
                        if (loop.Step is not null)
                            _ = Statement(loop.Step);

                        _moved.UnionWith(mergedMoved);
                        foreach (var (k, v) in mergedMovedSpans)
                            _movedSpans.TryAdd(k, v);
                        _activeBorrows = MergeBorrows(_activeBorrows, mergedBorrows);
                        _borrowOrigins = MergeOrigins(_borrowOrigins, mergedOrigins);
                    }
                    else
                    {
                        _moved = mergedMoved;
                        _movedSpans = mergedMovedSpans;
                        _activeBorrows = mergedBorrows;
                        _borrowOrigins = mergedOrigins;
                    }
                }
                finally
                {
                    _loopOuterVars.Pop();
                    _liveAfterCurrentStmt = savedLive;
                }

                return new TypedLoop(init, condition, step, body, loop.Span);
            }
            finally
            {
                PopBlockLocals(outerAdded);
            }
        }

        private TypedStatement? CatchStmt(CatchStatement catchStatement)
        {
            var target = Infer(catchStatement.Target, allowVoid: false);
            if (target is TypedError)
                return null;
            if (!target.Type.IsErrorUnion)
            {
                Error(TypeMismatch, $"'catch' requires an error union ('!T' or '!void'), got '{target.Type}'.", catchStatement.Target.Span);
                return null;
            }

            var added = new List<string>();
            var before = new HashSet<string>(_moved, StringComparer.Ordinal);
            var beforeMovedSpans = new Dictionary<string, TextSpan>(_movedSpans, StringComparer.Ordinal);
            var beforeBorrows = new List<ActiveBorrow>(_activeBorrows);
            var beforeOrigins = new Dictionary<string, BorrowOrigin>(_borrowOrigins, StringComparer.Ordinal);
            _blockLocals.Push(added);
            try
            {
                if (catchStatement.ErrorName is { } errorName)
                {
                    var errType = target.Type.ErrorSet?.Type ?? LumenType.ErrorValue;
                    if (IsReservedBuiltin(errorName) || hasMath && errorName == "sqrt")
                        Error(BuiltinNameReserved, $"'{errorName}' is a built-in and cannot be declared.", catchStatement.Span);
                    else if (!_scope.TryAdd(errorName, errType))
                        Error(DuplicateName, $"'{errorName}' is already declared.", catchStatement.Span);
                    else
                    {
                        _varDepth[errorName] = CurrentDepth;
                        added.Add(errorName);
                    }
                }

                var body = AnalyzeStatements(catchStatement.Body, _liveAfterCurrentStmt);
                if (AlwaysReturns(catchStatement.Body))
                {
                    _moved = before;
                    _movedSpans = beforeMovedSpans;
                    _activeBorrows = beforeBorrows;
                    _borrowOrigins = beforeOrigins;
                }
                else
                {
                    _moved.UnionWith(before);
                    foreach (var (k, v) in beforeMovedSpans)
                        _movedSpans.TryAdd(k, v);
                    _activeBorrows = MergeBorrows(_activeBorrows, beforeBorrows);
                    _borrowOrigins = MergeOrigins(_borrowOrigins, beforeOrigins);
                }
                return new TypedCatchStatement(target, catchStatement.ErrorName, body, catchStatement.Span);
            }
            finally
            {
                PopBlockLocals(added);
            }
        }

        private List<TypedStatement> Block(IReadOnlyList<Statement> statements, HashSet<string>? liveAfterBlock = null)
        {
            var added = new List<string>();
            _blockLocals.Push(added);
            try
            {
                return AnalyzeStatements(statements, liveAfterBlock ?? _liveAfterCurrentStmt);
            }
            finally
            {
                PopBlockLocals(added);
            }
        }

        // ---- Expressions ---------------------------------------------------------------------

        // May return an untyped (literal) expression; callers decide with Coerce or Finalize.
        private TypedExpression Infer(Expression expression, bool allowVoid)
        {
            switch (expression)
            {
                case IntegerLiteral literal:
                    if (!Int128.TryParse(literal.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                        || value > LumenType.U64.MaxValue)
                    {
                        Error(LiteralOutOfRange, $"Integer literal '{literal.Text}' is out of range.", literal.Span);
                        return new TypedError(literal.Span);
                    }

                    return new TypedInt(value, LumenType.UntypedInt, literal.Span);

                case FloatLiteral literal:
                    var number = double.Parse(literal.Text, CultureInfo.InvariantCulture);
                    if (double.IsInfinity(number))
                    {
                        Error(LiteralOutOfRange, $"Float literal '{literal.Text}' is out of range.", literal.Span);
                        return new TypedError(literal.Span);
                    }

                    return new TypedFloat(number, LumenType.UntypedFloat, literal.Span);

                case BoolLiteral literal:
                    return new TypedBool(literal.Value, literal.Span);

                case StringLiteral literal:
                    return new TypedString(UnescapeString(literal.Text), literal.Span);

                case NameExpression name:
                    if (!_scope.TryGetValue(name.Name, out var type))
                    {
                        if (_hasSelf && _scope["self"].Struct is { } selfStruct)
                        {
                            var index = selfStruct.FieldIndex(name.Name);
                            if (index >= 0)
                            {
                                var selfField = new TypedField(new TypedName("self", selfStruct.Type, name.Span), index, selfStruct.Fields[index].Type, name.Span);
                                CheckNotMutablyBorrowed(selfField);
                                return selfField;
                            }
                        }
                        if (comptimeEnv is not null && comptimeEnv.TryGetValue(name.Name, out var bound))
                        {
                            if (bound is ComptimeValue.TypeValue boundType)
                            {
                                if (isComptime)
                                    return new TypedLoadType(boundType.Value, name.Span);
                                Error(TypeMismatch, $"Type '{name.Name}' cannot be used as a runtime value.", name.Span);
                                return new TypedError(name.Span);
                            }
                            return bound.ToTypedExpression(name.Span);
                        }
                        if (isComptime && comptime.TryResolveConst(name.Name, out var lazyConst))
                        {
                            if (lazyConst is ComptimeValue.TypeValue lazyType)
                                return new TypedLoadType(lazyType.Value, name.Span);
                            return lazyConst.ToTypedExpression(name.Span);
                        }
                        if (isComptime && comptime.TryResolveTypeValue(name.Name, out var resolvedType))
                            return new TypedLoadType(resolvedType, name.Span);
                        if (name.Name == "self")
                        {
                            Error(SelfOutsideMethod, "'self' is only available inside instance methods.", name.Span);
                            return new TypedError(name.Span);
                        }

                        Error(UnknownName, $"Unknown name '{name.Name}'.", name.Span);
                        return new TypedError(name.Span);
                    }

                    if (!_skipMovedCheck && _moved.Contains(name.Name))
                    {
                        IReadOnlyList<DiagnosticLabel>? labels = _movedSpans.TryGetValue(name.Name, out var movedAt) && movedAt.Length > 0
                            ? [new DiagnosticLabel(movedAt, "value moved here")]
                            : null;
                        var hint = !type.IsBorrow ? $"pass '&{name.Name}' to borrow instead of moving" : null;
                        Error(UseAfterMove, $"Use of moved value '{name.Name}'.", name.Span, labels, hint);
                        return new TypedError(name.Span);
                    }

                    if (!_skipMovedCheck && !_inPlaceExpr && FindActiveBorrow(name.Name, null, mutableOnly: true) is { } activeRead)
                        Error(BorrowViolation, $"Cannot read '{name.Name}' while it is mutably borrowed.", name.Span, BorrowLabels(activeRead));

                    return type.Kind == TypeKind.Error
                        ? new TypedError(name.Span)
                        : new TypedName(name.Name, type, name.Span);

                case UnaryExpression unary:
                    return Negate(unary);

                case BorrowExpression borrow:
                    return Borrow(borrow);

                case DerefExpression deref:
                    return Deref(deref);

                case SharedExpression sharedExpr:
                    return NewShared(sharedExpr);

                case WeakExpression weakExpr:
                    return MakeWeak(weakExpr);

                case TryExpression tryExpr:
                    return Try(tryExpr, allowVoid);

                case CatchExpression catchExpr:
                    return Catch(catchExpr);

                case BinaryExpression binary:
                    return Binary(binary);

                case CallExpression call:
                    return Call(call, allowVoid);

                case MemberExpression member:
                    return Member(member);

                case MethodCallExpression methodCall:
                    return MethodCall(methodCall, allowVoid);

                case StructLiteral literal:
                    return Literal(literal);

                case ArrayLiteral literal:
                    return Array(literal);

                case IndexExpression index:
                    return Index(index);

                case ErrorTagExpression errorTag:
                    return new TypedErrorTag($"error.{errorTag.Name}", errorTag.Name, LumenType.ErrorValue, errorTag.Span);

                case ErrorSetTypeExpression:
                    Error(NestedFunction, "Error sets can only be declared at the top level.", expression.Span);
                    return new TypedError(expression.Span);

                case StructTypeExpression or InterfaceTypeExpression:
                    if (!isComptime)
                    {
                        Error(ComptimeError, "Type expressions can only be used in comptime contexts.", expression.Span);
                        return new TypedError(expression.Span);
                    }
                    var typeExprId = comptime.RegisterTypeExpression(expression);
                    var capturedNames = new List<string>();
                    var capturedValues = new List<TypedExpression>();
                    foreach (var (varName, varType) in _scope)
                    {
                        if (varType.Kind is TypeKind.Error or TypeKind.Void || varType.IsInterface || varType.IsBorrow || varType.IsRc || varType.IsMemoryHandle)
                            continue;
                        capturedNames.Add(varName);
                        capturedValues.Add(new TypedName(varName, varType, expression.Span));
                    }
                    return new TypedMakeType(typeExprId, capturedNames, capturedValues, expression.Span);

                case TypeExpression typeExpr:
                    if (!isComptime)
                    {
                        Error(ComptimeError, "Type expressions can only be used in comptime contexts.", expression.Span);
                        return new TypedError(expression.Span);
                    }
                    var resolvedTypeExpr = comptime.ResolveType(typeExpr.Type, comptimeEnv);
                    return resolvedTypeExpr.Kind == TypeKind.Error
                        ? new TypedError(typeExpr.Span)
                        : new TypedLoadType(resolvedTypeExpr, typeExpr.Span);

                default:
                    throw new ArgumentOutOfRangeException(nameof(expression), expression.GetType().Name, null);
            }
        }

        private TypedExpression Borrow(BorrowExpression borrow)
        {
            var savedInPlace = _inPlaceExpr;
            _inPlaceExpr = true;
            TypedExpression operand;
            try { operand = Infer(borrow.Operand, allowVoid: false); }
            finally { _inPlaceExpr = savedInPlace; }
            if (operand is TypedError)
                return operand;
            if (operand is not (TypedName or TypedField or TypedIndex or TypedDeref))
            {
                Error(BorrowError, "Cannot borrow a temporary value; operand must be a variable, field, or array element.", borrow.Operand.Span);
                return new TypedError(borrow.Span);
            }
            if (operand.Type.IsBorrow)
            {
                Error(BorrowError, "Nested borrow expressions are not supported.", borrow.Span);
                return new TypedError(borrow.Span);
            }
            if (PathOf(operand) is { } path)
            {
                if (borrow.IsMutable)
                {
                    if (IsThroughReadOnlyBorrow(operand) || (isConst && IsOnSelf(operand)))
                    {
                        Error(BorrowViolation, "Cannot take a mutable borrow of a read-only value.", borrow.Span);
                        return new TypedError(borrow.Span);
                    }
                    if (FindActiveBorrow(path.Root, path.FieldPath) is { } activeMutBorrow)
                    {
                        Error(BorrowViolation, $"Cannot mutably borrow '{path.Root}' while it is already borrowed.", borrow.Span, BorrowLabels(activeMutBorrow));
                        return new TypedError(borrow.Span);
                    }
                }
                else if (FindActiveBorrow(path.Root, path.FieldPath, mutableOnly: true) is { } activeReadBorrow)
                {
                    Error(BorrowViolation, $"Cannot borrow '{path.Root}' while it is mutably borrowed.", borrow.Span, BorrowLabels(activeReadBorrow));
                    return new TypedError(borrow.Span);
                }
            }

            return new TypedBorrow(operand, borrow.IsMutable, LumenType.Borrow(operand.Type, borrow.IsMutable), borrow.Span);
        }

        private TypedExpression Deref(DerefExpression deref)
        {
            var operand = Infer(deref.Operand, allowVoid: false);
            if (operand is TypedError)
                return operand;
            if (!operand.Type.IsBorrow && !operand.Type.IsShared && !operand.Type.IsSlot)
            {
                Error(TypeMismatch, $"Cannot dereference non-borrow type '{operand.Type}'.", deref.Operand.Span);
                return new TypedError(deref.Span);
            }
            return new TypedDeref(operand, operand.Type.InnerType!, deref.Span);
        }

        private TypedExpression NewShared(SharedExpression sharedExpr)
        {
            var value = Finalize(Infer(sharedExpr.Operand, allowVoid: false));
            if (value is TypedError)
                return value;
            if (value.Type.Kind is TypeKind.Void || value.Type.IsBorrow || value.Type.IsRc || value.Type.IsInterface || value.Type.IsErrorUnion)
            {
                Error(StructNotSupported, $"Cannot wrap '{value.Type}' in 'shared'.", sharedExpr.Operand.Span);
                return new TypedError(sharedExpr.Span);
            }
            ConsumeValue(value);
            return new TypedNewShared(value, LumenType.Shared(value.Type), sharedExpr.Span);
        }

        private TypedExpression MakeWeak(WeakExpression weakExpr)
        {
            var source = Infer(weakExpr.Operand, allowVoid: false);
            if (source is TypedError)
                return source;
            if (!source.Type.IsShared)
            {
                Error(TypeMismatch, $"'weak' requires a 'shared' value, got '{source.Type}'.", weakExpr.Operand.Span);
                return new TypedError(weakExpr.Span);
            }
            return new TypedMakeWeak(source, LumenType.Weak(source.Type.InnerType!), weakExpr.Span);
        }

        private TypedExpression Try(TryExpression tryExpr, bool allowVoid)
        {
            var operand = Infer(tryExpr.Operand, allowVoid: false);
            if (operand is TypedError)
                return operand;
            if (!operand.Type.IsErrorUnion)
            {
                Error(TypeMismatch, $"'try' requires an error union ('!T' or '!void'), got '{operand.Type}'.", tryExpr.Operand.Span);
                return new TypedError(tryExpr.Span);
            }
            ConsumeValue(operand);
            if (!returnType.IsErrorUnion)
            {
                Error(TryOutsideErrorFunction, "'try' can only be used inside a function returning an error union.", tryExpr.Span);
                return new TypedError(tryExpr.Span);
            }
            if (returnType.ErrorSet is { } targetSet)
            {
                if (operand.Type.ErrorSet is not { } sourceSet || !sourceSet.Tags.IsSubsetOf(targetSet.Tags))
                {
                    Error(TypeMismatch, $"Cannot propagate error from '{operand.Type}' into '{returnType}'.", tryExpr.Span);
                    return new TypedError(tryExpr.Span);
                }
            }
            var payload = operand.Type.PayloadType!;
            if (payload.Kind == TypeKind.Void && !allowVoid)
            {
                Error(NoValue, "'try' on '!void' does not produce a value.", tryExpr.Span);
                return new TypedError(tryExpr.Span);
            }
            return new TypedTry(operand, returnType, payload, tryExpr.Span);
        }

        private TypedExpression Catch(CatchExpression catchExpr)
        {
            var target = Infer(catchExpr.Target, allowVoid: false);
            if (target is TypedError)
                return target;
            if (!target.Type.IsErrorUnion)
            {
                Error(TypeMismatch, $"'catch' requires an error union ('!T' or '!void'), got '{target.Type}'.", catchExpr.Target.Span);
                return new TypedError(catchExpr.Span);
            }
            var payload = target.Type.PayloadType!;
            if (payload.Kind == TypeKind.Void)
            {
                Error(NoValue, "Use 'catch (err) { ... }' for '!void' values.", catchExpr.Span);
                return new TypedError(catchExpr.Span);
            }
            ConsumeValue(target);
            var fallback = Coerce(Infer(catchExpr.Fallback, allowVoid: false), payload);
            if (fallback is TypedError)
                return fallback;
            ConsumeValue(fallback);
            return new TypedCatch(target, fallback, payload, catchExpr.Span);
        }

        private TypedExpression Negate(UnaryExpression unary)
        {
            var operand = Infer(unary.Operand, allowVoid: false);
            switch (operand)
            {
                case TypedError:
                    return operand;
                case { Type.Kind: TypeKind.Struct or TypeKind.Interface }:
                    Error(StructNotSupported, $"Cannot negate a value of type '{operand.Type}'.", unary.Span);
                    return new TypedError(unary.Span);
                // Minus applied to a literal is a negative literal, so that e.g. -128 fits in i8.
                case TypedInt { Type.Kind: TypeKind.UntypedInt } i:
                    return i with { Value = -i.Value, Span = unary.Span };
                case TypedFloat { Type.Kind: TypeKind.UntypedFloat } f:
                    return f with { Value = -f.Value, Span = unary.Span };
            }

            if (operand.Type.IsArray || (!operand.Type.IsInteger && !operand.Type.IsFloat && !operand.Type.IsUntyped) || operand.Type.Kind == TypeKind.UntypedArray)
            {
                Error(TypeMismatch, $"Cannot negate a value of type '{operand.Type}'.", unary.Span);
                return new TypedError(unary.Span);
            }

            if (operand.Type is { IsInteger: true, Signed: false })
            {
                Error(NegateUnsigned, $"Cannot negate a value of unsigned type '{operand.Type}'.", unary.Span);
                return new TypedError(unary.Span);
            }

            return new TypedUnary(operand, operand.Type, unary.Span);
        }

        private TypedExpression Binary(BinaryExpression binary)
        {
            var left = Infer(binary.Left, allowVoid: false);
            var right = Infer(binary.Right, allowVoid: false);
            if (left is TypedError || right is TypedError)
                return new TypedError(binary.Span);

            if (left.Type.IsInterface || right.Type.IsInterface)
            {
                Error(StructNotSupported, "Operators are not supported for interface values.", binary.Span);
                return new TypedError(binary.Span);
            }

            if (left.Type.IsUntyped && !right.Type.IsUntyped)
                left = Coerce(left, right.Type);
            else if (right.Type.IsUntyped && !left.Type.IsUntyped)
                right = Coerce(right, left.Type);
            else if (left.Type.IsUntyped && right.Type.IsUntyped && IsComparison(binary.Operator))
            {
                left = Finalize(left);
                right = Finalize(right);
            }

            if (left is TypedError || right is TypedError)
                return new TypedError(binary.Span);

            if (left.Type.IsStruct || right.Type.IsStruct)
            {
                Error(StructNotSupported, "Operators are not supported for struct values.", binary.Span);
                return new TypedError(binary.Span);
            }

            if (left.Type.Kind is TypeKind.UntypedArray || right.Type.Kind is TypeKind.UntypedArray || left.Type.IsArray || right.Type.IsArray)
            {
                Error(TypeMismatch, $"Operator '{binary.Operator}' is not supported for array values.", binary.Span);
                return new TypedError(binary.Span);
            }

            var bothErrors = (left.Type.IsErrorSet || left.Type.Kind == TypeKind.ErrorValue)
                && (right.Type.IsErrorSet || right.Type.Kind == TypeKind.ErrorValue);
            if (left.Type != right.Type && !(IsEquality(binary.Operator) && bothErrors))
            {
                Error(OperandMismatch, $"Operands have different types '{left.Type}' and '{right.Type}'.", binary.Span);
                return new TypedError(binary.Span);
            }

            if (IsEquality(binary.Operator))
            {
                if (!left.Type.IsInteger && !left.Type.IsFloat && !left.Type.IsBool && !left.Type.IsString
                    && !bothErrors
                    && !(isComptime && left.Type.IsMetaType))
                {
                    Error(TypeMismatch, $"Operator '{binary.Operator}' is not supported for type '{left.Type}'.", binary.Span);
                    return new TypedError(binary.Span);
                }

                return new TypedBinary(binary.Operator, left, right, LumenType.Bool, binary.Span);
            }

            if (!left.Type.IsInteger && !left.Type.IsFloat && !left.Type.IsUntyped)
            {
                Error(TypeMismatch, $"Operator '{binary.Operator}' is not supported for type '{left.Type}'.", binary.Span);
                return new TypedError(binary.Span);
            }

            var resultType = IsRelational(binary.Operator) ? LumenType.Bool : left.Type;
            return new TypedBinary(binary.Operator, left, right, resultType, binary.Span);
        }

        private static bool IsEquality(BinaryOperator op) => op is BinaryOperator.Equal or BinaryOperator.NotEqual;

        private static bool IsRelational(BinaryOperator op) =>
            op is BinaryOperator.Less or BinaryOperator.LessEqual or BinaryOperator.Greater or BinaryOperator.GreaterEqual;

        private static bool IsComparison(BinaryOperator op) => IsEquality(op) || IsRelational(op);

        private TypedExpression Call(CallExpression call, bool allowVoid)
        {
            if (hasMem && call.Callee is "alloc" or "allocBuffer" or "emptyBuffer")
            {
                if (isComptime)
                {
                    Error(ComptimeError, $"'{call.Callee}' cannot be called during comptime evaluation.", call.Span);
                    return new TypedError(call.Span);
                }
                if (call.Callee == "alloc")
                {
                    if (call.Arguments.Count != 1)
                    {
                        Error(WrongArgumentCount, $"'alloc' takes exactly 1 type argument, got {call.Arguments.Count}.", call.Span);
                        return new TypedError(call.Span);
                    }
                    var inner = comptime.ResolveTypeArgument(call.Arguments[0], comptimeEnv);
                    if (inner.Kind == TypeKind.Error)
                        return new TypedError(call.Span);
                    if (inner.Kind == TypeKind.Void || inner.IsBorrowLike || inner.IsInterface)
                    {
                        Error(StructNotSupported, $"Cannot allocate '{inner}' in 'UninitSlot'.", call.Arguments[0].Span);
                        return new TypedError(call.Span);
                    }
                    return new TypedAllocSlot(LumenType.ErrorUnion(LumenType.UninitSlot(inner), allocErrorSet), call.Span);
                }
                if (call.Callee == "allocBuffer")
                {
                    if (call.Arguments.Count != 2)
                    {
                        Error(WrongArgumentCount, $"'allocBuffer' takes 1 type argument and 1 capacity argument, got {call.Arguments.Count}.", call.Span);
                        return new TypedError(call.Span);
                    }
                    var inner = comptime.ResolveTypeArgument(call.Arguments[0], comptimeEnv);
                    if (inner.Kind == TypeKind.Error)
                        return new TypedError(call.Span);
                    if (inner.Kind == TypeKind.Void || inner.IsBorrowLike || inner.IsInterface)
                    {
                        Error(StructNotSupported, $"Cannot allocate '{inner}' in 'RawBuffer'.", call.Arguments[0].Span);
                        return new TypedError(call.Span);
                    }
                    var cap = Coerce(Infer(call.Arguments[1], allowVoid: false), LumenType.Usize);
                    if (cap is TypedError)
                        return cap;
                    return new TypedAllocBuffer(cap, LumenType.ErrorUnion(LumenType.RawBuffer(inner), allocErrorSet), call.Span);
                }
                if (call.Arguments.Count != 1)
                {
                    Error(WrongArgumentCount, $"'emptyBuffer' takes exactly 1 type argument, got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }
                var emptyInner = comptime.ResolveTypeArgument(call.Arguments[0], comptimeEnv);
                if (emptyInner.Kind == TypeKind.Error)
                    return new TypedError(call.Span);
                if (emptyInner.Kind == TypeKind.Void || emptyInner.IsBorrowLike || emptyInner.IsInterface)
                {
                    Error(StructNotSupported, $"Cannot allocate '{emptyInner}' in 'RawBuffer'.", call.Arguments[0].Span);
                    return new TypedError(call.Span);
                }
                return new TypedAllocBuffer(null, LumenType.RawBuffer(emptyInner), call.Span);
            }

            if (call.Callee == "sqrt" && hasMath)
            {
                if (call.Arguments.Count != 1)
                {
                    Error(WrongArgumentCount, "'sqrt' takes exactly 1 argument.", call.Span);
                    return new TypedError(call.Span);
                }

                var argument = Infer(call.Arguments[0], allowVoid: false);
                if (argument is TypedError) return argument;
                if (!argument.Type.IsFloat && argument.Type.Kind != TypeKind.UntypedFloat)
                {
                    Error(TypeMismatch, "'sqrt' requires a floating-point argument.", call.Span);
                    return new TypedError(call.Span);
                }
                return new TypedSqrt(argument, argument.Type, call.Span);
            }

            if (call.Callee == PrintName)
            {
                if (isComptime)
                {
                    Error(ComptimeError, "'print' cannot be called during comptime evaluation.", call.Span);
                    return new TypedError(call.Span);
                }
                if (call.Arguments.Count != 1)
                {
                    Error(WrongArgumentCount, $"'{PrintName}' takes exactly 1 argument, got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }

                var argument = Finalize(Infer(call.Arguments[0], allowVoid: false));
                if (argument.Type.IsStruct || argument.Type.IsInterface || argument.Type.IsBorrow || argument.Type.IsRc || argument.Type.IsMemoryHandle || argument.Type.IsExtern
                    || argument.Type.IsErrorUnion && (argument.Type.PayloadType!.IsRc || argument.Type.PayloadType.IsBorrow || argument.Type.PayloadType.IsMemoryHandle || argument.Type.PayloadType.IsExtern))
                {
                    Error(StructNotSupported, "Cannot print a struct, interface, borrow, memory slot, extern value, or reference-counted handle.", call.Span);
                    return new TypedError(call.Span);
                }
                if (argument.Type.IsArray
                    || argument.Type.IsErrorUnion && (argument.Type.PayloadType!.IsStruct || argument.Type.PayloadType.IsInterface || argument.Type.PayloadType.IsArray))
                {
                    Error(TypeMismatch, $"Cannot print a value of type '{argument.Type}'.", call.Span);
                    return new TypedError(call.Span);
                }

                if (!allowVoid)
                {
                    Error(NoValue, $"'{PrintName}' does not produce a value.", call.Span);
                    return new TypedError(call.Span);
                }

                return argument is TypedError ? argument : new TypedPrint(argument, call.Span);
            }

            var isTestFn = current is not null && current.Name.StartsWith("$test_", StringComparison.Ordinal);
            if (call.Callee == AssertName || (isTestFn && TestOnlyBuiltinNames.Contains(call.Callee) && !signatures.ContainsKey(call.Callee)))
                return AnalyzeTestBuiltin(call, allowVoid);

            if (comptime.IsComptimeFunction(call.Callee))
            {
                if (isComptime)
                {
                    if (comptime.EnsureComptimeSignature(call.Callee) < 0)
                        return new TypedError(call.Span);
                    return FinishCall(signatures[call.Callee], call.Callee, call.Arguments, receiver: null, call.Span, allowVoid);
                }
                var evaluated = comptime.EvaluateCall(call.Callee, call.Arguments, call.Span, comptimeEnv);
                if (evaluated is null)
                    return new TypedError(call.Span);
                if (evaluated is ComptimeValue.TypeValue)
                {
                    Error(TypeMismatch, $"'{call.Callee}' returns a type and cannot be used as a runtime value.", call.Span);
                    return new TypedError(call.Span);
                }
                return evaluated.ToTypedExpression(call.Span);
            }

            if (genericExternFunctions is not null && instantiateGenericExtern is not null && genericExternFunctions.TryGetValue(call.Callee, out var genExtern))
            {
                if (isComptime)
                {
                    Error(ComptimeError, $"Extern function '{call.Callee}' cannot be called during comptime evaluation.", call.Span);
                    return new TypedError(call.Span);
                }
                var instantiated = instantiateGenericExtern(genExtern, call.Arguments, comptimeEnv, call.Span, ProbeArgType);
                if (instantiated is null)
                    return new TypedError(call.Span);
                return FinishExternCall(instantiated.Value.Info, instantiated.Value.RuntimeArgs, call.Span, allowVoid);
            }

            if (externFunctions is not null && externFunctions.TryGetValue(call.Callee, out var extInfo))
            {
                if (isComptime)
                {
                    Error(ComptimeError, $"Extern function '{call.Callee}' cannot be called during comptime evaluation.", call.Span);
                    return new TypedError(call.Span);
                }
                return FinishExternCall(extInfo, call.Arguments, call.Span, allowVoid);
            }

            if (genericFunctions is not null && instantiateGeneric is not null && genericFunctions.TryGetValue(call.Callee, out var genTemplate))
            {
                var instantiated = instantiateGeneric(genTemplate, call.Arguments, comptimeEnv, call.Span, ProbeArgType);
                if (instantiated is null)
                    return new TypedError(call.Span);
                return FinishCall(instantiated.Value.Signature, instantiated.Value.Signature.Name, instantiated.Value.RuntimeArgs, receiver: null, call.Span, allowVoid);
            }

            if (!signatures.TryGetValue(call.Callee, out var signature))
            {
                Error(UnknownFunction, $"Unknown function '{call.Callee}'.", call.Span);
                return new TypedError(call.Span);
            }

            if (current is not null)
                enqueueCompile?.Invoke(signature.Index);
            return FinishCall(signature, call.Callee, call.Arguments, receiver: null, call.Span, allowVoid);
        }

        private TypedExpression FinishExternCall(
            ExternFunctionInfo info,
            IReadOnlyList<Expression> callArguments,
            TextSpan span,
            bool allowVoid)
        {
            var expected = info.ParameterTypes.Count;
            if (callArguments.Count != expected)
            {
                Error(WrongArgumentCount, $"'{info.Name}' takes exactly {expected} argument(s), got {callArguments.Count}.", span);
                return new TypedError(span);
            }

            var arguments = new List<TypedExpression>(expected);
            for (var i = 0; i < expected; i++)
            {
                var arg = Coerce(Infer(callArguments[i], allowVoid: false), info.ParameterTypes[i]);
                ConsumeValue(arg, reportIfMoved: true);
                arguments.Add(arg);
            }

            for (var i = 0; i < arguments.Count; i++)
            {
                if (!arguments[i].Type.IsBorrow) continue;
                var originsI = OriginsOf(arguments[i]);
                if (originsI.Count == 0) continue;
                for (var j = i + 1; j < arguments.Count; j++)
                {
                    if (!arguments[j].Type.IsBorrow) continue;
                    var originsJ = OriginsOf(arguments[j]);
                    var conflict = false;
                    foreach (var originI in originsI)
                    {
                        foreach (var originJ in originsJ)
                        {
                            if (originI.TargetRoot == originJ.TargetRoot
                                && PathsOverlap(originI.FieldPath, originJ.FieldPath)
                                && (originI.IsMutable || originJ.IsMutable))
                            {
                                Error(BorrowViolation, $"Conflicting borrows of '{originI.TargetRoot}' in the same call.", span);
                                conflict = true;
                                break;
                            }
                        }
                        if (conflict) break;
                    }
                }
            }

            if (info.ReturnType.Kind == TypeKind.Void && !allowVoid)
            {
                Error(NoValue, $"'{info.Name}' does not produce a value.", span);
                return new TypedError(span);
            }

            return arguments.Any(a => a is TypedError)
                ? new TypedError(span)
                : new TypedExternCall(info.Index, arguments, info.ReturnType, span);
        }

        private TypedExpression FinishCall(
            Signature signature,
            string display,
            IReadOnlyList<Expression> callArguments,
            TypedExpression? receiver,
            TextSpan span,
            bool allowVoid)
        {
            signature = resolveSignature?.Invoke(signature) ?? signature;
            var expected = signature.ParameterTypes.Count;
            if (callArguments.Count != expected)
            {
                Error(WrongArgumentCount, $"'{display}' takes exactly {expected} argument(s), got {callArguments.Count}.", span);
                return new TypedError(span);
            }

            var arguments = callArguments
                .Select((a, i) =>
                {
                    var paramType = signature.ParameterTypes[i];
                    if (signature.InferredBorrowParams?.Contains(i) == true && paramType.IsBorrow)
                    {
                        var savedInPlace = _inPlaceExpr;
                        _inPlaceExpr = true;
                        TypedExpression rawArg;
                        try { rawArg = Infer(a, allowVoid: false); }
                        finally { _inPlaceExpr = savedInPlace; }
                        if (rawArg is TypedError)
                            return rawArg;
                        if (rawArg.Type.IsBorrow)
                        {
                            var coercedBorrow = Coerce(rawArg, paramType);
                            ConsumeValue(coercedBorrow);
                            return coercedBorrow;
                        }
                        if (rawArg.Type == paramType.InnerType)
                        {
                            if (rawArg is TypedName or TypedField or TypedIndex or TypedDeref && PathOf(rawArg) is { } argPath)
                            {
                                if (paramType.IsMutable)
                                {
                                    if (IsThroughReadOnlyBorrow(rawArg) || (isConst && IsOnSelf(rawArg)))
                                    {
                                        Error(BorrowViolation, "Cannot take a mutable borrow of a read-only value.", rawArg.Span);
                                        return new TypedError(rawArg.Span);
                                    }
                                    if (HasActiveBorrow(argPath.Root, argPath.FieldPath))
                                    {
                                        Error(BorrowViolation, $"Cannot mutably borrow '{argPath.Root}' while it is already borrowed.", rawArg.Span);
                                        return new TypedError(rawArg.Span);
                                    }
                                }
                                else if (HasActiveBorrow(argPath.Root, argPath.FieldPath, mutableOnly: true))
                                {
                                    Error(BorrowViolation, $"Cannot borrow '{argPath.Root}' while it is mutably borrowed.", rawArg.Span);
                                    return new TypedError(rawArg.Span);
                                }
                            }
                            return new TypedBorrow(rawArg, paramType.IsMutable, paramType, rawArg.Span, IsInferred: true);
                        }
                        return Coerce(rawArg, paramType);
                    }
                    var arg = Coerce(Infer(a, allowVoid: false), paramType);
                    ConsumeValue(arg);
                    return arg;
                })
                .ToList();
            if (receiver is not null && ReceiverOriginOf(receiver, isMutable: !signature.IsConst) is { } receiverOrigin)
            {
                foreach (var arg in arguments)
                {
                    if (!arg.Type.IsBorrow) continue;
                    foreach (var argOrigin in OriginsOf(arg))
                    {
                        if (receiverOrigin.TargetRoot == argOrigin.TargetRoot
                            && PathsOverlap(receiverOrigin.FieldPath, argOrigin.FieldPath)
                            && (receiverOrigin.IsMutable || argOrigin.IsMutable))
                        {
                            Error(BorrowViolation, $"Conflicting borrows of '{receiverOrigin.TargetRoot}' in the same call.", span);
                            break;
                        }
                    }
                }
            }
            for (var i = 0; i < arguments.Count; i++)
            {
                if (!arguments[i].Type.IsBorrow) continue;
                var originsI = OriginsOf(arguments[i]);
                if (originsI.Count == 0) continue;
                for (var j = i + 1; j < arguments.Count; j++)
                {
                    if (!arguments[j].Type.IsBorrow) continue;
                    var originsJ = OriginsOf(arguments[j]);
                    var conflict = false;
                    foreach (var originI in originsI)
                    {
                        foreach (var originJ in originsJ)
                        {
                            if (originI.TargetRoot == originJ.TargetRoot
                                && PathsOverlap(originI.FieldPath, originJ.FieldPath)
                                && (originI.IsMutable || originJ.IsMutable))
                            {
                                Error(BorrowViolation, $"Conflicting borrows of '{originI.TargetRoot}' in the same call.", span);
                                conflict = true;
                                break;
                            }
                        }
                        if (conflict) break;
                    }
                }
            }
            if (receiver is not null)
                arguments.Insert(0, receiver);

            if (signature.ReturnType.Kind == TypeKind.Void && !allowVoid)
            {
                Error(NoValue, $"'{display}' does not produce a value.", span);
                return new TypedError(span);
            }

            return arguments.Any(a => a is TypedError)
                ? new TypedError(span)
                : new TypedCall(signature.Index, arguments, signature.ReturnType, span, receiver is not null, signature.MovesSelf);
        }

        private TypedExpression AnalyzeTestBuiltin(CallExpression call, bool allowVoid)
        {
            var name = call.Callee;
            if (isComptime)
            {
                Error(ComptimeError, $"'{name}' cannot be called during comptime evaluation.", call.Span);
                return new TypedError(call.Span);
            }
            if (!allowVoid)
            {
                Error(NoValue, $"'{name}' does not produce a value.", call.Span);
                return new TypedError(call.Span);
            }

            TypedExpression? OptionalMessage(int index)
            {
                if (call.Arguments.Count <= index)
                    return null;
                var msg = Finalize(Infer(call.Arguments[index], allowVoid: false));
                if (msg is not TypedError && !msg.Type.IsString)
                    Error(TypeMismatch, $"'{name}' message must be 'string', got '{msg.Type}'.", call.Arguments[index].Span);
                return msg;
            }

            var isBoolCheck = name is "assert" or "check" or "require" or "checkFalse" or "requireFalse";
            if (isBoolCheck)
            {
                if (call.Arguments.Count is < 1 or > 2)
                {
                    Error(WrongArgumentCount, $"'{name}' takes 1 or 2 arguments, got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }
                var fatal = name is "assert" or "require" or "requireFalse";
                var kind = name is "checkFalse" or "requireFalse" ? TestCheckKind.IsFalse : TestCheckKind.IsTrue;
                var cond = Finalize(Infer(call.Arguments[0], allowVoid: false));
                if (cond is not TypedError && !cond.Type.IsBool)
                    Error(TypeMismatch, $"'{name}' condition must be 'bool', got '{cond.Type}'.", call.Arguments[0].Span);
                var message = OptionalMessage(1);
                return cond is TypedError || message is TypedError
                    ? new TypedError(call.Span)
                    : new TypedTestCheck(kind, fatal, cond, null, null, message, call.Span);
            }

            if (name is "checkEq" or "requireEq" or "checkNe" or "requireNe")
            {
                if (call.Arguments.Count is < 2 or > 3)
                {
                    Error(WrongArgumentCount, $"'{name}' takes 2 or 3 arguments, got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }
                var fatal = name is "requireEq" or "requireNe";
                var kind = name is "checkNe" or "requireNe" ? TestCheckKind.NotEqual : TestCheckKind.Equal;
                var left = Infer(call.Arguments[0], allowVoid: false);
                var right = Infer(call.Arguments[1], allowVoid: false);
                if (left is not TypedError && right is not TypedError)
                {
                    if (left.Type.IsUntyped && !right.Type.IsUntyped)
                        left = Coerce(left, right.Type);
                    else if (right.Type.IsUntyped && !left.Type.IsUntyped)
                        right = Coerce(right, left.Type);
                    else if (left.Type.IsUntyped && right.Type.IsUntyped)
                    {
                        left = Finalize(left);
                        right = Finalize(right);
                    }

                    if (left is not TypedError && right is not TypedError)
                    {
                        var bothErrors = (left.Type.IsErrorSet || left.Type.Kind == TypeKind.ErrorValue)
                            && (right.Type.IsErrorSet || right.Type.Kind == TypeKind.ErrorValue);
                        if (left.Type.IsStruct || right.Type.IsStruct || left.Type.IsInterface || right.Type.IsInterface)
                            Error(StructNotSupported, $"'{name}' is not supported for struct or interface values.", call.Span);
                        else if (left.Type.IsArray || right.Type.IsArray || left.Type.Kind == TypeKind.UntypedArray || right.Type.Kind == TypeKind.UntypedArray)
                            Error(TypeMismatch, $"'{name}' is not supported for array values.", call.Span);
                        else if (left.Type != right.Type && !bothErrors)
                            Error(OperandMismatch, $"'{name}' operands have different types '{left.Type}' and '{right.Type}'.", call.Span);
                        else if (!left.Type.IsInteger && !left.Type.IsFloat && !left.Type.IsBool && !left.Type.IsString && !bothErrors)
                            Error(TypeMismatch, $"'{name}' is not supported for type '{left.Type}'.", call.Span);
                    }
                }
                var message = OptionalMessage(2);
                return left is TypedError || right is TypedError || message is TypedError
                    ? new TypedError(call.Span)
                    : new TypedTestCheck(kind, fatal, left, right, null, message, call.Span);
            }

            if (name is "checkApprox" or "requireApprox")
            {
                if (call.Arguments.Count is < 3 or > 4)
                {
                    Error(WrongArgumentCount, $"'{name}' takes 3 or 4 arguments, got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }
                var fatal = name == "requireApprox";
                var left = Infer(call.Arguments[0], allowVoid: false);
                var right = Infer(call.Arguments[1], allowVoid: false);
                var tol = Infer(call.Arguments[2], allowVoid: false);

                if (left is not TypedError && right is not TypedError && tol is not TypedError)
                {
                    var targetFloat = !left.Type.IsUntyped && left.Type.IsFloat ? left.Type
                        : !right.Type.IsUntyped && right.Type.IsFloat ? right.Type
                        : !tol.Type.IsUntyped && tol.Type.IsFloat ? tol.Type
                        : LumenType.F64;
                    left = Coerce(left, targetFloat);
                    right = Coerce(right, targetFloat);
                    tol = Coerce(tol, targetFloat);
                    if (left is not TypedError && !left.Type.IsFloat)
                        Error(TypeMismatch, $"'{name}' requires floating-point arguments, got '{left.Type}'.", call.Arguments[0].Span);
                    if (right is not TypedError && !right.Type.IsFloat)
                        Error(TypeMismatch, $"'{name}' requires floating-point arguments, got '{right.Type}'.", call.Arguments[1].Span);
                    if (tol is not TypedError && !tol.Type.IsFloat)
                        Error(TypeMismatch, $"'{name}' tolerance must be floating-point, got '{tol.Type}'.", call.Arguments[2].Span);
                }
                var message = OptionalMessage(3);
                return left is TypedError || right is TypedError || tol is TypedError || message is TypedError
                    ? new TypedError(call.Span)
                    : new TypedTestCheck(TestCheckKind.Approx, fatal, left, right, tol, message, call.Span);
            }

            // Error-union expectation built-ins: checkThrows / requireThrows / checkNothrow / requireNothrow / *ThrowsAs / *ThrowsNot
            var errFatal = name.StartsWith("require", StringComparison.Ordinal);
            var isUnaryErr = name is "checkThrows" or "requireThrows" or "checkNothrow" or "requireNothrow";
            if (isUnaryErr)
            {
                if (call.Arguments.Count is < 1 or > 2)
                {
                    Error(WrongArgumentCount, $"'{name}' takes 1 or 2 arguments, got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }
                var target = Finalize(Infer(call.Arguments[0], allowVoid: false));
                if (target is not TypedError && !target.Type.IsErrorUnion)
                    Error(TypeMismatch, $"'{name}' requires an error union ('!T' or '!void'), got '{target.Type}'.", call.Arguments[0].Span);
                var message = OptionalMessage(1);
                var kind = name is "checkNothrow" or "requireNothrow" ? TestErrorCheckKind.NoError : TestErrorCheckKind.AnyError;
                return target is TypedError || message is TypedError
                    ? new TypedError(call.Span)
                    : new TypedTestErrorCheck(kind, errFatal, target, [], message, call.Span);
            }

            // *ThrowsAs / *ThrowsNot
            if (call.Arguments.Count is < 2 or > 3)
            {
                Error(WrongArgumentCount, $"'{name}' takes 2 or 3 arguments, got {call.Arguments.Count}.", call.Span);
                return new TypedError(call.Span);
            }
            var isNot = name is "checkThrowsNot" or "requireThrowsNot";
            var errTarget = Finalize(Infer(call.Arguments[0], allowVoid: false));
            if (errTarget is not TypedError && !errTarget.Type.IsErrorUnion)
                Error(TypeMismatch, $"'{name}' requires an error union ('!T' or '!void'), got '{errTarget.Type}'.", call.Arguments[0].Span);

            var expectedErrors = new List<string>();
            var errSet = errTarget.Type.IsErrorUnion ? errTarget.Type.ErrorSet : null;

            string? ResolveExpectedTag(Expression expr)
            {
                var inferred = Infer(expr, allowVoid: false);
                if (inferred is TypedError)
                    return null;
                if (inferred is not TypedErrorTag tag)
                {
                    Error(TypeMismatch, $"'{name}' expects an error tag (e.g. 'ErrSet.Tag' or 'error.Tag'), got '{inferred.Type}'.", expr.Span);
                    return null;
                }
                if (errSet is not null)
                {
                    if (tag.Type.IsErrorSet && tag.Type.ErrorSet != errSet)
                    {
                        Error(TypeMismatch, $"Error tag '{tag.FullName}' does not belong to error set '{DisplayName(errSet.Name)}'.", expr.Span);
                        return null;
                    }
                    if (!errSet.Contains(tag.TagName))
                    {
                        Error(UnknownField, $"Error set '{DisplayName(errSet.Name)}' has no error '{tag.TagName}'.", expr.Span);
                        return null;
                    }
                    return $"{DisplayName(errSet.Name)}.{tag.TagName}";
                }
                return tag.FullName;
            }

            var tagArg = call.Arguments[1];
            var tagFailed = false;
            if (isNot && tagArg is ArrayLiteral tagList)
            {
                if (tagList.Elements.Count == 0)
                {
                    Error(TypeMismatch, $"'{name}' excluded error tag list cannot be empty.", tagArg.Span);
                    tagFailed = true;
                }
                else
                {
                    foreach (var elem in tagList.Elements)
                    {
                        var resolved = ResolveExpectedTag(elem);
                        if (resolved is null)
                            tagFailed = true;
                        else
                            expectedErrors.Add(resolved);
                    }
                }
            }
            else
            {
                var resolved = ResolveExpectedTag(tagArg);
                if (resolved is null)
                    tagFailed = true;
                else
                    expectedErrors.Add(resolved);
            }

            var errMsg = OptionalMessage(2);
            return errTarget is TypedError || tagFailed || errMsg is TypedError
                ? new TypedError(call.Span)
                : new TypedTestErrorCheck(
                    isNot ? TestErrorCheckKind.NotError : TestErrorCheckKind.ExactError,
                    errFatal,
                    errTarget,
                    expectedErrors,
                    errMsg,
                    call.Span);
        }

        private static LumenType UnwrapAutoDerefType(LumenType type)
        {
            var current = type;
            if (current.IsBorrow)
                current = current.InnerType!;
            if (current.IsShared || current.IsSlot)
                current = current.InnerType!;
            return current;
        }

        private TypedExpression Member(MemberExpression member)
        {
            if (member.Target is NameExpression setName
                && !_scope.ContainsKey(setName.Name)
                && comptime.TryResolveTypeValue(setName.Name, out var setType)
                && setType.ErrorSet is { } errorSet)
            {
                if (!errorSet.Contains(member.Member))
                {
                    Error(UnknownField, $"Error set '{DisplayName(errorSet.Name)}' has no error '{member.Member}'.", member.Span);
                    return new TypedError(member.Span);
                }
                return new TypedErrorTag($"{DisplayName(errorSet.Name)}.{member.Member}", member.Member, errorSet.Type, member.Span);
            }

            var savedInPlace = _inPlaceExpr;
            _inPlaceExpr = true;
            TypedExpression target;
            try { target = Infer(member.Target, allowVoid: false); }
            finally { _inPlaceExpr = savedInPlace; }
            if (target is TypedError)
                return target;

            if (target.Type.IsMetaType)
            {
                if (!isComptime)
                {
                    Error(ComptimeError, "Type metadata can only be accessed during comptime evaluation.", member.Span);
                    return new TypedError(member.Span);
                }
                if (!TypeMetadata.TryGetProperty(member.Member, out var propertyType))
                {
                    Error(UnknownField, $"Type 'type' has no metadata property '{member.Member}'.", member.Span);
                    return new TypedError(member.Span);
                }
                return new TypedTypeQuery(target, member.Member, [], propertyType, member.Span);
            }

            var structType = UnwrapAutoDerefType(target.Type);
            var index = structType.Struct?.FieldIndex(member.Member) ?? -1;
            if (index < 0)
            {
                Error(UnknownField, $"Type '{target.Type}' has no field '{member.Member}'.", member.Span);
                return new TypedError(member.Span);
            }

            var field = structType.Struct!.Fields[index];
            if (field.Type.Kind == TypeKind.Error)
                return new TypedError(member.Span);
            var fieldExpr = new TypedField(target, index, field.Type, member.Span);
            CheckNotMutablyBorrowed(fieldExpr);
            return fieldExpr;
        }

        private TypedExpression StaticMethodCall(StructInfo staticInfo, MethodCallExpression call, bool allowVoid)
        {
            if (!staticInfo.Methods.TryGetValue(call.Method, out var staticMethod))
            {
                Error(UnknownMethod, $"Type '{staticInfo.Name}' has no method '{call.Method}'.", call.Span);
                return new TypedError(call.Span);
            }

            if (!staticMethod.IsStatic)
            {
                Error(StaticMisuse, $"'{staticInfo.Name}.{call.Method}' is an instance method and needs a value.", call.Span);
                return new TypedError(call.Span);
            }

            var staticQualified = $"{staticInfo.Name}.{call.Method}";
            if (genericMethods is not null && instantiateGeneric is not null && genericMethods.TryGetValue(staticQualified, out var genStatic))
            {
                var instantiated = instantiateGeneric(genStatic, call.Arguments, comptimeEnv, call.Span, ProbeArgType);
                if (instantiated is null)
                    return new TypedError(call.Span);
                return FinishCall(instantiated.Value.Signature, instantiated.Value.Signature.Name, instantiated.Value.RuntimeArgs, receiver: null, call.Span, allowVoid);
            }

            if (current is not null)
                enqueueCompile?.Invoke(signatures[staticQualified].Index);
            return FinishCall(
                signatures[staticQualified], staticQualified,
                call.Arguments, receiver: null, call.Span, allowVoid);
        }

        private TypedExpression MethodCall(MethodCallExpression call, bool allowVoid)
        {
            // 'Type.method(...)' or 'Generic<Args>.method(...)' where Type is not shadowed by a variable is a static/constructor call.
            // In comptime, fall through to type metadata if the struct does not define the method itself.
            if (call.Target is NameExpression typeName
                && !_scope.ContainsKey(typeName.Name)
                && structs.TryGetValue(typeName.Name, out var staticInfo)
                && !(isComptime && !staticInfo.Methods.ContainsKey(call.Method) && TypeMetadata.TryGetMethod(call.Method, out _, out _)))
            {
                return StaticMethodCall(staticInfo, call, allowVoid);
            }

            if (call.Target is TypeExpression targetTypeExpr)
            {
                var resolvedTarget = comptime.ResolveType(targetTypeExpr.Type, comptimeEnv);
                if (resolvedTarget.Kind == TypeKind.Error)
                    return new TypedError(call.Span);
                if (resolvedTarget.Struct is { } genericStaticInfo
                    && !(isComptime && !genericStaticInfo.Methods.ContainsKey(call.Method) && TypeMetadata.TryGetMethod(call.Method, out _, out _)))
                {
                    return StaticMethodCall(genericStaticInfo, call, allowVoid);
                }
            }

            var target = Infer(call.Target, allowVoid: false);
            if (target is TypedError)
                return target;

            if (target.Type.IsMetaType)
            {
                if (!isComptime)
                {
                    Error(ComptimeError, "Type metadata can only be accessed during comptime evaluation.", call.Span);
                    return new TypedError(call.Span);
                }
                if (!TypeMetadata.TryGetMethod(call.Method, out var paramTypes, out var queryReturnType))
                {
                    Error(UnknownMethod, $"Type 'type' has no metadata method '{call.Method}'.", call.Span);
                    return new TypedError(call.Span);
                }
                if (call.Arguments.Count != paramTypes.Length)
                {
                    Error(WrongArgumentCount, $"'{call.Method}' takes exactly {paramTypes.Length} argument(s), got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }
                var queryArgs = call.Arguments
                    .Select((a, idx) => Coerce(Infer(a, allowVoid: false), paramTypes[idx]))
                    .ToArray();
                return queryArgs.Any(a => a is TypedError)
                    ? new TypedError(call.Span)
                    : new TypedTypeQuery(target, call.Method, queryArgs, queryReturnType, call.Span);
            }

            if (target.Type.Interface is { } interfaceInfo)
            {
                if (!interfaceInfo.Methods.TryGetValue(call.Method, out var interfaceMethod))
                {
                    Error(UnknownMethod, $"Type '{interfaceInfo.Name}' has no method '{call.Method}'.", call.Span);
                    return new TypedError(call.Span);
                }
                if (target is not TypedName)
                {
                    Error(NotAssignable, "The receiver of an instance method must be a variable.", call.Target.Span);
                    return new TypedError(call.Span);
                }
                if (isConst && target is TypedName { Name: "self" } && !interfaceMethod.IsConst)
                {
                    Error(ConstViolation, "A const method cannot call a non-const method on its receiver.", call.Span);
                    return new TypedError(call.Span);
                }
                if (call.Arguments.Count != interfaceMethod.ParameterTypes.Count)
                {
                    Error(WrongArgumentCount, $"'{call.Method}' takes exactly {interfaceMethod.ParameterTypes.Count} argument(s), got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }
                var arguments = call.Arguments.Select((a, i) =>
                {
                    var arg = Coerce(Infer(a, false), interfaceMethod.ParameterTypes[i]);
                    ConsumeValue(arg);
                    return arg;
                }).ToArray();
                if (interfaceMethod.ReturnType.Kind == TypeKind.Void && !allowVoid)
                {
                    Error(NoValue, $"'{call.Method}' does not produce a value.", call.Span);
                    return new TypedError(call.Span);
                }
                return arguments.Any(a => a is TypedError)
                    ? new TypedError(call.Span)
                    : new TypedInterfaceCall(target, call.Method, arguments, interfaceMethod.ReturnType, call.Span);
            }

            if (target.Type.IsWeak)
            {
                if (call.Method != "upgrade")
                {
                    Error(UnknownMethod, $"Type '{target.Type}' has no method '{call.Method}'.", call.Span);
                    return new TypedError(call.Span);
                }
                if (call.Arguments.Count != 0)
                {
                    Error(WrongArgumentCount, "'upgrade' takes 0 arguments.", call.Span);
                    return new TypedError(call.Span);
                }
                return new TypedUpgradeWeak(target, LumenType.ErrorUnion(LumenType.Shared(target.Type.InnerType!)), call.Span);
            }

            if (TryAnalyzeMemoryMethod(target, call, allowVoid) is { } memResult)
                return memResult;

            var targetStructType = UnwrapAutoDerefType(target.Type);
            if (targetStructType.Struct is not { } info)
            {
                Error(UnknownMethod, $"Type '{target.Type}' has no method '{call.Method}'.", call.Span);
                return new TypedError(call.Span);
            }

            if (!info.Methods.TryGetValue(call.Method, out var method))
            {
                Error(UnknownMethod, $"Type '{info.Name}' has no method '{call.Method}'.", call.Span);
                return new TypedError(call.Span);
            }

            if (method.IsStatic)
            {
                Error(StaticMisuse, $"'{info.Name}.{call.Method}' is a static method; call it on the type.", call.Span);
                return new TypedError(call.Span);
            }

            if (method.Name == "deinit")
            {
                Error(InvalidDestructor, "'deinit' cannot be called directly.", call.Span);
                return new TypedError(call.Span);
            }

            if (method.MovesSelf)
            {
                if (target.Type.IsBorrow || target.Type.IsShared)
                {
                    Error(CannotMove, $"Cannot call consuming method '{call.Method}' on a borrowed or shared value.", call.Span);
                    return new TypedError(call.Span);
                }
                ConsumeValue(target, reportIfMoved: true);
            }
            else
            {
                if (!method.IsConst && IsThroughReadOnlyBorrow(target))
                {
                    Error(BorrowViolation, "Cannot call a non-const method through a read-only borrow.", call.Span,
                        hint: "use '&mut' to allow calling mutating methods");
                    return new TypedError(call.Span);
                }

                if (!method.IsConst && PathOf(target) is { } receiverPath && HasActiveBorrow(receiverPath.Root, receiverPath.FieldPath))
                {
                    Error(BorrowViolation, $"Cannot call a non-const method on '{receiverPath.Root}' while it is borrowed.", call.Span);
                    return new TypedError(call.Span);
                }

                if (method.IsConst && !target.Type.IsBorrow && PathOf(target) is { } constReceiverPath && HasActiveBorrow(constReceiverPath.Root, constReceiverPath.FieldPath, mutableOnly: true))
                {
                    Error(BorrowViolation, $"Cannot call a method on '{constReceiverPath.Root}' while it is mutably borrowed.", call.Span);
                    return new TypedError(call.Span);
                }

                if (isConst && IsOnSelf(target) && !method.IsConst)
                {
                    Error(ConstViolation, "A const method cannot call a non-const method on its receiver.", call.Span);
                    return new TypedError(call.Span);
                }

                // Non-const receivers are passed by reference and must be addressable places.
                // Const methods cannot mutate self, so calling them on a materialized comptime struct value is safe.
                if (!target.Type.IsBorrow && !target.Type.IsShared && !target.Type.IsSlot && target is not (TypedName or TypedField or TypedIndex) && !(method.IsConst && target is TypedStructLiteral))
                {
                    Error(NotAssignable, "The receiver of an instance method must be a variable.", call.Target.Span);
                    return new TypedError(call.Span);
                }
            }

            var methodQualified = $"{info.Name}.{call.Method}";
            if (genericMethods is not null && instantiateGeneric is not null && genericMethods.TryGetValue(methodQualified, out var genMethod))
            {
                var instantiated = instantiateGeneric(genMethod, call.Arguments, comptimeEnv, call.Span, ProbeArgType);
                if (instantiated is null)
                    return new TypedError(call.Span);
                return FinishCall(instantiated.Value.Signature, instantiated.Value.Signature.Name, instantiated.Value.RuntimeArgs, target, call.Span, allowVoid);
            }

            if (current is not null)
                enqueueCompile?.Invoke(signatures[methodQualified].Index);
            return FinishCall(
                signatures[methodQualified], methodQualified,
                call.Arguments, target, call.Span, allowVoid);
        }

        private LumenType? ProbeArgType(Expression argExpr)
        {
            var savedBorrows = new List<ActiveBorrow>(_activeBorrows);
            var savedOrigins = new Dictionary<string, BorrowOrigin>(_borrowOrigins, StringComparer.Ordinal);
            var savedMoved = new HashSet<string>(_moved, StringComparer.Ordinal);
            var savedMovedSpans = new Dictionary<string, TextSpan>(_movedSpans, StringComparer.Ordinal);
            try
            {
                var probed = Finalize(Infer(argExpr, allowVoid: false));
                return probed is TypedError ? null : probed.Type;
            }
            finally
            {
                _activeBorrows = savedBorrows;
                _borrowOrigins = savedOrigins;
                _moved = savedMoved;
                _movedSpans = savedMovedSpans;
            }
        }

        private TypedExpression Literal(StructLiteral literal)
        {
            StructInfo? info;
            if (literal.TypeArguments is { Count: > 0 } typeArgs)
            {
                var evaluated = comptime.EvaluateCall(literal.TypeName, typeArgs, literal.Span, comptimeEnv);
                if (evaluated is null)
                    return new TypedError(literal.Span);
                if (evaluated is not ComptimeValue.TypeValue { Value.Struct: { } generated })
                {
                    Error(TypeMismatch, $"'{literal.TypeName}' did not evaluate to a struct type.", literal.Span);
                    return new TypedError(literal.Span);
                }
                info = generated;
            }
            else if (comptimeEnv is not null && comptimeEnv.TryGetValue(literal.TypeName, out var boundType) && boundType is ComptimeValue.TypeValue { Value.Struct: { } envStruct })
            {
                info = envStruct;
            }
            else if (!structs.TryGetValue(literal.TypeName, out info))
            {
                Error(UnknownType, $"Unknown type '{literal.TypeName}'.", literal.Span);
                return new TypedError(literal.Span);
            }

            if (literal.Values.Count != info.Fields.Count)
            {
                Error(
                    WrongFieldCount,
                    $"'{info.Name}' has {info.Fields.Count} field(s), but the literal gives {literal.Values.Count}.",
                    literal.Span);
                return new TypedError(literal.Span);
            }

            var values = literal.Values
                .Select((v, i) =>
                {
                    var value = Coerce(Infer(v, allowVoid: false), info.Fields[i].Type);
                    ConsumeValue(value);
                    return value;
                })
                .ToList();
            if (current is not null)
                EnqueueDestructors(info.Type, []);
            return values.Any(v => v is TypedError)
                ? new TypedError(literal.Span)
                : new TypedStructLiteral(values, info.Type, literal.Span);
        }

        void EnqueueDestructors(LumenType type, HashSet<StructInfo> visited)
        {
            if (type.Struct is { } s)
            {
                if (!visited.Add(s))
                    return;
                if (s.Methods.TryGetValue("deinit", out var dtor))
                    enqueueCompile?.Invoke(dtor.FunctionIndex);
                foreach (var field in s.Fields)
                    EnqueueDestructors(field.Type, visited);
            }
            else if (type.IsArray && type.ElementType is { } elem)
            {
                EnqueueDestructors(elem, visited);
            }
        }

        private TypedExpression? TryAnalyzeMemoryMethod(TypedExpression target, MethodCallExpression call, bool allowVoid)
        {
            var handleType = target.Type.IsBorrow ? target.Type.InnerType! : target.Type;
            if (!handleType.IsMemoryHandle)
                return null;

            var inner = handleType.InnerType!;

            if (handleType.IsUninitSlot)
            {
                switch (call.Method)
                {
                    case "init":
                        if (target.Type.IsBorrow)
                        {
                            Error(CannotMove, "Cannot call consuming method 'init' on a borrowed 'UninitSlot'.", call.Span);
                            return new TypedError(call.Span);
                        }
                        if (call.Arguments.Count != 1)
                        {
                            Error(WrongArgumentCount, $"'init' takes exactly 1 argument, got {call.Arguments.Count}.", call.Span);
                            return new TypedError(call.Span);
                        }
                        ConsumeValue(target, reportIfMoved: true);
                        var initVal = Coerce(Infer(call.Arguments[0], allowVoid: false), inner);
                        if (initVal is TypedError)
                            return initVal;
                        ConsumeValue(initVal, reportIfMoved: true);
                        return new TypedBufferOp(BufferOpKind.SlotInit, target, null, initVal, LumenType.Slot(inner), call.Span);

                    case "dealloc":
                        if (target.Type.IsBorrow)
                        {
                            Error(CannotMove, "Cannot call consuming method 'dealloc' on a borrowed 'UninitSlot'.", call.Span);
                            return new TypedError(call.Span);
                        }
                        if (call.Arguments.Count != 0)
                        {
                            Error(WrongArgumentCount, $"'dealloc' takes 0 arguments, got {call.Arguments.Count}.", call.Span);
                            return new TypedError(call.Span);
                        }
                        if (!allowVoid)
                        {
                            Error(NoValue, "'dealloc' does not produce a value.", call.Span);
                            return new TypedError(call.Span);
                        }
                        ConsumeValue(target, reportIfMoved: true);
                        return new TypedBufferOp(BufferOpKind.SlotDealloc, target, null, null, LumenType.Void, call.Span);

                    default:
                        Error(UnknownMethod, $"Type '{handleType}' has no method '{call.Method}'.", call.Span);
                        return new TypedError(call.Span);
                }
            }

            if (handleType.IsSlot)
            {
                if (call.Method != "deinit")
                    return null; // Auto-deref to inner struct methods.
                if (target.Type.IsBorrow)
                {
                    Error(CannotMove, "Cannot call consuming method 'deinit' on a borrowed 'Slot'.", call.Span);
                    return new TypedError(call.Span);
                }
                if (call.Arguments.Count != 0)
                {
                    Error(WrongArgumentCount, $"'deinit' takes 0 arguments, got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }
                ConsumeValue(target, reportIfMoved: true);
                return new TypedBufferOp(BufferOpKind.SlotDeinit, target, null, null, LumenType.UninitSlot(inner), call.Span);
            }

            // RawBuffer<T>
            bool CheckMutating(string methodName)
            {
                if (IsThroughReadOnlyBorrow(target))
                {
                    Error(BorrowViolation, $"Cannot call '{methodName}' through a read-only borrow.", call.Span,
                        hint: "use '&mut' to allow mutation");
                    return false;
                }
                if (PathOf(target) is { } path && HasActiveBorrow(path.Root, path.FieldPath))
                {
                    Error(BorrowViolation, $"Cannot call '{methodName}' on '{path.Root}' while it is borrowed.", call.Span);
                    return false;
                }
                if (isConst && IsOnSelf(target))
                {
                    Error(ConstViolation, "A const method cannot modify receiver fields.", call.Span);
                    return false;
                }
                return true;
            }

            bool CheckConstRead(string methodName)
            {
                if (!target.Type.IsBorrow && PathOf(target) is { } path && HasActiveBorrow(path.Root, path.FieldPath, mutableOnly: true))
                {
                    Error(BorrowViolation, $"Cannot call '{methodName}' on '{path.Root}' while it is mutably borrowed.", call.Span);
                    return false;
                }
                return true;
            }

            switch (call.Method)
            {
                case "capacity":
                    if (call.Arguments.Count != 0)
                    {
                        Error(WrongArgumentCount, $"'capacity' takes 0 arguments, got {call.Arguments.Count}.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (!CheckConstRead("capacity"))
                        return new TypedError(call.Span);
                    return new TypedBufferOp(BufferOpKind.BufferCapacity, target, null, null, LumenType.Usize, call.Span);

                case "initAt":
                    if (call.Arguments.Count != 2)
                    {
                        Error(WrongArgumentCount, $"'initAt' takes 2 arguments, got {call.Arguments.Count}.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (!allowVoid)
                    {
                        Error(NoValue, "'initAt' does not produce a value.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (!CheckMutating("initAt"))
                        return new TypedError(call.Span);
                    var initIdx = Coerce(Infer(call.Arguments[0], allowVoid: false), LumenType.Usize);
                    var elemVal = Coerce(Infer(call.Arguments[1], allowVoid: false), inner);
                    if (initIdx is TypedError || elemVal is TypedError)
                        return new TypedError(call.Span);
                    ConsumeValue(elemVal, reportIfMoved: true);
                    return new TypedBufferOp(BufferOpKind.BufferInitAt, target, initIdx, elemVal, LumenType.Void, call.Span);

                case "takeAt":
                    if (call.Arguments.Count != 1)
                    {
                        Error(WrongArgumentCount, $"'takeAt' takes 1 argument, got {call.Arguments.Count}.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (!CheckMutating("takeAt"))
                        return new TypedError(call.Span);
                    var takeIdx = Coerce(Infer(call.Arguments[0], allowVoid: false), LumenType.Usize);
                    if (takeIdx is TypedError)
                        return takeIdx;
                    return new TypedBufferOp(BufferOpKind.BufferTakeAt, target, takeIdx, null, inner, call.Span);

                case "deinitAt":
                    if (call.Arguments.Count != 1)
                    {
                        Error(WrongArgumentCount, $"'deinitAt' takes 1 argument, got {call.Arguments.Count}.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (!allowVoid)
                    {
                        Error(NoValue, "'deinitAt' does not produce a value.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (!CheckMutating("deinitAt"))
                        return new TypedError(call.Span);
                    var deinitIdx = Coerce(Infer(call.Arguments[0], allowVoid: false), LumenType.Usize);
                    if (deinitIdx is TypedError)
                        return deinitIdx;
                    return new TypedBufferOp(BufferOpKind.BufferDeinitAt, target, deinitIdx, null, LumenType.Void, call.Span);

                case "get":
                    if (call.Arguments.Count != 1)
                    {
                        Error(WrongArgumentCount, $"'get' takes 1 argument, got {call.Arguments.Count}.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (!CheckConstRead("get"))
                        return new TypedError(call.Span);
                    var getIdx = Coerce(Infer(call.Arguments[0], allowVoid: false), LumenType.Usize);
                    if (getIdx is TypedError)
                        return getIdx;
                    return new TypedBufferOp(BufferOpKind.BufferGet, target, getIdx, null, LumenType.Borrow(inner, isMutable: false), call.Span);

                case "getMut":
                    if (call.Arguments.Count != 1)
                    {
                        Error(WrongArgumentCount, $"'getMut' takes 1 argument, got {call.Arguments.Count}.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (!CheckMutating("getMut"))
                        return new TypedError(call.Span);
                    var getMutIdx = Coerce(Infer(call.Arguments[0], allowVoid: false), LumenType.Usize);
                    if (getMutIdx is TypedError)
                        return getMutIdx;
                    return new TypedBufferOp(BufferOpKind.BufferGetMut, target, getMutIdx, null, LumenType.Borrow(inner, isMutable: true), call.Span);

                case "dealloc":
                    if (target.Type.IsBorrow)
                    {
                        Error(CannotMove, "Cannot call consuming method 'dealloc' on a borrowed 'RawBuffer'.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (call.Arguments.Count != 0)
                    {
                        Error(WrongArgumentCount, $"'dealloc' takes 0 arguments, got {call.Arguments.Count}.", call.Span);
                        return new TypedError(call.Span);
                    }
                    if (!allowVoid)
                    {
                        Error(NoValue, "'dealloc' does not produce a value.", call.Span);
                        return new TypedError(call.Span);
                    }
                    ConsumeValue(target, reportIfMoved: true);
                    return new TypedBufferOp(BufferOpKind.BufferDealloc, target, null, null, LumenType.Void, call.Span);

                default:
                    Error(UnknownMethod, $"Type '{handleType}' has no method '{call.Method}'.", call.Span);
                    return new TypedError(call.Span);
            }
        }

        private TypedExpression Array(ArrayLiteral literal)
        {
            var elements = literal.Elements.Select(e => Infer(e, allowVoid: false)).ToArray();
            return elements.Any(e => e is TypedError)
                ? new TypedError(literal.Span)
                : new TypedArrayLiteral(elements, LumenType.UntypedArray, literal.Span);
        }

        private TypedExpression Index(IndexExpression expression)
        {
            var savedInPlace = _inPlaceExpr;
            _inPlaceExpr = true;
            TypedExpression target;
            try { target = Infer(expression.Target, allowVoid: false); }
            finally { _inPlaceExpr = savedInPlace; }
            var index = Coerce(Infer(expression.Index, allowVoid: false), LumenType.Usize);
            if (target is TypedError || index is TypedError)
                return new TypedError(expression.Span);

            var arrayType = UnwrapAutoDerefType(target.Type);
            if (!arrayType.IsArray)
            {
                Error(TypeMismatch, $"Cannot index value of type '{target.Type}'.", expression.Target.Span);
                return new TypedError(expression.Span);
            }

            var indexExpr = new TypedIndex(target, index, arrayType.ElementType!, expression.Span);
            CheckNotMutablyBorrowed(indexExpr);
            return indexExpr;
        }

        private static bool IsOnSelf(TypedExpression expression) => expression switch
        {
            TypedName { Name: "self" } => true,
            TypedField f => IsOnSelf(f.Target),
            TypedIndex i => IsOnSelf(i.Target),
            _ => false,
        };

        // ---- Typing of literals --------------------------------------------------------------

        // Untyped literals take their default type: i32 / f64.
        private TypedExpression Finalize(TypedExpression expression) => expression.Type.Kind switch
        {
            TypeKind.UntypedInt => Coerce(expression, LumenType.I32),
            TypeKind.UntypedFloat => Coerce(expression, LumenType.F64),
            TypeKind.UntypedArray => FinalizeArray((TypedArrayLiteral)expression),
            TypeKind.ErrorValue => FinalizeErrorValue(expression),
            _ => expression,
        };

        private TypedExpression FinalizeErrorValue(TypedExpression expression)
        {
            if (expression is TypedErrorTag)
            {
                Error(TypeMismatch, "An untyped error tag must be assigned to or returned as an error union ('!T' or '!void').", expression.Span);
                return new TypedError(expression.Span);
            }
            return expression;
        }

        private TypedExpression FinalizeArray(TypedArrayLiteral array)
        {
            if (array.Elements.Count == 0)
            {
                Error(TypeMismatch, "Cannot infer element type of an empty array literal.", array.Span);
                return new TypedError(array.Span);
            }

            var templateIndex = -1;
            for (var i = 0; i < array.Elements.Count; i++)
            {
                if (!array.Elements[i].Type.IsUntyped)
                {
                    templateIndex = i;
                    break;
                }
            }
            if (templateIndex < 0)
                templateIndex = 0;
            var template = array.Elements[templateIndex];
            var finalizedTemplate = Finalize(template);
            var elementType = finalizedTemplate.Type;
            if (elementType.Kind == TypeKind.Error)
                return new TypedError(array.Span);
            if (elementType.IsInterface || elementType.IsErrorUnion || elementType.IsBorrow)
            {
                Error(StructNotSupported, "Array elements cannot have interface, error union, or borrow types.", template.Span);
                return new TypedError(array.Span);
            }

            var elements = new TypedExpression[array.Elements.Count];
            for (var i = 0; i < array.Elements.Count; i++)
            {
                if (i == templateIndex && template.Type.Kind == TypeKind.UntypedArray)
                {
                    elements[i] = finalizedTemplate;
                }
                else
                {
                    var coerced = Coerce(array.Elements[i], elementType);
                    ConsumeValue(coerced, reportIfMoved: true);
                    elements[i] = coerced;
                }
            }
            return elements.Any(e => e is TypedError)
                ? new TypedError(array.Span)
                : new TypedArrayLiteral(elements, LumenType.Array(elementType, elements.Length), array.Span);
        }

        private bool Implements(LumenType source, InterfaceInfo target) =>
            SemanticAnalyzer.Implements(source, target, signatures, resolveSignature);

        // Makes expression have exactly the target type or reports why it cannot.
        private TypedExpression Coerce(TypedExpression expression, LumenType target)
        {
            if (expression is TypedError || target.Kind == TypeKind.Error)
                return new TypedError(expression.Span);

            if (target.IsErrorUnion)
            {
                if (expression is TypedErrorTag errorTag)
                {
                    if (target.ErrorSet is { } targetSet)
                    {
                        if (!targetSet.Contains(errorTag.TagName))
                        {
                            Error(TypeMismatch, $"Error '{errorTag.FullName}' is not a member of error set '{DisplayName(targetSet.Name)}'.", expression.Span);
                            return new TypedError(expression.Span);
                        }
                        var normalizedName = !errorTag.Type.IsErrorSet
                            ? $"{DisplayName(targetSet.Name)}.{errorTag.TagName}"
                            : errorTag.FullName;
                        return new TypedErrorValue(new TypedString(normalizedName, expression.Span), target, expression.Span);
                    }
                    return new TypedErrorValue(new TypedString(errorTag.FullName, expression.Span), target, expression.Span);
                }
                if (expression is TypedErrorValue errorValue)
                    return errorValue with { Type = target };
                if (expression.Type == target)
                    return expression;
                if (expression.Type.IsErrorUnion
                    && (expression.Type.PayloadType == target.PayloadType
                        || (expression.Type.PayloadType is { IsBorrow: true, IsMutable: true } srcMutBorrow
                            && target.PayloadType is { IsBorrow: true, IsMutable: false } dstRoBorrow
                            && srcMutBorrow.InnerType == dstRoBorrow.InnerType)))
                {
                    if (target.ErrorSet is null
                        || (expression.Type.ErrorSet is { } sourceSet && sourceSet.Tags.IsSubsetOf(target.ErrorSet.Tags)))
                        return expression;
                    Error(TypeMismatch, $"Cannot convert '{expression.Type}' to '{target}'.", expression.Span);
                    return new TypedError(expression.Span);
                }
                if (target.PayloadType!.Kind == TypeKind.Void)
                {
                    Error(TypeMismatch, $"Cannot convert {expression.Type} to '{target}'.", expression.Span);
                    return new TypedError(expression.Span);
                }
                var payload = Coerce(expression, target.PayloadType);
                if (payload is TypedError) return payload;
                ConsumeValue(payload);
                return new TypedWrapOk(payload, target, expression.Span);
            }

            if (target.Interface is { } interfaceInfo)
            {
                expression = Finalize(expression);
                if (expression is TypedError) return expression;
                if (expression.Type.NeedsDrop || expression.Type.IsBorrow)
                {
                    Error(StructNotSupported, $"Interfaces cannot hold '{expression.Type}'.", expression.Span);
                    return new TypedError(expression.Span);
                }
                if (Implements(expression.Type, interfaceInfo))
                    return new TypedInterfaceConvert(expression, target, expression.Span);
                Error(TypeMismatch, $"Cannot convert {expression.Type} to '{target}'.", expression.Span);
                return new TypedError(expression.Span);
            }

            if (target.IsBorrow && expression.Type.IsBorrow && !target.IsMutable && expression.Type.IsMutable && target.InnerType == expression.Type.InnerType)
                return expression;

            if (expression is TypedArrayLiteral array && target.IsArray)
            {
                if (array.Elements.Count != target.ArrayLength)
                {
                    Error(TypeMismatch, $"Array literal has {array.Elements.Count} element(s), expected {target.ArrayLength}.", array.Span);
                    return new TypedError(array.Span);
                }

                var elements = array.Elements.Select(e =>
                {
                    var coerced = Coerce(e, target.ElementType!);
                    ConsumeValue(coerced, reportIfMoved: true);
                    return coerced;
                }).ToArray();
                return elements.Any(e => e is TypedError)
                    ? new TypedError(array.Span)
                    : new TypedArrayLiteral(elements, target, array.Span);
            }

            var compatible = expression.Type.Kind switch
            {
                TypeKind.UntypedInt => target.IsInteger,
                TypeKind.UntypedFloat => target.IsFloat,
                _ => expression.Type == target,
            };

            if (!compatible)
            {
                Error(TypeMismatch, $"Cannot convert {expression.Type} to '{target}'.", expression.Span);
                return new TypedError(expression.Span);
            }

            return expression.Type.IsUntyped ? Retype(expression, target) : expression;
        }

        private TypedExpression Retype(TypedExpression expression, LumenType target)
        {
            switch (expression)
            {
                case TypedInt i:
                    if (i.Value < target.MinValue || i.Value > target.MaxValue)
                    {
                        Error(LiteralOutOfRange, $"Integer literal {i.Value} is out of range for '{target}'.", i.Span);
                        return new TypedError(i.Span);
                    }

                    return i with { Type = target };

                case TypedFloat f:
                    var value = target == LumenType.F32 ? (double)(float)f.Value : f.Value;
                    if (double.IsInfinity(value))
                    {
                        Error(LiteralOutOfRange, $"Float literal {f.Value.ToString(CultureInfo.InvariantCulture)} is out of range for '{target}'.", f.Span);
                        return new TypedError(f.Span);
                    }

                    return f with { Value = value, Type = target };

                case TypedUnary u:
                    return Retype(u.Operand, target) is { } operand and not TypedError
                        ? TypedNegate(u, operand, target)
                        : new TypedError(u.Span);

                case TypedSqrt sqrt:
                    return Retype(sqrt.Argument, target) is { } argument and not TypedError
                        ? sqrt with { Argument = argument, Type = target }
                        : new TypedError(sqrt.Span);

                case TypedBinary b:
                    var l = Retype(b.Left, target);
                    var r = Retype(b.Right, target);
                    return l is TypedError || r is TypedError
                        ? new TypedError(b.Span)
                        : b with { Left = l, Right = r, Type = target };

                default:
                    throw new InvalidOperationException($"Unexpected untyped node {expression.GetType().Name}.");
            }
        }

        private TypedExpression TypedNegate(TypedUnary unary, TypedExpression operand, LumenType target)
        {
            if (target is { IsInteger: true, Signed: false })
            {
                Error(NegateUnsigned, $"Cannot negate a value of unsigned type '{target}'.", unary.Span);
                return new TypedError(unary.Span);
            }

            return unary with { Operand = operand, Type = target };
        }
    }
}
