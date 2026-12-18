using System.Globalization;
using Lumen.Parser;
using Lumen.Parser.Syntax;

namespace Lumen.Semantics;

public sealed record AnalysisResult(TypedProgram? Program, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Program is not null;
}

/// <summary>
/// Resolves names and types. Semantics are provisional (docs/numeric-types.md): literals take their type from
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
    public const string TypeMismatch = "LUM1020";
    public const string OperandMismatch = "LUM1021";
    public const string NegateUnsigned = "LUM1022";

    private const string PrintName = "print";

    private sealed record Signature(
        int Index,
        FunctionDeclaration Declaration,
        IReadOnlyList<LumenType> ParameterTypes,
        LumenType ReturnType);

    public static AnalysisResult Analyze(ProgramSyntax program)
    {
        var diagnostics = new List<Diagnostic>();
        var signatures = new Dictionary<string, Signature>(StringComparer.Ordinal);
        var ordered = new List<Signature>();

        // Pass 1: collect top-level functions and their signatures so they can be called before their declaration.
        foreach (var declaration in program.Statements.OfType<FunctionDeclaration>())
        {
            if (declaration.Name == PrintName)
            {
                Report(diagnostics, BuiltinNameReserved, $"'{PrintName}' is a built-in and cannot be declared.", declaration.Span);
                continue;
            }

            if (signatures.ContainsKey(declaration.Name))
            {
                Report(diagnostics, DuplicateName, $"'{declaration.Name}' is already declared.", declaration.Span);
                continue;
            }

            var parameterTypes = declaration.Parameters
                .Select(p => ResolveType(p.Type, p.Span, diagnostics))
                .ToArray();
            var returnType = declaration.ReturnType is null
                ? LumenType.Void
                : ResolveType(declaration.ReturnType, declaration.Span, diagnostics);

            var signature = new Signature(ordered.Count, declaration, parameterTypes, returnType);
            signatures[declaration.Name] = signature;
            ordered.Add(signature);
        }

        var main = new FunctionAnalyzer(signatures, diagnostics, current: null, LumenType.Void);
        var topLevel = new List<TypedStatement>();
        foreach (var statement in program.Statements)
            if (statement is not FunctionDeclaration && main.Statement(statement) is { } typed)
                topLevel.Add(typed);

        var functions = new List<TypedFunction>();
        foreach (var signature in ordered)
        {
            var declaration = signature.Declaration;
            var analyzer = new FunctionAnalyzer(signatures, diagnostics, declaration, signature.ReturnType);

            var parameters = new List<TypedParameter>();
            for (var i = 0; i < declaration.Parameters.Count; i++)
            {
                var parameter = declaration.Parameters[i];
                parameters.Add(new TypedParameter(parameter.Name, signature.ParameterTypes[i]));
                if (!analyzer.DeclareParameter(parameter.Name, signature.ParameterTypes[i]))
                    Report(diagnostics, DuplicateName, $"'{parameter.Name}' is already declared.", parameter.Span);
            }

            var body = new List<TypedStatement>();
            foreach (var statement in declaration.Body)
                if (analyzer.Statement(statement) is { } typed)
                    body.Add(typed);

            if (declaration.ReturnType is not null && declaration.Body.LastOrDefault() is not ReturnStatement)
                Report(diagnostics, MissingReturn, $"Function '{declaration.Name}' must end with a return statement.", declaration.Span);

            functions.Add(new TypedFunction(declaration.Name, parameters, signature.ReturnType, body, declaration.Span));
        }

        return diagnostics.Count > 0
            ? new AnalysisResult(null, diagnostics)
            : new AnalysisResult(new TypedProgram(functions, topLevel), []);
    }

    private static LumenType ResolveType(string name, TextSpan span, List<Diagnostic> diagnostics)
    {
        if (LumenType.TryParse(name) is { } type)
            return type;
        Report(diagnostics, UnknownType, $"Unknown type '{name}'.", span);
        return LumenType.Error;
    }

    private static void Report(List<Diagnostic> diagnostics, string code, string message, TextSpan span) =>
        diagnostics.Add(new Diagnostic(code, message, DiagnosticSeverity.Error, span));

    private sealed class FunctionAnalyzer(
        Dictionary<string, Signature> signatures,
        List<Diagnostic> diagnostics,
        FunctionDeclaration? current,
        LumenType returnType)
    {
        private readonly Dictionary<string, LumenType> _scope = new(StringComparer.Ordinal);

        public bool DeclareParameter(string name, LumenType type) => _scope.TryAdd(name, type);

        private void Error(string code, string message, TextSpan span) => Report(diagnostics, code, message, span);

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
                case FunctionDeclaration nested:
                    Error(NestedFunction, "Functions can only be declared at the top level.", nested.Span);
                    return null;
                default:
                    throw new ArgumentOutOfRangeException(nameof(statement), statement.GetType().Name, null);
            }
        }

        private TypedStatement? Let(LetStatement let)
        {
            TypedExpression init;
            if (let.Type is not null)
            {
                var declared = ResolveType(let.Type, let.Span, diagnostics);
                init = Coerce(Infer(let.Initializer, allowVoid: false), declared);
            }
            else
                init = Finalize(Infer(let.Initializer, allowVoid: false));

            if (let.Name == PrintName)
                Error(BuiltinNameReserved, $"'{PrintName}' is a built-in and cannot be declared.", let.Span);
            else if (_scope.ContainsKey(let.Name))
                Error(DuplicateName, $"'{let.Name}' is already declared.", let.Span);
            else
            {
                // Declared even if the initializer failed, to avoid cascading unknown-name errors.
                var type = let.Type is not null ? LumenType.TryParse(let.Type) ?? LumenType.Error : init.Type;
                _scope[let.Name] = type;
                return new TypedLet(let.Name, init, let.Span);
            }

            return null;
        }

        private TypedStatement? Return(ReturnStatement ret)
        {
            var value = ret.Value is null ? null : Infer(ret.Value, allowVoid: false);

            if (current is null)
            {
                Error(ReturnOutsideFunction, "'return' is only allowed inside a function.", ret.Span);
                return null;
            }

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

            return new TypedReturn(value is null ? null : Coerce(value, returnType), ret.Span);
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

                case NameExpression name:
                    if (!_scope.TryGetValue(name.Name, out var type))
                    {
                        Error(UnknownName, $"Unknown name '{name.Name}'.", name.Span);
                        return new TypedError(name.Span);
                    }

                    return type.Kind == TypeKind.Error
                        ? new TypedError(name.Span)
                        : new TypedName(name.Name, type, name.Span);

                case UnaryExpression unary:
                    return Negate(unary);

                case BinaryExpression binary:
                    return Binary(binary);

                case CallExpression call:
                    return Call(call, allowVoid);

                default:
                    throw new ArgumentOutOfRangeException(nameof(expression), expression.GetType().Name, null);
            }
        }

        private TypedExpression Negate(UnaryExpression unary)
        {
            var operand = Infer(unary.Operand, allowVoid: false);
            switch (operand)
            {
                case TypedError:
                    return operand;
                // Minus applied to a literal is a negative literal, so that e.g. -128 fits in i8.
                case TypedInt { Type.Kind: TypeKind.UntypedInt } i:
                    return i with { Value = -i.Value, Span = unary.Span };
                case TypedFloat { Type.Kind: TypeKind.UntypedFloat } f:
                    return f with { Value = -f.Value, Span = unary.Span };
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

            if (left.Type.IsUntyped && !right.Type.IsUntyped)
                left = Coerce(left, right.Type);
            else if (right.Type.IsUntyped && !left.Type.IsUntyped)
                right = Coerce(right, left.Type);

            if (left is TypedError || right is TypedError)
                return new TypedError(binary.Span);

            if (left.Type != right.Type)
            {
                Error(OperandMismatch, $"Operands have different types '{left.Type}' and '{right.Type}'.", binary.Span);
                return new TypedError(binary.Span);
            }

            return new TypedBinary(binary.Operator, left, right, left.Type, binary.Span);
        }

        private TypedExpression Call(CallExpression call, bool allowVoid)
        {
            if (call.Callee == PrintName)
            {
                if (call.Arguments.Count != 1)
                {
                    Error(WrongArgumentCount, $"'{PrintName}' takes exactly 1 argument, got {call.Arguments.Count}.", call.Span);
                    return new TypedError(call.Span);
                }

                var argument = Finalize(Infer(call.Arguments[0], allowVoid: false));
                if (!allowVoid)
                {
                    Error(NoValue, $"'{PrintName}' does not produce a value.", call.Span);
                    return new TypedError(call.Span);
                }

                return argument is TypedError ? argument : new TypedPrint(argument, call.Span);
            }

            if (!signatures.TryGetValue(call.Callee, out var signature))
            {
                Error(UnknownFunction, $"Unknown function '{call.Callee}'.", call.Span);
                return new TypedError(call.Span);
            }

            var expected = signature.ParameterTypes.Count;
            if (call.Arguments.Count != expected)
            {
                Error(WrongArgumentCount, $"'{call.Callee}' takes exactly {expected} argument(s), got {call.Arguments.Count}.", call.Span);
                return new TypedError(call.Span);
            }

            var arguments = call.Arguments
                .Select((a, i) => Coerce(Infer(a, allowVoid: false), signature.ParameterTypes[i]))
                .ToList();

            if (signature.ReturnType.Kind == TypeKind.Void && !allowVoid)
            {
                Error(NoValue, $"'{call.Callee}' does not produce a value.", call.Span);
                return new TypedError(call.Span);
            }

            return arguments.Any(a => a is TypedError)
                ? new TypedError(call.Span)
                : new TypedCall(signature.Index, arguments, signature.ReturnType, call.Span);
        }

        // ---- Typing of literals --------------------------------------------------------------

        // Untyped literals take their default type: i32 / f64.
        private TypedExpression Finalize(TypedExpression expression) => expression.Type.Kind switch
        {
            TypeKind.UntypedInt => Coerce(expression, LumenType.I32),
            TypeKind.UntypedFloat => Coerce(expression, LumenType.F64),
            _ => expression,
        };

        // Makes expression have exactly the target type or reports why it cannot.
        private TypedExpression Coerce(TypedExpression expression, LumenType target)
        {
            if (expression is TypedError || target.Kind == TypeKind.Error)
                return new TypedError(expression.Span);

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
