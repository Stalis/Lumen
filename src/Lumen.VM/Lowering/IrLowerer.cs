using System.Globalization;
using Lumen.Parser;
using Lumen.Parser.Syntax;
using Lumen.VM.Ir;

namespace Lumen.VM.Lowering;

public sealed record LoweringResult(IrProgram? Program, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Program is not null;
}

/// <summary>
/// Lowers the AST to linear IR and performs the minimal name checks this slice needs.
/// Semantics here are provisional (see implementation plan): 64-bit integers, no shadowing, print is the only built-in,
/// <c>i32</c> is the only accepted type name (recorded but not enforced), functions are top-level and hoisted.
/// </summary>
public static class IrLowerer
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

    private const string PrintName = "print";
    private const string I32 = "i32";

    private sealed record FunctionInfo(int Index, FunctionDeclaration Declaration)
    {
        public bool ReturnsValue => Declaration.ReturnType is not null;
    }

    public static LoweringResult Lower(ProgramSyntax program)
    {
        var diagnostics = new List<Diagnostic>();
        var functions = new Dictionary<string, FunctionInfo>(StringComparer.Ordinal);
        var declarations = new List<FunctionDeclaration>();

        // Pass 1: collect top-level functions so they can be called before their declaration.
        foreach (var declaration in program.Statements.OfType<FunctionDeclaration>())
        {
            if (declaration.Name == PrintName)
                diagnostics.Add(Error(BuiltinNameReserved, $"'{PrintName}' is a built-in and cannot be declared.", declaration.Span));
            else if (functions.ContainsKey(declaration.Name))
                diagnostics.Add(Error(DuplicateName, $"'{declaration.Name}' is already declared.", declaration.Span));
            else
            {
                functions[declaration.Name] = new FunctionInfo(declarations.Count + 1, declaration);
                declarations.Add(declaration);
            }
        }

        var irFunctions = new List<IrFunction>();

        var main = new Builder("main", functions, diagnostics, inFunction: false);
        foreach (var statement in program.Statements)
            if (statement is not FunctionDeclaration)
                main.LowerStatement(statement);
        irFunctions.Add(main.Build(0));

        foreach (var declaration in declarations)
        {
            var builder = new Builder(declaration.Name, functions, diagnostics, inFunction: true);
            builder.LowerFunction(declaration);
            irFunctions.Add(builder.Build(declaration.Parameters.Count));
        }

        return diagnostics.Count > 0
            ? new LoweringResult(null, diagnostics)
            : new LoweringResult(new IrProgram(irFunctions), []);
    }

    private static Diagnostic Error(string code, string message, TextSpan span) =>
        new(code, message, DiagnosticSeverity.Error, span);

    private sealed class Builder(
        string name,
        Dictionary<string, FunctionInfo> functions,
        List<Diagnostic> diagnostics,
        bool inFunction)
    {
        private readonly List<Instruction> _instructions = [];
        private readonly List<string?> _names = [];
        private readonly Dictionary<string, Register> _scope = new(StringComparer.Ordinal);
        private FunctionDeclaration? _current;

        public IrFunction Build(int parameterCount) => new(name, parameterCount, _instructions, _names);

        public void LowerFunction(FunctionDeclaration function)
        {
            _current = function;

            foreach (var parameter in function.Parameters)
            {
                CheckType(parameter.Type, parameter.Span);
                // Parameters take the first registers, in order, even if a name is invalid.
                var register = NewRegister(parameter.Name);
                if (!_scope.TryAdd(parameter.Name, register))
                    Error(DuplicateName, $"'{parameter.Name}' is already declared.", parameter.Span);
            }

            if (function.ReturnType is { } returnType)
                CheckType(returnType, function.Span);

            foreach (var statement in function.Body)
                LowerStatement(statement);

            if (function.ReturnType is not null && function.Body.LastOrDefault() is not ReturnStatement)
                Error(MissingReturn, $"Function '{function.Name}' must end with a return statement.", function.Span);

            Emit(Opcode.RetVoid, default, default, default, 0, function.Span);
        }

        public void LowerStatement(Statement statement)
        {
            switch (statement)
            {
                case LetStatement let:
                    LowerLet(let);
                    break;
                case ExpressionStatement expr:
                    LowerExpression(expr.Expression, allowVoid: true);
                    break;
                case ReturnStatement ret:
                    LowerReturn(ret);
                    break;
                case FunctionDeclaration nested:
                    Error(NestedFunction, "Functions can only be declared at the top level.", nested.Span);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(statement), statement.GetType().Name, null);
            }
        }

        private void LowerReturn(ReturnStatement ret)
        {
            var value = ret.Value is null ? null : LowerExpression(ret.Value, allowVoid: false);

            if (!inFunction)
            {
                Error(ReturnOutsideFunction, "'return' is only allowed inside a function.", ret.Span);
                return;
            }

            var returnsValue = _current!.ReturnType is not null;
            if (returnsValue != (ret.Value is not null))
            {
                Error(
                    ReturnValueMismatch,
                    returnsValue
                        ? $"Function '{_current.Name}' must return a value."
                        : $"Function '{_current.Name}' does not return a value.",
                    ret.Span);
                return;
            }

            if (ret.Value is null)
                Emit(Opcode.RetVoid, default, default, default, 0, ret.Span);
            else if (value is { } v)
                Emit(Opcode.Ret, default, v, default, 0, ret.Span);
        }

        private void CheckType(string type, TextSpan span)
        {
            if (type != I32)
                Error(UnknownType, $"Unknown type '{type}'.", span);
        }

        private void LowerLet(LetStatement let)
        {
            var value = LowerExpression(let.Initializer, allowVoid: false);

            if (let.Name == PrintName)
                Error(BuiltinNameReserved, $"'{PrintName}' is a built-in and cannot be declared.", let.Span);
            else if (_scope.ContainsKey(let.Name))
                Error(DuplicateName, $"'{let.Name}' is already declared.", let.Span);
            else
            {
                // Declared even if the initializer failed, to avoid cascading unknown-name errors.
                var variable = NewRegister(let.Name);
                _scope[let.Name] = variable;
                if (value is { } v)
                    Emit(Opcode.Copy, variable, v, default, 0, let.Span);
            }
        }

        private Register? LowerExpression(Expression expression, bool allowVoid)
        {
            switch (expression)
            {
                case IntegerLiteral literal:
                    if (!long.TryParse(literal.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                    {
                        Error(LiteralOutOfRange, $"Integer literal '{literal.Text}' is out of range.", literal.Span);
                        return null;
                    }

                    var constant = NewRegister(null);
                    Emit(Opcode.LoadConst, constant, default, default, value, literal.Span);
                    return constant;

                case NameExpression name:
                    if (_scope.TryGetValue(name.Name, out var register))
                        return register;
                    Error(UnknownName, $"Unknown name '{name.Name}'.", name.Span);
                    return null;

                case UnaryExpression unary:
                    var operand = LowerExpression(unary.Operand, allowVoid: false);
                    if (operand is not { } o)
                        return null;
                    var negated = NewRegister(null);
                    Emit(Opcode.Neg, negated, o, default, 0, unary.Span);
                    return negated;

                case BinaryExpression binary:
                    // Lower both sides before bailing out so errors in either are reported.
                    var left = LowerExpression(binary.Left, allowVoid: false);
                    var right = LowerExpression(binary.Right, allowVoid: false);
                    if (left is not { } l || right is not { } r)
                        return null;
                    var result = NewRegister(null);
                    Emit(
                        binary.Operator switch
                        {
                            BinaryOperator.Add => Opcode.Add,
                            BinaryOperator.Subtract => Opcode.Sub,
                            BinaryOperator.Multiply => Opcode.Mul,
                            BinaryOperator.Divide => Opcode.Div,
                            _ => throw new ArgumentOutOfRangeException(nameof(expression), binary.Operator, null),
                        },
                        result, l, r, 0, binary.Span);
                    return result;

                case CallExpression call:
                    return LowerCall(call, allowVoid);

                default:
                    throw new ArgumentOutOfRangeException(nameof(expression), expression.GetType().Name, null);
            }
        }

        // Returns the result register of a value-returning user function; print and void functions yield null.
        private Register? LowerCall(CallExpression call, bool allowVoid)
        {
            if (call.Callee == PrintName)
            {
                LowerPrint(call, allowVoid);
                return null;
            }

            if (!functions.TryGetValue(call.Callee, out var function))
            {
                Error(UnknownFunction, $"Unknown function '{call.Callee}'.", call.Span);
                return null;
            }

            var expected = function.Declaration.Parameters.Count;
            if (call.Arguments.Count != expected)
            {
                Error(WrongArgumentCount, $"'{call.Callee}' takes exactly {expected} argument(s), got {call.Arguments.Count}.", call.Span);
                return null;
            }

            var arguments = call.Arguments.Select(a => LowerExpression(a, allowVoid: false)).ToList();
            if (!function.ReturnsValue && !allowVoid)
            {
                Error(NoValue, $"'{call.Callee}' does not produce a value.", call.Span);
                return null;
            }

            if (arguments.Any(a => a is null))
                return null;

            var destination = NewRegister(null);
            _instructions.Add(new Instruction(
                Opcode.Call, destination, default, default, function.Index, call.Span,
                arguments.Select(a => a!.Value).ToArray()));
            return function.ReturnsValue ? destination : null;
        }

        private void LowerPrint(CallExpression call, bool allowVoid)
        {
            if (call.Arguments.Count != 1)
            {
                Error(WrongArgumentCount, $"'{PrintName}' takes exactly 1 argument, got {call.Arguments.Count}.", call.Span);
                return;
            }

            var argument = LowerExpression(call.Arguments[0], allowVoid: false);
            if (!allowVoid)
            {
                Error(NoValue, $"'{PrintName}' does not produce a value.", call.Span);
                return;
            }

            if (argument is { } a)
                Emit(Opcode.Print, default, a, default, 0, call.Span);
        }

        private Register NewRegister(string? registerName)
        {
            _names.Add(registerName);
            return new Register(_names.Count - 1);
        }

        private void Emit(Opcode opcode, Register dst, Register a, Register b, long constant, TextSpan span) =>
            _instructions.Add(new Instruction(opcode, dst, a, b, constant, span));

        private void Error(string code, string message, TextSpan span) =>
            diagnostics.Add(LumenError(code, message, span));

        private static Diagnostic LumenError(string code, string message, TextSpan span) =>
            IrLowerer.Error(code, message, span);
    }
}
