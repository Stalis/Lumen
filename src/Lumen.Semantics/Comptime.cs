using System.Globalization;
using Lumen.Parser;
using Lumen.Parser.Syntax;

namespace Lumen.Semantics;

internal delegate bool TryResolveConstDelegate(string name, out ComptimeValue? value);

internal sealed class ComptimeContext(
    IComptimeExecutor? executor,
    Dictionary<string, FunctionDeclaration> comptimeFunctions,
    Dictionary<string, LumenType> types,
    List<Diagnostic> diagnostics,
    Func<string, LumenType?, IReadOnlyDictionary<string, ComptimeValue>?, int> ensureComptimeFunction,
    Func<Expression, LumenType?, IReadOnlyDictionary<string, ComptimeValue>?, (int Index, LumenType ReturnType)?> compileThunk,
    Func<TypedProgram> buildProgram,
    Action<StructInfo, StructTypeExpression, IReadOnlyDictionary<string, ComptimeValue>> registerStruct,
    Action<InterfaceInfo, InterfaceTypeExpression, IReadOnlyDictionary<string, ComptimeValue>> registerInterface,
    TryResolveConstDelegate tryResolveConst,
    Func<string?>? getCurrentFilePath = null,
    Func<string?, string?>? swapFilePath = null,
    Func<string, string?>? resolveSymbolFilePath = null,
    bool hasMem = false) : IComptimeHost
{
    public bool TryResolveConst(string name, out ComptimeValue value)
    {
        if (tryResolveConst(name, out var resolved) && resolved is not null)
        {
            value = resolved;
            return true;
        }
        value = null!;
        return false;
    }
    private sealed record TypeExprEntry(Expression Expr);

    private const int MaxEvalDepth = 64;

    private readonly Dictionary<string, ComptimeValue> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inProgress = new(StringComparer.Ordinal);
    private readonly List<TypeExprEntry> _typeExpressions = [];
    private readonly Stack<string> _currentCallNames = new();
    private int _evalDepth;

    public bool IsComptimeFunction(string name) => comptimeFunctions.ContainsKey(name);

    public int EnsureComptimeSignature(string name) => ensureComptimeFunction(name, null, null);

    public int RegisterTypeExpression(Expression expression)
    {
        var id = _typeExpressions.Count;
        _typeExpressions.Add(new TypeExprEntry(expression));
        return id;
    }

    public LumenType ResolveType(
        TypeSyntax syntax,
        IReadOnlyDictionary<string, ComptimeValue>? env,
        bool allowMetaType = false)
    {
        switch (syntax)
        {
            case NamedTypeSyntax named:
                if (named.Name == "type")
                {
                    if (!allowMetaType)
                    {
                        Report(SemanticAnalyzer.TypeMismatch, "'type' can only be used in comptime contexts.", named.Span);
                        return LumenType.Error;
                    }
                    return LumenType.MetaType;
                }
                if (env is not null && env.TryGetValue(named.Name, out var bound))
                {
                    if (bound is ComptimeValue.TypeValue typeValue)
                        return typeValue.Value;
                    Report(SemanticAnalyzer.TypeMismatch, $"Comptime value '{named.Name}' has type '{bound.Type}', not 'type'.", named.Span);
                    return LumenType.Error;
                }
                if (TryResolveConst(named.Name, out var lazyConst))
                {
                    if (lazyConst is ComptimeValue.TypeValue lazyType)
                        return lazyType.Value;
                    Report(SemanticAnalyzer.TypeMismatch, $"Comptime value '{named.Name}' has type '{lazyConst.Type}', not 'type'.", named.Span);
                    return LumenType.Error;
                }
                return ResolveNamedType(named.Name, named.Span);

            case ArrayTypeSyntax array:
                var element = ResolveType(array.Element, env);
                if (element.IsInterface || element.IsErrorUnion || element.IsBorrow)
                {
                    Report(SemanticAnalyzer.StructNotSupported, "Array elements cannot have interface, error union, or borrow types.", array.Element.Span);
                    element = LumenType.Error;
                }
                if (array.Length is IntegerLiteral intLit)
                {
                    if (!Int128.TryParse(intLit.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var litVal)
                        || litVal < 0 || litVal > int.MaxValue)
                    {
                        Report(SemanticAnalyzer.LiteralOutOfRange, $"Array length '{intLit.Text}' is out of range.", intLit.Span);
                        return LumenType.Error;
                    }
                    return element.Kind == TypeKind.Error ? LumenType.Error : LumenType.Array(element, (int)litVal);
                }
                var lengthValue = EvaluateValue(array.Length, env);
                if (lengthValue is null)
                    return LumenType.Error;
                if (lengthValue is not ComptimeValue.IntValue intLength)
                {
                    Report(SemanticAnalyzer.TypeMismatch, $"Array length must be an integer, got '{lengthValue.Type}'.", array.Length.Span);
                    return LumenType.Error;
                }
                if (intLength.Value < 0 || intLength.Value > int.MaxValue)
                {
                    Report(SemanticAnalyzer.LiteralOutOfRange, $"Array length '{intLength.Value}' is out of range.", array.Length.Span);
                    return LumenType.Error;
                }
                return element.Kind == TypeKind.Error ? LumenType.Error : LumenType.Array(element, (int)intLength.Value);

            case ErrorUnionTypeSyntax errorUnion:
                ErrorSetInfo? errorSet = null;
                if (errorUnion.ErrorSetName is { } setName)
                {
                    if (!types.TryGetValue(setName, out var setType) || setType.ErrorSet is not { } info)
                    {
                        Report(SemanticAnalyzer.TypeMismatch, $"'{setName}' is not an error set.", errorUnion.Span);
                        return LumenType.Error;
                    }
                    errorSet = info;
                }
                if (errorUnion.Payload is NamedTypeSyntax { Name: "void" })
                    return LumenType.ErrorUnion(LumenType.Void, errorSet);
                var payload = ResolveType(errorUnion.Payload, env);
                if (payload.IsErrorUnion)
                {
                    Report(SemanticAnalyzer.TypeMismatch, "Nested error unions are not supported.", errorUnion.Payload.Span);
                    return LumenType.Error;
                }
                return payload.Kind == TypeKind.Error ? LumenType.Error : LumenType.ErrorUnion(payload, errorSet);

            case BorrowTypeSyntax borrow:
                var inner = ResolveType(borrow.Target, env);
                if (inner.IsBorrow)
                {
                    Report(SemanticAnalyzer.TypeMismatch, "Nested borrow types are not supported.", borrow.Target.Span);
                    return LumenType.Error;
                }
                return inner.Kind == TypeKind.Error ? LumenType.Error : LumenType.Borrow(inner, borrow.IsMutable);

            case RcTypeSyntax rc:
                var rcInner = ResolveType(rc.Target, env);
                if (rcInner.Kind == TypeKind.Void || rcInner.IsBorrow || rcInner.IsRc || rcInner.IsInterface || rcInner.IsErrorUnion)
                {
                    Report(SemanticAnalyzer.StructNotSupported, $"Cannot wrap '{rcInner}' in '{(rc.IsWeak ? "weak" : "shared")}'.", rc.Target.Span);
                    return LumenType.Error;
                }
                return rcInner.Kind == TypeKind.Error
                    ? LumenType.Error
                    : rc.IsWeak ? LumenType.Weak(rcInner) : LumenType.Shared(rcInner);

            case CallTypeSyntax call:
                if (hasMem && call.Callee is "UninitSlot" or "Slot" or "RawBuffer")
                {
                    if (call.Arguments.Count != 1)
                    {
                        Report(SemanticAnalyzer.WrongArgumentCount, $"'{call.Callee}' takes exactly 1 type argument, got {call.Arguments.Count}.", call.Span);
                        return LumenType.Error;
                    }
                    var innerVal = ResolveTypeArgument(call.Arguments[0], env);
                    if (innerVal.Kind == TypeKind.Error)
                        return LumenType.Error;
                    if (innerVal.Kind == TypeKind.Void || innerVal.IsBorrowLike || innerVal.IsInterface)
                    {
                        Report(SemanticAnalyzer.StructNotSupported, $"Cannot wrap '{innerVal}' in '{call.Callee}'.", call.Arguments[0].Span);
                        return LumenType.Error;
                    }
                    return call.Callee switch
                    {
                        "UninitSlot" => LumenType.UninitSlot(innerVal),
                        "Slot" => LumenType.Slot(innerVal),
                        _ => LumenType.RawBuffer(innerVal),
                    };
                }
                var evaluated = EvaluateCall(call.Callee, call.Arguments, call.Span, env);
                if (evaluated is null)
                    return LumenType.Error;
                if (evaluated is ComptimeValue.TypeValue resultType)
                    return resultType.Value;
                Report(SemanticAnalyzer.TypeMismatch, $"'{call.Callee}' returned '{evaluated.Type}', expected 'type'.", call.Span);
                return LumenType.Error;

            default:
                throw new ArgumentOutOfRangeException(nameof(syntax), syntax.GetType().Name, null);
        }
    }

    public LumenType ResolveTypeArgument(Expression expression, IReadOnlyDictionary<string, ComptimeValue>? env = null)
    {
        if (expression is TypeExpression typeExpr)
            return ResolveType(typeExpr.Type, env);
        if (expression is NameExpression name)
            return ResolveType(new NamedTypeSyntax(name.Name, name.Span), env);
        var evaluated = EvaluateValue(expression, env, LumenType.MetaType);
        if (evaluated is ComptimeValue.TypeValue tv)
            return tv.Value;
        if (evaluated is not null)
            Report(SemanticAnalyzer.TypeMismatch, $"Expected a type argument, got '{evaluated.Type}'.", expression.Span);
        return LumenType.Error;
    }

    public ComptimeValue? EvaluateValue(
        Expression expression,
        IReadOnlyDictionary<string, ComptimeValue>? env = null,
        LumenType? expectedType = null)
    {
        if (executor is null)
        {
            Report(SemanticAnalyzer.ComptimeError, "No comptime executor is configured.", expression.Span);
            return null;
        }

        var diagnosticsBefore = diagnostics.Count;
        var compiled = compileThunk(expression, expectedType, env);
        if (compiled is not var (thunkIndex, returnType))
            return null;
        if (returnType.Kind == TypeKind.Error)
            return null;

        var program = buildProgram();
        if (diagnostics.Count > diagnosticsBefore)
            return null;
        var execution = executor.Execute(program, thunkIndex, [], returnType, this, expression.Span);
        if (execution.Diagnostics.Count > 0)
        {
            diagnostics.AddRange(execution.Diagnostics);
            return null;
        }
        return execution.Value;
    }

    public ComptimeValue? EvaluateCall(
        string callee,
        IReadOnlyList<Expression> argumentExpressions,
        TextSpan span,
        IReadOnlyDictionary<string, ComptimeValue>? callerEnv)
    {
        if (!comptimeFunctions.TryGetValue(callee, out var function))
        {
            Report(SemanticAnalyzer.ComptimeError, $"'{callee}' is not a comptime function.", span);
            return null;
        }

        if (argumentExpressions.Count != function.Parameters.Count)
        {
            Report(SemanticAnalyzer.WrongArgumentCount, $"'{callee}' takes exactly {function.Parameters.Count} argument(s), got {argumentExpressions.Count}.", span);
            return null;
        }

        if (executor is null)
        {
            Report(SemanticAnalyzer.ComptimeError, "No comptime executor is configured.", span);
            return null;
        }

        if (_evalDepth >= MaxEvalDepth)
        {
            Report(SemanticAnalyzer.ComptimeError, $"Comptime evaluation depth limit ({MaxEvalDepth}) exceeded while calling '{callee}'.", span);
            return null;
        }

        _evalDepth++;
        try
        {
            var calleePath = resolveSymbolFilePath?.Invoke(callee) ?? getCurrentFilePath?.Invoke();
            var paramEnv = new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);
            var evaluatedArgs = new List<ComptimeValue>(function.Parameters.Count);
            for (var i = 0; i < function.Parameters.Count; i++)
            {
                var parameter = function.Parameters[i];
                LumenType paramType;
                var prev = swapFilePath?.Invoke(calleePath);
                try
                {
                    paramType = ResolveType(parameter.Type, paramEnv, allowMetaType: true);
                }
                finally
                {
                    swapFilePath?.Invoke(prev);
                }
                if (paramType.Kind == TypeKind.Error)
                    return null;
                if (SemanticAnalyzer.ContainsUnsupportedComptimeType(paramType))
                {
                    Report(SemanticAnalyzer.ComptimeError, "Comptime functions do not support 'shared', 'weak', borrow, or interface types.", parameter.Span, calleePath);
                    return null;
                }
                var value = EvaluateValue(argumentExpressions[i], callerEnv, paramType);
                if (value is null)
                    return null;
                if (!paramEnv.TryAdd(parameter.Name, value))
                {
                    Report(SemanticAnalyzer.DuplicateName, $"'{parameter.Name}' is already declared.", parameter.Span, calleePath);
                    return null;
                }
                evaluatedArgs.Add(value);
            }

            var cacheKey = FormatCallKey(callee, evaluatedArgs);
            var displayName = FormatCallName(callee, evaluatedArgs);

            if (_cache.TryGetValue(cacheKey, out var cached))
                return cached;

            if (!_inProgress.Add(cacheKey))
            {
                Report(SemanticAnalyzer.ComptimeDepthExceeded, $"Cyclic comptime evaluation for '{displayName}'.", span);
                return null;
            }

            _currentCallNames.Push(displayName);
            try
            {
                LumenType returnType;
                if (function.ReturnType is null)
                    returnType = LumenType.Void;
                else
                {
                    var prev = swapFilePath?.Invoke(calleePath);
                    try
                    {
                        returnType = ResolveType(function.ReturnType, paramEnv, allowMetaType: true);
                    }
                    finally
                    {
                        swapFilePath?.Invoke(prev);
                    }
                }
                if (returnType.Kind == TypeKind.Error)
                    return null;
                if (SemanticAnalyzer.ContainsUnsupportedComptimeType(returnType))
                {
                    Report(SemanticAnalyzer.ComptimeError, "Comptime functions do not support 'shared', 'weak', borrow, or interface types.", function.ReturnType?.Span ?? span, calleePath);
                    return null;
                }

                var diagnosticsBefore = diagnostics.Count;
                var entryIndex = ensureComptimeFunction(callee, returnType, paramEnv);
                if (entryIndex < 0)
                    return null;

                var program = buildProgram();
                if (diagnostics.Count > diagnosticsBefore)
                    return null;
                var execution = executor.Execute(program, entryIndex, evaluatedArgs, returnType, this, span);
                if (execution.Diagnostics.Count > 0)
                {
                    diagnostics.AddRange(execution.Diagnostics);
                    return null;
                }
                if (execution.Value is null)
                    return null;

                _cache[cacheKey] = execution.Value;
                return execution.Value;
            }
            finally
            {
                _currentCallNames.Pop();
                _inProgress.Remove(cacheKey);
            }
        }
        finally
        {
            _evalDepth--;
        }
    }

    private static string FormatCallKey(string name, IReadOnlyList<ComptimeValue> arguments) =>
        arguments.Count == 0
            ? name
            : $"{name}<{string.Join(", ", arguments.Select(a => a.FormatKey()))}>";

    private static string FormatCallName(string name, IReadOnlyList<ComptimeValue> arguments) =>
        arguments.Count == 0
            ? name
            : $"{name}<{string.Join(", ", arguments.Select(a => a.FormatDisplay()))}>";

    void IComptimeHost.EnterCall(string name, IReadOnlyList<ComptimeValue> arguments, out ComptimeValue? cached)
    {
        var cacheKey = FormatCallKey(name, arguments);
        if (_cache.TryGetValue(cacheKey, out cached))
            return;
        cached = null;
        _currentCallNames.Push(FormatCallName(name, arguments));
    }

    void IComptimeHost.ExitCall() => _currentCallNames.Pop();

    void IComptimeHost.CacheResult(string name, IReadOnlyList<ComptimeValue> arguments, ComptimeValue value) =>
        _cache[FormatCallKey(name, arguments)] = value;

    LumenType? IComptimeHost.CreateType(
        int typeExprId,
        IReadOnlyList<string> capturedNames,
        IReadOnlyList<ComptimeValue> capturedValues,
        TextSpan span)
    {
        var entry = _typeExpressions[typeExprId];
        var snapshot = new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);
        for (var i = 0; i < capturedNames.Count; i++)
            snapshot[capturedNames[i]] = capturedValues[i];

        var callName = _currentCallNames.TryPeek(out var active) ? active : null;
        switch (entry.Expr)
        {
            case StructTypeExpression structExpr:
            {
                if (structExpr.TypeParameters is { Count: > 0 })
                {
                    Report(SemanticAnalyzer.ComptimeError, "Parameterized struct expressions must be bound with 'const Name = struct<...> { ... }'.", structExpr.Span);
                    return null;
                }
                var name = callName ?? $"<struct@{structExpr.Span.Start}>";
                var info = new StructInfo(name);
                types.TryAdd(name, info.Type);
                registerStruct(info, structExpr, snapshot);
                return info.Type;
            }

            case InterfaceTypeExpression interfaceExpr:
            {
                if (interfaceExpr.TypeParameters is { Count: > 0 })
                {
                    Report(SemanticAnalyzer.ComptimeError, "Parameterized interface expressions must be bound with 'const Name = interface<...> { ... }'.", interfaceExpr.Span);
                    return null;
                }
                var name = callName ?? $"<interface@{interfaceExpr.Span.Start}>";
                var info = new InterfaceInfo(name);
                types.TryAdd(name, info.Type);
                registerInterface(info, interfaceExpr, snapshot);
                return info.Type;
            }

            default:
                throw new InvalidOperationException($"Unexpected type expression '{entry.Expr.GetType().Name}'.");
        }
    }

    public bool TryResolveTypeValue(string name, out LumenType type)
    {
        if (LumenType.TryParse(name) is { } builtin)
        {
            type = builtin;
            return true;
        }
        return types.TryGetValue(name, out type!);
    }

    private LumenType ResolveNamedType(string name, TextSpan span)
    {
        if (TryResolveTypeValue(name, out var type))
            return type;
        Report(SemanticAnalyzer.UnknownType, $"Unknown type '{name}'.", span);
        return LumenType.Error;
    }

    private void Report(string code, string message, TextSpan span, string? filePath = null) =>
        diagnostics.Add(new Diagnostic(code, message, DiagnosticSeverity.Error, span, FilePath: filePath ?? getCurrentFilePath?.Invoke()));
}
