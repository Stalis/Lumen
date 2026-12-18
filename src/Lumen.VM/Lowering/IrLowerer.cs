using Lumen.Parser;
using Lumen.Semantics;
using Lumen.VM.Ir;

namespace Lumen.VM.Lowering;

public sealed record LoweringResult(IrProgram? Program, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Program is not null;
}

/// <summary>Translates the typed HIR (already checked by the semantic analyzer) to linear IR.</summary>
public static class IrLowerer
{
    public static IrProgram Lower(TypedProgram program)
    {
        var functions = new List<IrFunction>();

        var main = new Builder("main", program, parameters: []);
        foreach (var statement in program.TopLevel)
            main.Statement(statement);
        functions.Add(main.Build());

        foreach (var function in program.Functions)
        {
            var builder = new Builder(function.Name, program, function.Parameters);
            foreach (var statement in function.Body)
                builder.Statement(statement);
            builder.Emit(Opcode.RetVoid, default, default, default, 0, function.Span);
            functions.Add(builder.Build());
        }

        // Index 0 is main; HIR function i is IR function i + 1.
        return new IrProgram(functions);
    }

    private sealed class Builder
    {
        private readonly string _name;
        private readonly TypedProgram _program;
        private readonly int _parameterCount;
        private readonly List<Instruction> _instructions = [];
        private readonly List<string?> _names = [];
        private readonly List<LumenType> _types = [];
        private readonly Dictionary<string, Register> _scope = new(StringComparer.Ordinal);

        public Builder(string name, TypedProgram program, IReadOnlyList<TypedParameter> parameters)
        {
            _name = name;
            _program = program;
            _parameterCount = parameters.Count;
            foreach (var parameter in parameters)
                _scope[parameter.Name] = NewRegister(parameter.Name, parameter.Type);
        }

        public IrFunction Build() => new(_name, _parameterCount, _instructions, _names, _types);

        public void Statement(TypedStatement statement)
        {
            switch (statement)
            {
                case TypedLet let:
                    var value = Expression(let.Initializer);
                    var variable = NewRegister(let.Name, let.Initializer.Type);
                    _scope[let.Name] = variable;
                    Emit(Opcode.Copy, variable, value!.Value, default, 0, let.Span);
                    break;
                case TypedExpressionStatement expr:
                    Expression(expr.Expression);
                    break;
                case TypedReturn { Value: null } ret:
                    Emit(Opcode.RetVoid, default, default, default, 0, ret.Span);
                    break;
                case TypedReturn ret:
                    Emit(Opcode.Ret, default, Expression(ret.Value!)!.Value, default, 0, ret.Span);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(statement), statement.GetType().Name, null);
            }
        }

        // Returns null for expressions without a value (print, calls of void functions).
        private Register? Expression(TypedExpression expression)
        {
            switch (expression)
            {
                case TypedInt i:
                    var integer = NewRegister(null, i.Type);
                    // u64 values above long.MaxValue are reinterpreted.
                    Emit(Opcode.LoadConst, integer, default, default, i.Value < 0 ? (long)i.Value : unchecked((long)(ulong)i.Value), i.Span);
                    return integer;

                case TypedFloat f:
                    var real = NewRegister(null, f.Type);
                    Emit(Opcode.LoadConst, real, default, default, BitConverter.DoubleToInt64Bits(f.Value), f.Span);
                    return real;

                case TypedName name:
                    return _scope[name.Name];

                case TypedUnary unary:
                    var operand = Expression(unary.Operand)!.Value;
                    var negated = NewRegister(null, unary.Type);
                    Emit(Opcode.Neg, negated, operand, default, 0, unary.Span);
                    return negated;

                case TypedBinary binary:
                    var left = Expression(binary.Left)!.Value;
                    var right = Expression(binary.Right)!.Value;
                    var result = NewRegister(null, binary.Type);
                    Emit(
                        binary.Operator switch
                        {
                            Parser.Syntax.BinaryOperator.Add => Opcode.Add,
                            Parser.Syntax.BinaryOperator.Subtract => Opcode.Sub,
                            Parser.Syntax.BinaryOperator.Multiply => Opcode.Mul,
                            Parser.Syntax.BinaryOperator.Divide => Opcode.Div,
                            _ => throw new ArgumentOutOfRangeException(nameof(expression), binary.Operator, null),
                        },
                        result, left, right, 0, binary.Span);
                    return result;

                case TypedPrint print:
                    Emit(Opcode.Print, default, Expression(print.Argument)!.Value, default, 0, print.Span);
                    return null;

                case TypedCall call:
                    var arguments = call.Arguments.Select(a => Expression(a)!.Value).ToArray();
                    var destination = NewRegister(null, call.Type);
                    _instructions.Add(new Instruction(
                        Opcode.Call, destination, default, default, call.FunctionIndex + 1, call.Span, arguments));
                    return call.Type.Kind == TypeKind.Void ? null : destination;

                default:
                    throw new ArgumentOutOfRangeException(nameof(expression), expression.GetType().Name, null);
            }
        }

        private Register NewRegister(string? name, LumenType type)
        {
            _names.Add(name);
            _types.Add(type);
            return new Register(_names.Count - 1);
        }

        public void Emit(Opcode opcode, Register dst, Register a, Register b, long constant, TextSpan span) =>
            _instructions.Add(new Instruction(opcode, dst, a, b, constant, span));
    }
}
