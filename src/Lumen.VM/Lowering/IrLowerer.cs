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
/// Semantics here are provisional (see implementation plan): 64-bit integers, no shadowing, print is the only built-in.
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

    private const string PrintName = "print";

    public static LoweringResult Lower(ProgramSyntax program)
    {
        var lowerer = new Builder();
        foreach (var statement in program.Statements)
            lowerer.LowerStatement(statement);

        return lowerer.Diagnostics.Count > 0
            ? new LoweringResult(null, lowerer.Diagnostics)
            : new LoweringResult(new IrProgram(lowerer.Instructions, lowerer.Names), []);
    }

    private sealed class Builder
    {
        public readonly List<Instruction> Instructions = [];
        public readonly List<string?> Names = [];
        public readonly List<Diagnostic> Diagnostics = [];
        private readonly Dictionary<string, Register> _scope = new(StringComparer.Ordinal);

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
                default:
                    throw new ArgumentOutOfRangeException(nameof(statement), statement.GetType().Name, null);
            }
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
                    LowerCall(call, allowVoid);
                    return null;

                default:
                    throw new ArgumentOutOfRangeException(nameof(expression), expression.GetType().Name, null);
            }
        }

        // print yields no value, so a call never returns a register.
        private void LowerCall(CallExpression call, bool allowVoid)
        {
            if (call.Callee != PrintName)
            {
                Error(UnknownFunction, $"Unknown function '{call.Callee}'.", call.Span);
                return;
            }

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

        private Register NewRegister(string? name)
        {
            Names.Add(name);
            return new Register(Names.Count - 1);
        }

        private void Emit(Opcode opcode, Register dst, Register a, Register b, long constant, TextSpan span) =>
            Instructions.Add(new Instruction(opcode, dst, a, b, constant, span));

        private void Error(string code, string message, TextSpan span) =>
            Diagnostics.Add(new Diagnostic(code, message, DiagnosticSeverity.Error, span));
    }
}
