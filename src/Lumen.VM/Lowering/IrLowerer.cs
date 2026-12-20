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
    public static IrProgram Lower(TypedProgram program) => Lower(program, includeComptime: false);

    public static IrProgram Lower(TypedProgram program, bool includeComptime)
    {
        var functions = new List<IrFunction>();
        var strings = new List<string>();
        var stringIndices = new Dictionary<string, int>(StringComparer.Ordinal);
        var types = new List<LumenType>();
        var typeIndices = new Dictionary<LumenType, int>();

        var indexMap = new int[program.Functions.Count];
        var nextIrIndex = 1;
        for (var i = 0; i < program.Functions.Count; i++)
        {
            if (includeComptime || !program.Functions[i].IsComptime)
                indexMap[i] = nextIrIndex++;
            else
                indexMap[i] = -1;
        }

        var main = new Builder("main", program, parameters: [], strings, stringIndices, types, typeIndices, indexMap, isComptime: false);
        foreach (var statement in program.TopLevel)
            main.Statement(statement);
        functions.Add(main.Build());

        for (var i = 0; i < program.Functions.Count; i++)
        {
            var function = program.Functions[i];
            if (!includeComptime && function.IsComptime)
                continue;
            var builder = new Builder(function.Name, program, function.Parameters, strings, stringIndices, types, typeIndices, indexMap, function.IsComptime);
            foreach (var statement in function.Body)
                builder.Statement(statement);
            builder.Emit(Opcode.RetVoid, default, default, default, 0, function.Span);
            functions.Add(builder.Build());
        }

        return new IrProgram(functions, strings, types);
    }

    private sealed class Builder
    {
        private readonly string _name;
        private readonly TypedProgram _program;
        private readonly int _parameterCount;
        private readonly bool _isComptime;
        private readonly List<string> _strings;
        private readonly Dictionary<string, int> _stringIndices;
        private readonly List<LumenType> _typesList;
        private readonly Dictionary<LumenType, int> _typeIndices;
        private readonly int[] _indexMap;
        private readonly List<Instruction> _instructions = [];
        private readonly List<string?> _names = [];
        private readonly List<LumenType> _types = [];
        private readonly Dictionary<string, Register> _scope = new(StringComparer.Ordinal);
        private readonly Stack<List<string>> _blockLocals = new();
        private readonly Stack<(List<int> Breaks, List<int> Continues)> _loopFrames = new();

        public Builder(
            string name,
            TypedProgram program,
            IReadOnlyList<TypedParameter> parameters,
            List<string> strings,
            Dictionary<string, int> stringIndices,
            List<LumenType> typesList,
            Dictionary<LumenType, int> typeIndices,
            int[] indexMap,
            bool isComptime)
        {
            _name = name;
            _program = program;
            _parameterCount = parameters.Count;
            _isComptime = isComptime;
            _strings = strings;
            _stringIndices = stringIndices;
            _typesList = typesList;
            _typeIndices = typeIndices;
            _indexMap = indexMap;
            foreach (var parameter in parameters)
                _scope[parameter.Name] = NewRegister(parameter.Name, parameter.Type);
        }

        public IrFunction Build() => new(_name, _parameterCount, _instructions, _names, _types, _isComptime);

        public void Statement(TypedStatement statement)
        {
            switch (statement)
            {
                case TypedLet let:
                    var value = Value(let.Initializer);
                    var variable = NewRegister(let.Name, let.Initializer.Type);
                    _scope[let.Name] = variable;
                    if (_blockLocals.TryPeek(out var added))
                        added.Add(let.Name);
                    Emit(Opcode.Copy, variable, value, default, 0, let.Span);
                    break;
                case TypedIf ifStatement:
                    If(ifStatement);
                    break;
                case TypedLoop loopStatement:
                    Loop(loopStatement);
                    break;
                case TypedBreak brk:
                    _loopFrames.Peek().Breaks.Add(_instructions.Count);
                    Emit(Opcode.Jump, default, default, default, 0, brk.Span);
                    break;
                case TypedContinue cont:
                    _loopFrames.Peek().Continues.Add(_instructions.Count);
                    Emit(Opcode.Jump, default, default, default, 0, cont.Span);
                    break;
                case TypedCatchStatement catchStatement:
                    CatchStmt(catchStatement);
                    break;
                case TypedAssign assign:
                    Assign(assign);
                    break;
                case TypedExpressionStatement expr:
                    Expression(expr.Expression);
                    break;
                case TypedReturn { Value: null } ret:
                    Emit(Opcode.RetVoid, default, default, default, 0, ret.Span);
                    break;
                case TypedReturn ret:
                    Emit(Opcode.Ret, default, Value(ret.Value!), default, 0, ret.Span);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(statement), statement.GetType().Name, null);
            }
        }

        // Evaluates an expression whose result is stored somewhere. Aggregate values are copied when read from a
        // variable or container; temporaries (literals, call results) are already fresh.
        private Register Value(TypedExpression expression)
        {
            var register = Expression(expression)!.Value;
            if (expression.Type.IsArray && expression is TypedName or TypedField or TypedIndex)
            {
                var copy = NewRegister(null, expression.Type);
                Emit(Opcode.CopyArray, copy, register, default, 0, expression.Span);
                return copy;
            }
            if (expression.Type.IsErrorUnion && expression is TypedName or TypedField or TypedIndex)
            {
                var errorCopy = NewRegister(null, expression.Type);
                Emit(Opcode.CopyErrorUnion, errorCopy, register, default, 0, expression.Span);
                return errorCopy;
            }
            if ((expression.Type.IsStruct || expression.Type.IsInterface) && expression is TypedName or TypedField or TypedIndex)
            {
                var structCopy = NewRegister(null, expression.Type);
                Emit(expression.Type.IsStruct ? Opcode.CopyStruct : Opcode.CopyInterface, structCopy, register, default, 0, expression.Span);
                return structCopy;
            }
            return register;
        }

        private void Assign(TypedAssign assign)
        {
            switch (assign.Target)
            {
                case TypedName name:
                    var variable = _scope[name.Name];
                    var value = assign.Operator is null ? Value(assign.Value) : Expression(assign.Value)!.Value;
                    if (assign.Operator is { } op)
                        Emit(OpcodeOf(op), variable, variable, value, 0, assign.Span);
                    else
                        Emit(Opcode.Copy, variable, value, default, 0, assign.Span);
                    break;

                case TypedField field:
                    var obj = Expression(field.Target)!.Value;
                    var operand = assign.Operator is null ? Value(assign.Value) : Expression(assign.Value)!.Value;
                    if (assign.Operator is { } fieldOp)
                    {
                        var current = NewRegister(null, field.Type);
                        Emit(Opcode.LoadField, current, obj, default, field.Index, assign.Span);
                        var updated = NewRegister(null, field.Type);
                        Emit(OpcodeOf(fieldOp), updated, current, operand, 0, assign.Span);
                        operand = updated;
                    }

                    Emit(Opcode.StoreField, default, obj, operand, field.Index, assign.Span);
                    break;

                case TypedIndex index:
                    var arr = Expression(index.Target)!.Value;
                    var idx = Expression(index.Index)!.Value;
                    var elem = assign.Operator is null ? Value(assign.Value) : Expression(assign.Value)!.Value;
                    if (assign.Operator is { } indexOp)
                    {
                        var current = NewRegister(null, index.Type);
                        Emit(Opcode.LoadIndex, current, arr, idx, 0, assign.Span);
                        var updated = NewRegister(null, index.Type);
                        Emit(OpcodeOf(indexOp), updated, current, elem, 0, assign.Span);
                        elem = updated;
                    }

                    Emit(Opcode.StoreIndex, elem, arr, idx, 0, assign.Span);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(assign), assign.Target.GetType().Name, null);
            }
        }

        private void If(TypedIf ifStatement)
        {
            var condition = Expression(ifStatement.Condition)!.Value;
            var jumpToElse = _instructions.Count;
            Emit(Opcode.JumpIfFalse, default, condition, default, 0, ifStatement.Span);
            Block(ifStatement.ThenBody);
            if (ifStatement.ElseBody is { } elseBody)
            {
                var jumpToEnd = _instructions.Count;
                Emit(Opcode.Jump, default, default, default, 0, ifStatement.Span);
                Patch(jumpToElse, _instructions.Count);
                Block(elseBody);
                Patch(jumpToEnd, _instructions.Count);
            }
            else
                Patch(jumpToElse, _instructions.Count);
        }

        private void Loop(TypedLoop loop)
        {
            var outerAdded = new List<string>();
            _blockLocals.Push(outerAdded);
            if (loop.Init is not null)
                Statement(loop.Init);

            var condLabel = _instructions.Count;
            int? exitJump = null;
            if (loop.Condition is not null)
            {
                var condition = Expression(loop.Condition)!.Value;
                exitJump = _instructions.Count;
                Emit(Opcode.JumpIfFalse, default, condition, default, 0, loop.Span);
            }

            var frame = (Breaks: new List<int>(), Continues: new List<int>());
            _loopFrames.Push(frame);
            Block(loop.Body);
            _loopFrames.Pop();

            var stepLabel = _instructions.Count;
            foreach (var jump in frame.Continues)
                Patch(jump, stepLabel);

            if (loop.Step is not null)
                Statement(loop.Step);

            Emit(Opcode.Jump, default, default, default, condLabel, loop.Span);

            var endLabel = _instructions.Count;
            if (exitJump is { } condExit)
                Patch(condExit, endLabel);
            foreach (var jump in frame.Breaks)
                Patch(jump, endLabel);

            _blockLocals.Pop();
            foreach (var name in outerAdded)
                _scope.Remove(name);
        }

        private void CatchStmt(TypedCatchStatement catchStatement)
        {
            var eu = Expression(catchStatement.Target)!.Value;
            var isErr = NewRegister(null, LumenType.Bool);
            Emit(Opcode.IsError, isErr, eu, default, 0, catchStatement.Span);
            var endJump = _instructions.Count;
            Emit(Opcode.JumpIfFalse, default, isErr, default, 0, catchStatement.Span);

            var added = new List<string>();
            _blockLocals.Push(added);
            if (catchStatement.ErrorName is { } errorName)
            {
                var errReg = NewRegister(errorName, LumenType.String);
                Emit(Opcode.UnwrapErr, errReg, eu, default, 0, catchStatement.Span);
                _scope[errorName] = errReg;
                added.Add(errorName);
            }
            foreach (var statement in catchStatement.Body)
                Statement(statement);
            _blockLocals.Pop();
            foreach (var name in added)
                _scope.Remove(name);

            Patch(endJump, _instructions.Count);
        }

        private void Block(IReadOnlyList<TypedStatement> statements)
        {
            var added = new List<string>();
            _blockLocals.Push(added);
            foreach (var statement in statements)
                Statement(statement);
            _blockLocals.Pop();
            foreach (var name in added)
                _scope.Remove(name);
        }

        private void Patch(int index, int target) =>
            _instructions[index] = _instructions[index] with { Constant = target };

        private static Opcode OpcodeOf(Parser.Syntax.BinaryOperator op) => op switch
        {
            Parser.Syntax.BinaryOperator.Add => Opcode.Add,
            Parser.Syntax.BinaryOperator.Subtract => Opcode.Sub,
            Parser.Syntax.BinaryOperator.Multiply => Opcode.Mul,
            Parser.Syntax.BinaryOperator.Divide => Opcode.Div,
            Parser.Syntax.BinaryOperator.Equal => Opcode.Eq,
            Parser.Syntax.BinaryOperator.NotEqual => Opcode.Ne,
            Parser.Syntax.BinaryOperator.Less => Opcode.Lt,
            Parser.Syntax.BinaryOperator.LessEqual => Opcode.Le,
            Parser.Syntax.BinaryOperator.Greater => Opcode.Gt,
            Parser.Syntax.BinaryOperator.GreaterEqual => Opcode.Ge,
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
        };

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

                case TypedBool b:
                    var boolean = NewRegister(null, b.Type);
                    Emit(Opcode.LoadConst, boolean, default, default, b.Value ? 1L : 0L, b.Span);
                    return boolean;

                case TypedString s:
                    if (!_stringIndices.TryGetValue(s.Value, out var stringIndex))
                    {
                        stringIndex = _strings.Count;
                        _strings.Add(s.Value);
                        _stringIndices[s.Value] = stringIndex;
                    }
                    var str = NewRegister(null, s.Type);
                    Emit(Opcode.LoadConst, str, default, default, stringIndex, s.Span);
                    return str;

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
                    Emit(OpcodeOf(binary.Operator), result, left, right, 0, binary.Span);
                    return result;

                case TypedSqrt sqrt:
                    var argument = Expression(sqrt.Argument)!.Value;
                    var root = NewRegister(null, sqrt.Type);
                    Emit(Opcode.Sqrt, root, argument, default, 0, sqrt.Span);
                    return root;

                case TypedPrint print:
                    Emit(Opcode.Print, default, Expression(print.Argument)!.Value, default, 0, print.Span);
                    return null;

                case TypedCall call:
                    var arguments = call.Arguments
                        .Select((a, i) => call.HasSelf && i == 0 ? Expression(a)!.Value : Value(a))
                        .ToArray();
                    var destination = NewRegister(null, call.Type);
                    _instructions.Add(new Instruction(
                        Opcode.Call, destination, default, default, _indexMap[call.FunctionIndex], call.Span, arguments));
                    return call.Type.Kind == TypeKind.Void ? null : destination;

                case TypedInterfaceConvert convert:
                    var source = Value(convert.Value);
                    var boxed = NewRegister(null, convert.Type);
                    Emit(Opcode.BoxInterface, boxed, source, default, 0, convert.Span);
                    return boxed;

                case TypedInterfaceCall interfaceCall:
                    var receiver = Expression(interfaceCall.Receiver)!.Value;
                    var interfaceArgs = interfaceCall.Arguments.Select(Value).ToArray();
                    var interfaceDestination = NewRegister(null, interfaceCall.Type);
                    _instructions.Add(new Instruction(Opcode.CallInterface, interfaceDestination, receiver, default, 0,
                        interfaceCall.Span, interfaceArgs, interfaceCall.Method));
                    return interfaceCall.Type.Kind == TypeKind.Void ? null : interfaceDestination;

                case TypedField field:
                    var holder = Expression(field.Target)!.Value;
                    var loaded = NewRegister(null, field.Type);
                    Emit(Opcode.LoadField, loaded, holder, default, field.Index, field.Span);
                    return loaded;

                case TypedStructLiteral literal:
                    var created = NewRegister(null, literal.Type);
                    Emit(Opcode.NewStruct, created, default, default, literal.Values.Count, literal.Span);
                    for (var index = 0; index < literal.Values.Count; index++)
                        Emit(Opcode.StoreField, default, created, Value(literal.Values[index]), index, literal.Span);
                    return created;

                case TypedArrayLiteral array:
                    var createdArray = NewRegister(null, array.Type);
                    Emit(Opcode.NewArray, createdArray, default, default, array.Elements.Count, array.Span);
                    for (var elementIndex = 0; elementIndex < array.Elements.Count; elementIndex++)
                    {
                        var idxReg = NewRegister(null, LumenType.Usize);
                        Emit(Opcode.LoadConst, idxReg, default, default, elementIndex, array.Span);
                        Emit(Opcode.StoreIndex, Value(array.Elements[elementIndex]), createdArray, idxReg, 0, array.Span);
                    }
                    return createdArray;

                case TypedIndex index:
                    var arrayReg = Expression(index.Target)!.Value;
                    var indexReg = Expression(index.Index)!.Value;
                    var element = NewRegister(null, index.Type);
                    Emit(Opcode.LoadIndex, element, arrayReg, indexReg, 0, index.Span);
                    return element;

                case TypedErrorValue errorValue:
                    var messageReg = Expression(errorValue.Message)!.Value;
                    var errReg = NewRegister(null, errorValue.Type);
                    Emit(Opcode.MakeErr, errReg, messageReg, default, 0, errorValue.Span);
                    return errReg;

                case TypedWrapOk wrapOk:
                    var okReg = NewRegister(null, wrapOk.Type);
                    if (wrapOk.Value is null)
                        Emit(Opcode.MakeOk, okReg, default, default, 0, wrapOk.Span);
                    else
                        Emit(Opcode.MakeOk, okReg, Value(wrapOk.Value), default, 1, wrapOk.Span);
                    return okReg;

                case TypedTry tryExpr:
                {
                    var eu = Expression(tryExpr.Operand)!.Value;
                    var isErr = NewRegister(null, LumenType.Bool);
                    Emit(Opcode.IsError, isErr, eu, default, 0, tryExpr.Span);
                    var okJump = _instructions.Count;
                    Emit(Opcode.JumpIfFalse, default, isErr, default, 0, tryExpr.Span);
                    var msg = NewRegister(null, LumenType.String);
                    Emit(Opcode.UnwrapErr, msg, eu, default, 0, tryExpr.Span);
                    var propagated = NewRegister(null, tryExpr.ReturnUnionType);
                    Emit(Opcode.MakeErr, propagated, msg, default, 0, tryExpr.Span);
                    Emit(Opcode.Ret, default, propagated, default, 0, tryExpr.Span);
                    Patch(okJump, _instructions.Count);
                    if (tryExpr.Type.Kind == TypeKind.Void)
                        return null;
                    var unwrapped = NewRegister(null, tryExpr.Type);
                    Emit(Opcode.UnwrapOk, unwrapped, eu, default, 0, tryExpr.Span);
                    return unwrapped;
                }

                case TypedCatch catchExpr:
                {
                    var eu = Expression(catchExpr.Target)!.Value;
                    var dst = NewRegister(null, catchExpr.Type);
                    var isErr = NewRegister(null, LumenType.Bool);
                    Emit(Opcode.IsError, isErr, eu, default, 0, catchExpr.Span);
                    var okJump = _instructions.Count;
                    Emit(Opcode.JumpIfFalse, default, isErr, default, 0, catchExpr.Span);
                    Emit(Opcode.Copy, dst, Value(catchExpr.Fallback), default, 0, catchExpr.Span);
                    var endJump = _instructions.Count;
                    Emit(Opcode.Jump, default, default, default, 0, catchExpr.Span);
                    Patch(okJump, _instructions.Count);
                    var unwrapped = NewRegister(null, catchExpr.Type);
                    Emit(Opcode.UnwrapOk, unwrapped, eu, default, 0, catchExpr.Span);
                    Emit(Opcode.Copy, dst, unwrapped, default, 0, catchExpr.Span);
                    Patch(endJump, _instructions.Count);
                    return dst;
                }

                case TypedLoadType loadType:
                    if (!_typeIndices.TryGetValue(loadType.Value, out var typeIndex))
                    {
                        typeIndex = _typesList.Count;
                        _typesList.Add(loadType.Value);
                        _typeIndices[loadType.Value] = typeIndex;
                    }
                    var typeReg = NewRegister(null, loadType.Type);
                    Emit(Opcode.LoadType, typeReg, default, default, typeIndex, loadType.Span);
                    return typeReg;

                case TypedMakeType makeType:
                    var capturedArgs = makeType.CapturedValues.Select(Value).ToArray();
                    var createdTypeReg = NewRegister(null, makeType.Type);
                    _instructions.Add(new Instruction(
                        Opcode.MakeType, createdTypeReg, default, default, makeType.TypeExprId,
                        makeType.Span, capturedArgs, CapturedNames: makeType.CapturedNames));
                    return createdTypeReg;

                case TypedTypeQuery typeQuery:
                    var typeTarget = Expression(typeQuery.Target)!.Value;
                    var queryArgs = typeQuery.Arguments.Select(Value).ToArray();
                    var queryDst = NewRegister(null, typeQuery.Type);
                    _instructions.Add(new Instruction(
                        Opcode.TypeQuery, queryDst, typeTarget, default, 0,
                        typeQuery.Span, queryArgs, typeQuery.Member));
                    return queryDst;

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
