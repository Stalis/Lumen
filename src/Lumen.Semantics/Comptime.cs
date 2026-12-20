using System.Globalization;
using Lumen.Parser;
using Lumen.Parser.Syntax;

namespace Lumen.Semantics;

internal abstract record ComptimeValue(LumenType Type)
{
    public sealed record TypeValue(LumenType Value) : ComptimeValue(LumenType.MetaType);
    public sealed record IntValue(Int128 Value, LumenType IntType) : ComptimeValue(IntType);
    public sealed record FloatValue(double Value, LumenType FloatType) : ComptimeValue(FloatType);
    public sealed record BoolValue(bool Value) : ComptimeValue(LumenType.Bool);
    public sealed record StringValue(string Value) : ComptimeValue(LumenType.String);

    public string FormatKey() => this switch
    {
        TypeValue t => t.Value.Name,
        IntValue i => i.Value.ToString(CultureInfo.InvariantCulture),
        FloatValue f => f.Value.ToString("R", CultureInfo.InvariantCulture),
        BoolValue b => b.Value ? "true" : "false",
        StringValue s => $"\"{s.Value}\"",
        _ => throw new ArgumentOutOfRangeException(),
    };

    public TypedExpression ToTypedExpression(TextSpan span) => this switch
    {
        IntValue i => new TypedInt(i.Value, i.IntType, span),
        FloatValue f => new TypedFloat(f.Value, f.FloatType, span),
        BoolValue b => new TypedBool(b.Value, span),
        StringValue s => new TypedString(s.Value, span),
        _ => throw new InvalidOperationException($"Cannot materialize comptime value of type '{Type}' as a runtime expression."),
    };
}

internal sealed class ComptimeContext(
    Dictionary<string, FunctionDeclaration> comptimeFunctions,
    Dictionary<string, StructInfo> structs,
    Dictionary<string, LumenType> types,
    List<Diagnostic> diagnostics,
    Action<StructInfo, StructTypeExpression, IReadOnlyDictionary<string, ComptimeValue>> registerStruct,
    Action<InterfaceInfo, InterfaceTypeExpression, IReadOnlyDictionary<string, ComptimeValue>> registerInterface)
{
    private const int MaxDepth = 64;

    private readonly Dictionary<string, ComptimeValue> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inProgress = new(StringComparer.Ordinal);

    public bool IsComptimeFunction(string name) => comptimeFunctions.ContainsKey(name);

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
                return ResolveNamedType(named.Name, named.Span);

            case ArrayTypeSyntax array:
                var element = ResolveType(array.Element, env);
                if (element.IsStruct || element.IsInterface || element.IsErrorUnion)
                {
                    Report(SemanticAnalyzer.StructNotSupported, "Array elements cannot have struct, interface, or error union types.", array.Element.Span);
                    element = LumenType.Error;
                }
                var lengthValue = EvaluateExpression(array.Length, env ?? EmptyEnv, depth: 0, callName: null);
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
                if (errorUnion.Payload is NamedTypeSyntax { Name: "void" })
                    return LumenType.ErrorUnion(LumenType.Void);
                var payload = ResolveType(errorUnion.Payload, env);
                if (payload.IsErrorUnion)
                {
                    Report(SemanticAnalyzer.TypeMismatch, "Nested error unions are not supported.", errorUnion.Payload.Span);
                    return LumenType.Error;
                }
                return payload.Kind == TypeKind.Error ? LumenType.Error : LumenType.ErrorUnion(payload);

            case CallTypeSyntax call:
                var evaluated = EvaluateCall(call.Callee, call.Arguments, call.Span, env, depth: 0);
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

    public ComptimeValue? EvaluateCall(
        string callee,
        IReadOnlyList<Expression> argumentExpressions,
        TextSpan span,
        IReadOnlyDictionary<string, ComptimeValue>? callerEnv,
        int depth = 0)
    {
        if (!comptimeFunctions.TryGetValue(callee, out var function))
        {
            Report(SemanticAnalyzer.ComptimeError, $"'{callee}' is not a comptime function.", span);
            return null;
        }

        if (depth >= MaxDepth)
        {
            Report(SemanticAnalyzer.ComptimeDepthExceeded, $"Maximum comptime call depth exceeded calling '{callee}'.", span);
            return null;
        }

        if (argumentExpressions.Count != function.Parameters.Count)
        {
            Report(SemanticAnalyzer.WrongArgumentCount, $"'{callee}' takes exactly {function.Parameters.Count} argument(s), got {argumentExpressions.Count}.", span);
            return null;
        }

        var localEnv = new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);
        var evaluatedArgs = new List<ComptimeValue>(function.Parameters.Count);
        for (var i = 0; i < function.Parameters.Count; i++)
        {
            var parameter = function.Parameters[i];
            var paramType = ResolveType(parameter.Type, localEnv, allowMetaType: true);
            if (paramType.Kind == TypeKind.Error)
                return null;
            var raw = EvaluateExpression(argumentExpressions[i], callerEnv ?? EmptyEnv, depth + 1, callName: null);
            if (raw is null)
                return null;
            var coerced = Coerce(raw, paramType, argumentExpressions[i].Span);
            if (coerced is null)
                return null;
            if (!localEnv.TryAdd(parameter.Name, coerced))
            {
                Report(SemanticAnalyzer.DuplicateName, $"'{parameter.Name}' is already declared.", parameter.Span);
                return null;
            }
            evaluatedArgs.Add(coerced);
        }

        var canonicalName = evaluatedArgs.Count == 0
            ? callee
            : $"{callee}<{string.Join(", ", evaluatedArgs.Select(a => a.FormatKey()))}>";

        if (_cache.TryGetValue(canonicalName, out var cached))
            return cached;

        if (!_inProgress.Add(canonicalName))
        {
            Report(SemanticAnalyzer.ComptimeDepthExceeded, $"Cyclic comptime evaluation for '{canonicalName}'.", span);
            return null;
        }

        try
        {
            var expectedReturn = function.ReturnType is null
                ? LumenType.Void
                : ResolveType(function.ReturnType, localEnv, allowMetaType: true);
            if (expectedReturn.Kind == TypeKind.Error)
                return null;

            ComptimeValue? result;
            if (function.ExpressionBody is { } exprBody)
            {
                result = EvaluateExpression(exprBody, localEnv, depth + 1, canonicalName);
            }
            else
            {
                var (returned, value) = ExecuteBlock(function.Body, localEnv, depth + 1, canonicalName);
                if (!returned)
                {
                    if (expectedReturn.Kind != TypeKind.Void)
                        Report(SemanticAnalyzer.MissingReturn, $"Comptime function '{callee}' must return a value.", function.Span);
                    return null;
                }
                result = value;
            }

            if (result is null)
                return null;
            if (function.ReturnType is not null)
                result = Coerce(result, expectedReturn, span);
            else
                result = Finalize(result, span);

            if (result is null)
                return null;

            _cache[canonicalName] = result;
            return result;
        }
        finally
        {
            _inProgress.Remove(canonicalName);
        }
    }

    public ComptimeValue? EvaluateValue(Expression expression, IReadOnlyDictionary<string, ComptimeValue>? env = null) =>
        EvaluateExpression(expression, env ?? EmptyEnv, depth: 0, callName: null);

    public ComptimeValue? CoerceValue(ComptimeValue value, LumenType target, TextSpan span) =>
        Coerce(value, target, span);

    public ComptimeValue? FinalizeValue(ComptimeValue value, TextSpan span) =>
        Finalize(value, span);

    private (bool Returned, ComptimeValue? Value) ExecuteBlock(
        IReadOnlyList<Statement> statements,
        Dictionary<string, ComptimeValue> env,
        int depth,
        string? callName)
    {
        var added = new List<string>();
        try
        {
            foreach (var statement in statements)
            {
                switch (statement)
                {
                    case LetStatement let:
                        var value = EvaluateExpression(let.Initializer, env, depth, callName);
                        if (value is null)
                            return (false, null);
                        if (let.Type is not null)
                        {
                            var declared = ResolveType(let.Type, env, allowMetaType: true);
                            if (declared.Kind == TypeKind.Error)
                                return (false, null);
                            value = Coerce(value, declared, let.Span);
                        }
                        else
                            value = Finalize(value, let.Span);
                        if (value is null)
                            return (false, null);
                        if (!env.TryAdd(let.Name, value))
                        {
                            Report(SemanticAnalyzer.DuplicateName, $"'{let.Name}' is already declared.", let.Span);
                            return (false, null);
                        }
                        added.Add(let.Name);
                        break;

                    case AssignStatement assign:
                        if (assign.Target is not NameExpression targetName || !env.TryGetValue(targetName.Name, out var current))
                        {
                            Report(SemanticAnalyzer.ComptimeError, "Comptime assignment requires a declared local variable.", assign.Target.Span);
                            return (false, null);
                        }
                        var rhs = EvaluateExpression(assign.Value, env, depth, callName);
                        if (rhs is null)
                            return (false, null);
                        var updated = assign.Operator is { } op
                            ? EvaluateBinary(op, current, rhs, assign.Span)
                            : Coerce(rhs, current.Type, assign.Span);
                        if (updated is null)
                            return (false, null);
                        env[targetName.Name] = updated;
                        break;

                    case IfStatement ifStatement:
                        var condition = EvaluateExpression(ifStatement.Condition, env, depth, callName);
                        if (condition is null)
                            return (false, null);
                        if (condition is not ComptimeValue.BoolValue condBool)
                        {
                            Report(SemanticAnalyzer.TypeMismatch, $"If condition must be 'bool', got '{condition.Type}'.", ifStatement.Condition.Span);
                            return (false, null);
                        }
                        if (condBool.Value)
                        {
                            var thenResult = ExecuteBlock(ifStatement.ThenBody, env, depth, callName);
                            if (thenResult.Returned)
                                return thenResult;
                        }
                        else if (ifStatement.ElseBody is { } elseBody)
                        {
                            var elseResult = ExecuteBlock(elseBody, env, depth, callName);
                            if (elseResult.Returned)
                                return elseResult;
                        }
                        break;

                    case ReturnStatement ret:
                        if (ret.Value is null)
                            return (true, null);
                        var returnedValue = EvaluateExpression(ret.Value, env, depth, callName);
                        return (true, returnedValue);

                    case ExpressionStatement expr:
                        if (EvaluateExpression(expr.Expression, env, depth, callName) is null)
                            return (false, null);
                        break;

                    default:
                        Report(SemanticAnalyzer.ComptimeError, $"Statement '{statement.GetType().Name}' is not supported at compile time.", statement.Span);
                        return (false, null);
                }
            }
            return (false, null);
        }
        finally
        {
            foreach (var name in added)
                env.Remove(name);
        }
    }

    private ComptimeValue? EvaluateExpression(
        Expression expression,
        IReadOnlyDictionary<string, ComptimeValue> env,
        int depth,
        string? callName)
    {
        switch (expression)
        {
            case IntegerLiteral literal:
                if (!Int128.TryParse(literal.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var intValue)
                    || intValue > LumenType.U64.MaxValue)
                {
                    Report(SemanticAnalyzer.LiteralOutOfRange, $"Integer literal '{literal.Text}' is out of range.", literal.Span);
                    return null;
                }
                return new ComptimeValue.IntValue(intValue, LumenType.UntypedInt);

            case FloatLiteral literal:
                var floatValue = double.Parse(literal.Text, CultureInfo.InvariantCulture);
                if (double.IsInfinity(floatValue))
                {
                    Report(SemanticAnalyzer.LiteralOutOfRange, $"Float literal '{literal.Text}' is out of range.", literal.Span);
                    return null;
                }
                return new ComptimeValue.FloatValue(floatValue, LumenType.UntypedFloat);

            case BoolLiteral literal:
                return new ComptimeValue.BoolValue(literal.Value);

            case StringLiteral literal:
                return new ComptimeValue.StringValue(SemanticAnalyzer.UnescapeString(literal.Text));

            case NameExpression name:
                if (env.TryGetValue(name.Name, out var local))
                    return local;
                if (LumenType.TryParse(name.Name) is { } builtin)
                    return new ComptimeValue.TypeValue(builtin);
                if (types.TryGetValue(name.Name, out var declared))
                    return new ComptimeValue.TypeValue(declared);
                Report(SemanticAnalyzer.UnknownName, $"Unknown comptime name '{name.Name}'.", name.Span);
                return null;

            case UnaryExpression unary:
                var operand = EvaluateExpression(unary.Operand, env, depth, callName);
                if (operand is null)
                    return null;
                return operand switch
                {
                    ComptimeValue.IntValue i when i.IntType.Kind == TypeKind.UntypedInt => i with { Value = -i.Value },
                    ComptimeValue.IntValue i when i.IntType.Signed =>
                        -i.Value < i.IntType.MinValue
                            ? FailNull(SemanticAnalyzer.LiteralOutOfRange, "Integer overflow in comptime evaluation.", unary.Span)
                            : i with { Value = -i.Value },
                    ComptimeValue.IntValue i =>
                        FailNull(SemanticAnalyzer.NegateUnsigned, $"Cannot negate a value of unsigned type '{i.IntType}'.", unary.Span),
                    ComptimeValue.FloatValue f => f with { Value = -f.Value },
                    _ => FailNull(SemanticAnalyzer.TypeMismatch, $"Cannot negate a value of type '{operand.Type}'.", unary.Span),
                };

            case BinaryExpression binary:
                var left = EvaluateExpression(binary.Left, env, depth, callName);
                var right = EvaluateExpression(binary.Right, env, depth, callName);
                if (left is null || right is null)
                    return null;
                return EvaluateBinary(binary.Operator, left, right, binary.Span);

            case CallExpression call:
                return EvaluateCall(call.Callee, call.Arguments, call.Span, env, depth);

            case StructTypeExpression structExpr:
            {
                if (structExpr.TypeParameters is { Count: > 0 })
                    return FailNull(SemanticAnalyzer.ComptimeError, "Parameterized struct expressions must be bound with 'const Name = struct<...> { ... }'.", structExpr.Span);
                var snapshot = new Dictionary<string, ComptimeValue>(env, StringComparer.Ordinal);
                var name = callName ?? $"<struct@{structExpr.Span.Start}>";
                var info = new StructInfo(name);
                structs[name] = info;
                types[name] = info.Type;
                registerStruct(info, structExpr, snapshot);
                return new ComptimeValue.TypeValue(info.Type);
            }

            case InterfaceTypeExpression interfaceExpr:
            {
                if (interfaceExpr.TypeParameters is { Count: > 0 })
                    return FailNull(SemanticAnalyzer.ComptimeError, "Parameterized interface expressions must be bound with 'const Name = interface<...> { ... }'.", interfaceExpr.Span);
                var snapshot = new Dictionary<string, ComptimeValue>(env, StringComparer.Ordinal);
                var name = callName ?? $"<interface@{interfaceExpr.Span.Start}>";
                var info = new InterfaceInfo(name);
                types[name] = info.Type;
                registerInterface(info, interfaceExpr, snapshot);
                return new ComptimeValue.TypeValue(info.Type);
            }

            case TypeExpression typeExpr:
                return new ComptimeValue.TypeValue(ResolveType(typeExpr.Type, env));

            default:
                Report(SemanticAnalyzer.ComptimeError, $"Expression '{expression.GetType().Name}' is not supported at compile time.", expression.Span);
                return null;
        }
    }

    private ComptimeValue? EvaluateBinary(BinaryOperator op, ComptimeValue left, ComptimeValue right, TextSpan span)
    {
        var isEquality = op is BinaryOperator.Equal or BinaryOperator.NotEqual;
        var isRelational = op is BinaryOperator.Less or BinaryOperator.LessEqual or BinaryOperator.Greater or BinaryOperator.GreaterEqual;

        if (left.Type.IsUntyped && !right.Type.IsUntyped)
        {
            if (Coerce(left, right.Type, span) is not { } coercedLeft)
                return null;
            left = coercedLeft;
        }
        else if (right.Type.IsUntyped && !left.Type.IsUntyped)
        {
            if (Coerce(right, left.Type, span) is not { } coercedRight)
                return null;
            right = coercedRight;
        }
        else if (left.Type.IsUntyped && right.Type.IsUntyped && (isEquality || isRelational))
        {
            if (Finalize(left, span) is not { } finalLeft || Finalize(right, span) is not { } finalRight)
                return null;
            left = finalLeft;
            right = finalRight;
        }

        if (left.Type != right.Type)
            return FailNull(SemanticAnalyzer.OperandMismatch, $"Operands have different types '{left.Type}' and '{right.Type}'.", span);

        if (isEquality)
        {
            var equal = (left, right) switch
            {
                (ComptimeValue.TypeValue a, ComptimeValue.TypeValue b) => a.Value == b.Value,
                (ComptimeValue.IntValue a, ComptimeValue.IntValue b) => a.Value == b.Value,
                (ComptimeValue.FloatValue a, ComptimeValue.FloatValue b) => a.Value == b.Value,
                (ComptimeValue.BoolValue a, ComptimeValue.BoolValue b) => a.Value == b.Value,
                (ComptimeValue.StringValue a, ComptimeValue.StringValue b) => string.Equals(a.Value, b.Value, StringComparison.Ordinal),
                _ => false,
            };
            return new ComptimeValue.BoolValue(op == BinaryOperator.Equal ? equal : !equal);
        }

        if (left is ComptimeValue.IntValue li && right is ComptimeValue.IntValue ri)
        {
            if (isRelational)
            {
                return new ComptimeValue.BoolValue(op switch
                {
                    BinaryOperator.Less => li.Value < ri.Value,
                    BinaryOperator.LessEqual => li.Value <= ri.Value,
                    BinaryOperator.Greater => li.Value > ri.Value,
                    _ => li.Value >= ri.Value,
                });
            }
            if (op == BinaryOperator.Divide && ri.Value == 0)
                return FailNull(SemanticAnalyzer.ComptimeError, "Division by zero in comptime evaluation.", span);
            var value = op switch
            {
                BinaryOperator.Add => li.Value + ri.Value,
                BinaryOperator.Subtract => li.Value - ri.Value,
                BinaryOperator.Multiply => li.Value * ri.Value,
                _ => li.Value / ri.Value,
            };
            if (!li.IntType.IsUntyped && (value < li.IntType.MinValue || value > li.IntType.MaxValue))
                return FailNull(SemanticAnalyzer.LiteralOutOfRange, "Integer overflow in comptime evaluation.", span);
            return new ComptimeValue.IntValue(value, li.IntType);
        }

        if (left is ComptimeValue.FloatValue lf && right is ComptimeValue.FloatValue rf)
        {
            if (isRelational)
            {
                return new ComptimeValue.BoolValue(op switch
                {
                    BinaryOperator.Less => lf.Value < rf.Value,
                    BinaryOperator.LessEqual => lf.Value <= rf.Value,
                    BinaryOperator.Greater => lf.Value > rf.Value,
                    _ => lf.Value >= rf.Value,
                });
            }
            var value = op switch
            {
                BinaryOperator.Add => lf.Value + rf.Value,
                BinaryOperator.Subtract => lf.Value - rf.Value,
                BinaryOperator.Multiply => lf.Value * rf.Value,
                _ => lf.Value / rf.Value,
            };
            if (lf.FloatType == LumenType.F32)
                value = (float)value;
            return new ComptimeValue.FloatValue(value, lf.FloatType);
        }

        return FailNull(SemanticAnalyzer.TypeMismatch, $"Operator '{op}' is not supported for type '{left.Type}'.", span);
    }

    private ComptimeValue? Finalize(ComptimeValue value, TextSpan span) => value switch
    {
        ComptimeValue.IntValue { IntType.Kind: TypeKind.UntypedInt } i => Coerce(i, LumenType.I32, span),
        ComptimeValue.FloatValue { FloatType.Kind: TypeKind.UntypedFloat } f => Coerce(f, LumenType.F64, span),
        _ => value,
    };

    private ComptimeValue? Coerce(ComptimeValue value, LumenType target, TextSpan span)
    {
        if (value is ComptimeValue.IntValue i && i.IntType.Kind == TypeKind.UntypedInt && target.IsInteger)
        {
            if (i.Value < target.MinValue || i.Value > target.MaxValue)
                return FailNull(SemanticAnalyzer.LiteralOutOfRange, $"Integer literal {i.Value} is out of range for '{target}'.", span);
            return new ComptimeValue.IntValue(i.Value, target);
        }
        if (value is ComptimeValue.FloatValue f && f.FloatType.Kind == TypeKind.UntypedFloat && target.IsFloat)
        {
            var number = target == LumenType.F32 ? (double)(float)f.Value : f.Value;
            if (double.IsInfinity(number))
                return FailNull(SemanticAnalyzer.LiteralOutOfRange, $"Float literal is out of range for '{target}'.", span);
            return new ComptimeValue.FloatValue(number, target);
        }
        if (value.Type == target)
            return value;
        return FailNull(SemanticAnalyzer.TypeMismatch, $"Cannot convert {value.Type} to '{target}'.", span);
    }

    private LumenType ResolveNamedType(string name, TextSpan span)
    {
        if (LumenType.TryParse(name) is { } type)
            return type;
        if (types.TryGetValue(name, out type))
            return type;
        Report(SemanticAnalyzer.UnknownType, $"Unknown type '{name}'.", span);
        return LumenType.Error;
    }

    private ComptimeValue? FailNull(string code, string message, TextSpan span)
    {
        Report(code, message, span);
        return null;
    }

    private void Report(string code, string message, TextSpan span) =>
        diagnostics.Add(new Diagnostic(code, message, DiagnosticSeverity.Error, span));

    private static readonly IReadOnlyDictionary<string, ComptimeValue> EmptyEnv =
        new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);
}
