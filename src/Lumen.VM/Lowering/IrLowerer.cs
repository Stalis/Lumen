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

        var ownershipByFn = (program.OwnershipDecisions ?? [])
            .GroupBy(d => d.FunctionName, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => string.Join("; ", g.Select(d =>
                    $"{d.ParameterName}: {d.OriginalType.Name} -> {d.EffectiveType.Name} [{OwnershipPrinter.FormatLabel(d)}]")),
                StringComparer.Ordinal);

        var mainBorrowedScalars = CollectBorrowedScalars(program.TopLevel);
        var main = new Builder("main", parameters: [], hasSelf: false, isDestructor: false, mainBorrowedScalars, strings, stringIndices, types, typeIndices, indexMap, isComptime: false, headerComment: null);
        foreach (var statement in program.TopLevel)
            main.Statement(statement);
        var entryReturnsErrorUnion = false;
        if (program.EntryFunctionIndex >= 0 && indexMap[program.EntryFunctionIndex] >= 0)
        {
            var entryFn = program.Functions[program.EntryFunctionIndex];
            entryReturnsErrorUnion = entryFn.ReturnType.IsErrorUnion;
            var entryResult = main.EmitEntryCall(indexMap[program.EntryFunctionIndex], entryFn.ReturnType, entryFn.Span);
            main.DropCurrentScope(entryFn.Span);
            if (entryReturnsErrorUnion)
                main.Emit(Opcode.Ret, default, entryResult, default, 0, entryFn.Span);
        }
        else
            main.DropCurrentScope(program.TopLevel.Count > 0 ? program.TopLevel[^1].Span : default);
        functions.Add(main.Build());

        for (var i = 0; i < program.Functions.Count; i++)
        {
            var function = program.Functions[i];
            if (!includeComptime && function.IsComptime)
                continue;
            var isDestructor = function.HasSelf && function.Name.EndsWith(".deinit", StringComparison.Ordinal);
            var borrowedScalars = CollectBorrowedScalars(function.Body);
            ownershipByFn.TryGetValue(function.Name, out var headerComment);
            var builder = new Builder(function.Name, function.Parameters, function.HasSelf, isDestructor, borrowedScalars, strings, stringIndices, types, typeIndices, indexMap, function.IsComptime, headerComment, function.FilePath, function.MovesSelf);
            foreach (var statement in function.Body)
                builder.Statement(statement);
            builder.DropAllScopes(function.Span);
            builder.Emit(Opcode.RetVoid, default, default, default, 0, function.Span);
            functions.Add(builder.Build());
        }

        var destructors = CollectDestructors(program, indexMap);
        var tests = program.Tests is { Count: > 0 } typedTests
            ? typedTests.Select(t => new IrTest(t.Name, indexMap[t.FunctionIndex], t.Span, t.IsWhitebox)).ToArray()
            : null;
        var functionIndexMap = new Dictionary<int, int>(program.Functions.Count);
        for (var i = 0; i < indexMap.Length; i++)
        {
            if (indexMap[i] >= 0)
                functionIndexMap[i] = indexMap[i];
        }
        return new IrProgram(
            functions, strings, types, destructors, entryReturnsErrorUnion, tests, functionIndexMap,
            program.ExternFunctions, program.ExternTypes, program.ExternDirectives);
    }

    private static Dictionary<LumenType, int> CollectDestructors(TypedProgram program, int[] indexMap)
    {
        var destructors = new Dictionary<LumenType, int>();
        var visited = new HashSet<StructInfo>();

        void VisitType(LumenType type)
        {
            if (type.Struct is { } info)
            {
                if (!visited.Add(info))
                    return;
                if (info.Methods.TryGetValue("deinit", out var dtor) && indexMap[dtor.FunctionIndex] >= 0)
                    destructors[info.Type] = indexMap[dtor.FunctionIndex];
                foreach (var field in info.Fields)
                    VisitType(field.Type);
            }
            else if (type.IsArray && type.ElementType is { } elem)
            {
                VisitType(elem);
            }
            else if ((type.IsRc || type.IsMemoryHandle) && type.InnerType is { } inner)
            {
                VisitType(inner);
            }
            else if (type.IsErrorUnion && type.PayloadType is { } payload)
            {
                VisitType(payload);
            }
        }

        void VisitExpression(TypedExpression? expr)
        {
            if (expr is null) return;
            VisitType(expr.Type);
            switch (expr)
            {
                case TypedUnary u: VisitExpression(u.Operand); break;
                case TypedBinary b: VisitExpression(b.Left); VisitExpression(b.Right); break;
                case TypedCall c: foreach (var a in c.Arguments) VisitExpression(a); break;
                case TypedExternCall ec: foreach (var a in ec.Arguments) VisitExpression(a); break;
                case TypedInterfaceConvert ic: VisitExpression(ic.Value); break;
                case TypedInterfaceCall ic: VisitExpression(ic.Receiver); foreach (var a in ic.Arguments) VisitExpression(a); break;
                case TypedField f: VisitExpression(f.Target); break;
                case TypedStructLiteral sl: foreach (var v in sl.Values) VisitExpression(v); break;
                case TypedArrayLiteral al: foreach (var e in al.Elements) VisitExpression(e); break;
                case TypedIndex ix: VisitExpression(ix.Target); VisitExpression(ix.Index); break;
                case TypedSqrt s: VisitExpression(s.Argument); break;
                case TypedPrint p: VisitExpression(p.Argument); break;
                case TypedTestCheck tc: VisitExpression(tc.Left); VisitExpression(tc.Right); VisitExpression(tc.Tolerance); VisitExpression(tc.Message); break;
                case TypedTestErrorCheck tec: VisitExpression(tec.Target); VisitExpression(tec.Message); break;
                case TypedErrorValue ev: VisitExpression(ev.Message); break;
                case TypedWrapOk wo: VisitExpression(wo.Value); break;
                case TypedTry t: VisitExpression(t.Operand); break;
                case TypedCatch c: VisitExpression(c.Target); VisitExpression(c.Fallback); break;
                case TypedMakeType mt: foreach (var v in mt.CapturedValues) VisitExpression(v); break;
                case TypedTypeQuery tq: VisitExpression(tq.Target); foreach (var a in tq.Arguments) VisitExpression(a); break;
                case TypedBorrow br: VisitExpression(br.Operand); break;
                case TypedDeref dr: VisitExpression(dr.Operand); break;
                case TypedNewShared ns: VisitExpression(ns.Value); break;
                case TypedMakeWeak mw: VisitExpression(mw.Source); break;
                case TypedUpgradeWeak uw: VisitExpression(uw.WeakRef); break;
                case TypedAllocBuffer ab: VisitExpression(ab.Capacity); break;
                case TypedBufferOp bo: VisitExpression(bo.Buffer); VisitExpression(bo.Index); VisitExpression(bo.Value); break;
            }
        }

        void VisitStatements(IReadOnlyList<TypedStatement> statements)
        {
            foreach (var stmt in statements)
            {
                switch (stmt)
                {
                    case TypedLet l: VisitExpression(l.Initializer); break;
                    case TypedAssign a: VisitExpression(a.Target); VisitExpression(a.Value); break;
                    case TypedReturn r: VisitExpression(r.Value); break;
                    case TypedIf i:
                        VisitExpression(i.Condition);
                        VisitStatements(i.ThenBody);
                        if (i.ElseBody is not null) VisitStatements(i.ElseBody);
                        break;
                    case TypedLoop lp:
                        if (lp.Init is not null) VisitStatements([lp.Init]);
                        VisitExpression(lp.Condition);
                        if (lp.Step is not null) VisitStatements([lp.Step]);
                        VisitStatements(lp.Body);
                        break;
                    case TypedCatchStatement cs:
                        VisitExpression(cs.Target);
                        VisitStatements(cs.Body);
                        break;
                    case TypedExpressionStatement es: VisitExpression(es.Expression); break;
                }
            }
        }

        VisitStatements(program.TopLevel);
        for (var fnIdx = 0; fnIdx < program.Functions.Count; fnIdx++)
        {
            if (indexMap[fnIdx] < 0)
                continue;
            var fn = program.Functions[fnIdx];
            foreach (var p in fn.Parameters)
                VisitType(p.Type);
            VisitType(fn.ReturnType);
            VisitStatements(fn.Body);
        }

        return destructors;
    }

    private static HashSet<string> CollectBorrowedScalars(IReadOnlyList<TypedStatement> statements)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);

        void VisitExpr(TypedExpression? expr)
        {
            if (expr is null) return;
            switch (expr)
            {
                case TypedBorrow { Operand: TypedName name } when !name.Type.IsStruct && !name.Type.IsArray && !name.Type.IsBorrow:
                    result.Add(name.Name);
                    break;
                case TypedBorrow b: VisitExpr(b.Operand); break;
                case TypedDeref d: VisitExpr(d.Operand); break;
                case TypedNewShared ns: VisitExpr(ns.Value); break;
                case TypedMakeWeak mw: VisitExpr(mw.Source); break;
                case TypedUpgradeWeak uw: VisitExpr(uw.WeakRef); break;
                case TypedAllocBuffer ab: VisitExpr(ab.Capacity); break;
                case TypedBufferOp bo: VisitExpr(bo.Buffer); VisitExpr(bo.Index); VisitExpr(bo.Value); break;
                case TypedUnary u: VisitExpr(u.Operand); break;
                case TypedBinary b: VisitExpr(b.Left); VisitExpr(b.Right); break;
                case TypedCall c: foreach (var a in c.Arguments) VisitExpr(a); break;
                case TypedExternCall ec: foreach (var a in ec.Arguments) VisitExpr(a); break;
                case TypedInterfaceConvert ic: VisitExpr(ic.Value); break;
                case TypedInterfaceCall ic: VisitExpr(ic.Receiver); foreach (var a in ic.Arguments) VisitExpr(a); break;
                case TypedField f: VisitExpr(f.Target); break;
                case TypedStructLiteral sl: foreach (var v in sl.Values) VisitExpr(v); break;
                case TypedArrayLiteral al: foreach (var e in al.Elements) VisitExpr(e); break;
                case TypedIndex ix: VisitExpr(ix.Target); VisitExpr(ix.Index); break;
                case TypedSqrt s: VisitExpr(s.Argument); break;
                case TypedPrint p: VisitExpr(p.Argument); break;
                case TypedTestCheck tc: VisitExpr(tc.Left); VisitExpr(tc.Right); VisitExpr(tc.Tolerance); VisitExpr(tc.Message); break;
                case TypedTestErrorCheck tec: VisitExpr(tec.Target); VisitExpr(tec.Message); break;
                case TypedErrorValue ev: VisitExpr(ev.Message); break;
                case TypedWrapOk wo: VisitExpr(wo.Value); break;
                case TypedTry t: VisitExpr(t.Operand); break;
                case TypedCatch c: VisitExpr(c.Target); VisitExpr(c.Fallback); break;
                case TypedMakeType mt: foreach (var v in mt.CapturedValues) VisitExpr(v); break;
                case TypedTypeQuery tq: VisitExpr(tq.Target); foreach (var a in tq.Arguments) VisitExpr(a); break;
            }
        }

        void VisitStmts(IReadOnlyList<TypedStatement> list)
        {
            foreach (var stmt in list)
            {
                switch (stmt)
                {
                    case TypedLet l: VisitExpr(l.Initializer); break;
                    case TypedAssign a: VisitExpr(a.Target); VisitExpr(a.Value); break;
                    case TypedReturn r: VisitExpr(r.Value); break;
                    case TypedIf i:
                        VisitExpr(i.Condition);
                        VisitStmts(i.ThenBody);
                        if (i.ElseBody is not null) VisitStmts(i.ElseBody);
                        break;
                    case TypedLoop lp:
                        if (lp.Init is not null) VisitStmts([lp.Init]);
                        VisitExpr(lp.Condition);
                        if (lp.Step is not null) VisitStmts([lp.Step]);
                        VisitStmts(lp.Body);
                        break;
                    case TypedCatchStatement cs:
                        VisitExpr(cs.Target);
                        VisitStmts(cs.Body);
                        break;
                    case TypedExpressionStatement es: VisitExpr(es.Expression); break;
                }
            }
        }

        VisitStmts(statements);
        return result;
    }

    private sealed class Builder
    {
        private readonly string _name;
        private readonly int _parameterCount;
        private readonly bool _isComptime;
        private readonly string? _headerComment;
        private readonly string? _filePath;
        private readonly bool _hasBorrowedSelf;
        private readonly List<string> _strings;
        private readonly Dictionary<string, int> _stringIndices;
        private readonly List<LumenType> _typesList;
        private readonly Dictionary<LumenType, int> _typeIndices;
        private readonly int[] _indexMap;
        private readonly List<Instruction> _instructions = [];
        private readonly List<string?> _names = [];
        private readonly List<LumenType> _types = [];
        private sealed record ScopeEntry(string Name, Register Value, LumenType Type, Register? LiveFlag, Register? RefCell = null);

        private readonly HashSet<string> _borrowedScalars;
        private readonly Dictionary<string, Register> _refCells = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Register> _scope = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ScopeEntry> _entries = new(StringComparer.Ordinal);
        private readonly List<List<ScopeEntry>> _scopes = [[]];
        private readonly Stack<List<Register>> _tempScopes = new();
        private readonly Stack<(List<int> Breaks, List<int> Continues, int BreakScopeDepth, int ContinueScopeDepth)> _loopFrames = new();

        public Builder(
            string name,
            IReadOnlyList<TypedParameter> parameters,
            bool hasSelf,
            bool isDestructor,
            HashSet<string> borrowedScalars,
            List<string> strings,
            Dictionary<string, int> stringIndices,
            List<LumenType> typesList,
            Dictionary<LumenType, int> typeIndices,
            int[] indexMap,
            bool isComptime,
            string? headerComment,
            string? filePath = null,
            bool movesSelf = false)
        {
            _name = name;
            _parameterCount = parameters.Count;
            _borrowedScalars = borrowedScalars;
            _isComptime = isComptime;
            _headerComment = headerComment;
            _filePath = filePath;
            _hasBorrowedSelf = hasSelf && !movesSelf;
            _strings = strings;
            _stringIndices = stringIndices;
            _typesList = typesList;
            _typeIndices = typeIndices;
            _indexMap = indexMap;
            // Allocate all parameter registers contiguously at r0..r(N-1) so call arguments
            // placed at registers[0..N-1] by IrInterpreter are never shifted by ref cells or live flags.
            var paramRegs = new Register[parameters.Count];
            for (var idx = 0; idx < parameters.Count; idx++)
            {
                var parameter = parameters[idx];
                var reg = NewRegister(parameter.Name, parameter.Type);
                paramRegs[idx] = reg;
                _scope[parameter.Name] = reg;
            }
            for (var idx = 0; idx < parameters.Count; idx++)
            {
                var parameter = parameters[idx];
                var reg = paramRegs[idx];
                Register? cell = null;
                if (_borrowedScalars.Contains(parameter.Name) && !parameter.Type.IsStruct && !parameter.Type.IsArray && !parameter.Type.IsBorrow)
                {
                    cell = NewRegister(null, parameter.Type);
                    Emit(Opcode.NewRef, cell.Value, reg, default, 0, default, $"ref cell for borrowed scalar '{parameter.Name}'");
                    _refCells[parameter.Name] = cell.Value;
                }
                Register? flag = null;
                if (!isDestructor && !(hasSelf && !movesSelf && idx == 0) && parameter.Type.NeedsDrop)
                {
                    var paramFlag = NewRegister(null, LumenType.Bool);
                    Emit(Opcode.LoadConst, paramFlag, default, default, 1, default, $"owned param '{parameter.Name}' live flag");
                    flag = paramFlag;
                }
                var entry = new ScopeEntry(parameter.Name, reg, parameter.Type, flag, cell);
                _entries[parameter.Name] = entry;
                _scopes[^1].Add(entry);
            }
        }

        public IrFunction Build() => new(_name, _parameterCount, _instructions, _names, _types, _isComptime, _headerComment, _filePath, _hasBorrowedSelf);

        public void DropCurrentScope(TextSpan span) => EmitDropList(_scopes[^1], span, "scope exit");

        public Register EmitEntryCall(int irIndex, LumenType returnType, TextSpan span)
        {
            var dst = NewRegister(null, returnType);
            _instructions.Add(new Instruction(Opcode.Call, dst, default, default, irIndex, span, [], Comment: "entry point"));
            return dst;
        }

        public void DropAllScopes(TextSpan span, string reason = "scope exit") => EmitDropToDepth(0, span, reason);

        private void EmitDropToDepth(int targetDepth, TextSpan span, string reason = "scope exit")
        {
            for (var s = _scopes.Count - 1; s >= targetDepth; s--)
                EmitDropList(_scopes[s], span, reason);
        }

        private void EmitDropList(List<ScopeEntry> entries, TextSpan span, string reason)
        {
            for (var idx = entries.Count - 1; idx >= 0; idx--)
            {
                var entry = entries[idx];
                if (entry.LiveFlag is { } flag)
                    EmitDropIfLive(entry.Value, flag, span, $"drop '{entry.Name}' ({reason})", entry.RefCell);
            }
        }

        private void EmitDropIfLive(Register value, Register flag, TextSpan span, string dropComment, Register? refCell = null)
        {
            var skip = _instructions.Count;
            Emit(Opcode.JumpIfFalse, default, flag, default, 0, span);
            if (refCell is { } cell)
            {
                var current = NewRegister(null, _types[cell.Index]);
                Emit(Opcode.LoadRef, current, cell, default, 0, span);
                value = current;
            }
            Emit(Opcode.Drop, default, value, default, 0, span, dropComment);
            Emit(Opcode.LoadConst, flag, default, default, 0, span);
            Patch(skip, _instructions.Count);
        }

        private void PushScope() => _scopes.Add([]);

        private void TrackTemp(Register reg, LumenType type)
        {
            if (type.NeedsDrop && _tempScopes.TryPeek(out var temps))
                temps.Add(reg);
        }

        private void ConsumeTemp(Register reg)
        {
            if (_tempScopes.TryPeek(out var temps))
                temps.Remove(reg);
        }

        private void EmitDropAllTempsWithoutClearing(TextSpan span)
        {
            foreach (var temps in _tempScopes)
            {
                for (var idx = temps.Count - 1; idx >= 0; idx--)
                    Emit(Opcode.Drop, default, temps[idx], default, 0, span, "drop temporary");
            }
        }

        private void PushTempScope() => _tempScopes.Push([]);

        private void PopTempScope(TextSpan span)
        {
            var temps = _tempScopes.Pop();
            for (var idx = temps.Count - 1; idx >= 0; idx--)
                Emit(Opcode.Drop, default, temps[idx], default, 0, span, "drop temporary");
        }

        private void PopScope(TextSpan span)
        {
            var entries = _scopes[^1];
            EmitDropList(entries, span, "scope exit");
            _scopes.RemoveAt(_scopes.Count - 1);
            foreach (var entry in entries)
            {
                _scope.Remove(entry.Name);
                _entries.Remove(entry.Name);
                _refCells.Remove(entry.Name);
            }
        }

        public void Statement(TypedStatement statement)
        {
            switch (statement)
            {
                case TypedLet let:
                    PushTempScope();
                    var value = Value(let.Initializer);
                    PopTempScope(let.Span);
                    var variable = NewRegister(let.Name, let.Initializer.Type);
                    _scope[let.Name] = variable;
                    Register? cell = null;
                    if (_borrowedScalars.Contains(let.Name) && !let.Initializer.Type.IsStruct && !let.Initializer.Type.IsArray && !let.Initializer.Type.IsBorrow)
                    {
                        cell = NewRegister(null, let.Initializer.Type);
                        Emit(Opcode.NewRef, cell.Value, value, default, 0, let.Span, $"ref cell for borrowed scalar '{let.Name}'");
                        _refCells[let.Name] = cell.Value;
                    }
                    else
                        Emit(Opcode.Copy, variable, value, default, 0, let.Span);
                    Register? flag = null;
                    if (let.Initializer.Type.NeedsDrop)
                    {
                        var letFlag = NewRegister(null, LumenType.Bool);
                        Emit(Opcode.LoadConst, letFlag, default, default, 1, let.Span, $"owning local '{let.Name}' live flag");
                        flag = letFlag;
                    }
                    var letEntry = new ScopeEntry(let.Name, variable, let.Initializer.Type, flag, cell);
                    _entries[let.Name] = letEntry;
                    _scopes[^1].Add(letEntry);
                    break;
                case TypedIf ifStatement:
                    If(ifStatement);
                    break;
                case TypedLoop loopStatement:
                    Loop(loopStatement);
                    break;
                case TypedBreak brk:
                    var breakFrame = _loopFrames.Peek();
                    EmitDropToDepth(breakFrame.BreakScopeDepth, brk.Span, "break");
                    breakFrame.Breaks.Add(_instructions.Count);
                    Emit(Opcode.Jump, default, default, default, 0, brk.Span);
                    break;
                case TypedContinue cont:
                    var continueFrame = _loopFrames.Peek();
                    EmitDropToDepth(continueFrame.ContinueScopeDepth, cont.Span, "continue");
                    continueFrame.Continues.Add(_instructions.Count);
                    Emit(Opcode.Jump, default, default, default, 0, cont.Span);
                    break;
                case TypedCatchStatement catchStatement:
                    CatchStmt(catchStatement);
                    break;
                case TypedAssign assign:
                    PushTempScope();
                    Assign(assign);
                    PopTempScope(assign.Span);
                    break;
                case TypedExpressionStatement expr:
                    PushTempScope();
                    Expression(expr.Expression);
                    PopTempScope(expr.Span);
                    break;
                case TypedReturn { Value: null } ret:
                    EmitDropToDepth(0, ret.Span, "return");
                    Emit(Opcode.RetVoid, default, default, default, 0, ret.Span);
                    break;
                case TypedReturn ret:
                    PushTempScope();
                    var returnValue = Value(ret.Value!);
                    PopTempScope(ret.Span);
                    EmitDropToDepth(0, ret.Span, "return");
                    Emit(Opcode.Ret, default, returnValue, default, 0, ret.Span);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(statement), statement.GetType().Name, null);
            }
        }

        // Evaluates an expression whose result is stored somewhere. POD aggregate values are copied when read from a
        // variable or container; owning (NeedsDrop) locals are moved (their live flag is cleared) and owning temps are consumed.
        private Register Value(TypedExpression expression)
        {
            var register = Expression(expression)!.Value;
            if (expression.Type.IsRc)
            {
                if (expression is TypedName or TypedField or TypedIndex or TypedDeref)
                {
                    var retained = NewRegister(null, expression.Type);
                    Emit(Opcode.Retain, retained, register, default, 0, expression.Span,
                        expression.Type.IsWeak ? "retain weak" : "retain strong");
                    return retained;
                }
                ConsumeTemp(register);
                return register;
            }
            if (expression.Type.NeedsDrop)
            {
                if (expression is TypedName movedName && _entries.TryGetValue(movedName.Name, out var entry) && entry.LiveFlag is { } flag)
                    Emit(Opcode.LoadConst, flag, default, default, 0, expression.Span, $"move '{movedName.Name}' (clear live flag)");
                else
                    ConsumeTemp(register);
                return register;
            }
            if (expression.Type.IsArray && expression is TypedName or TypedField or TypedIndex or TypedDeref)
            {
                var copy = NewRegister(null, expression.Type);
                Emit(Opcode.CopyArray, copy, register, default, 0, expression.Span, "deep copy POD array");
                return copy;
            }
            if (expression.Type.IsErrorUnion && expression is TypedName or TypedField or TypedIndex or TypedDeref)
            {
                var errorCopy = NewRegister(null, expression.Type);
                Emit(Opcode.CopyErrorUnion, errorCopy, register, default, 0, expression.Span, "copy error union");
                return errorCopy;
            }
            if ((expression.Type.IsStruct || expression.Type.IsInterface) && expression is TypedName or TypedField or TypedIndex or TypedDeref)
            {
                var structCopy = NewRegister(null, expression.Type);
                Emit(expression.Type.IsStruct ? Opcode.CopyStruct : Opcode.CopyInterface, structCopy, register, default, 0, expression.Span,
                    expression.Type.IsStruct ? "deep copy POD struct" : "copy interface value");
                return structCopy;
            }
            return register;
        }

        private void Assign(TypedAssign assign)
        {
            switch (assign.Target)
            {
                case TypedName name:
                    if (_refCells.TryGetValue(name.Name, out var nameCell))
                    {
                        var rhs = assign.Operator is null ? Value(assign.Value) : Expression(assign.Value)!.Value;
                        if (assign.Operator is { } cellOp)
                        {
                            var current = NewRegister(null, name.Type);
                            Emit(Opcode.LoadRef, current, nameCell, default, 0, assign.Span);
                            var updated = NewRegister(null, name.Type);
                            Emit(OpcodeOf(cellOp), updated, current, rhs, 0, assign.Span);
                            rhs = updated;
                            Emit(Opcode.StoreRef, default, nameCell, rhs, 0, assign.Span);
                        }
                        else if (_entries.TryGetValue(name.Name, out var cellEntry) && cellEntry.LiveFlag is { } cellFlag)
                        {
                            EmitDropIfLive(cellEntry.Value, cellFlag, assign.Span, $"drop old '{name.Name}' before reassignment", nameCell);
                            Emit(Opcode.StoreRef, default, nameCell, rhs, 0, assign.Span);
                            Emit(Opcode.LoadConst, cellFlag, default, default, 1, assign.Span, $"restore '{name.Name}' live flag");
                        }
                        else
                            Emit(Opcode.StoreRef, default, nameCell, rhs, 0, assign.Span);
                        break;
                    }
                    var variable = _scope[name.Name];
                    var value = assign.Operator is null ? Value(assign.Value) : Expression(assign.Value)!.Value;
                    if (assign.Operator is { } op)
                        Emit(OpcodeOf(op), variable, variable, value, 0, assign.Span);
                    else
                    {
                        if (_entries.TryGetValue(name.Name, out var entry) && entry.LiveFlag is { } flag)
                        {
                            EmitDropIfLive(variable, flag, assign.Span, $"drop old '{name.Name}' before reassignment");
                            Emit(Opcode.Copy, variable, value, default, 0, assign.Span);
                            Emit(Opcode.LoadConst, flag, default, default, 1, assign.Span, $"restore '{name.Name}' live flag");
                        }
                        else
                            Emit(Opcode.Copy, variable, value, default, 0, assign.Span);
                    }
                    break;

                case TypedDeref deref:
                    var targetCell = UnwrapIfShared(deref.Operand);
                    var derefValue = assign.Operator is null ? Value(assign.Value) : Expression(assign.Value)!.Value;
                    if (deref.Type.IsStruct || deref.Type.IsArray)
                    {
                        Emit(Opcode.StoreArena, default, targetCell, derefValue, 0, assign.Span);
                        break;
                    }
                    if (assign.Operator is { } derefOp)
                    {
                        var current = NewRegister(null, deref.Type);
                        Emit(Opcode.LoadRef, current, targetCell, default, 0, assign.Span);
                        var updated = NewRegister(null, deref.Type);
                        Emit(OpcodeOf(derefOp), updated, current, derefValue, 0, assign.Span);
                        derefValue = updated;
                    }
                    else if (deref.Type.NeedsDrop)
                    {
                        var oldValue = NewRegister(null, deref.Type);
                        Emit(Opcode.LoadRef, oldValue, targetCell, default, 0, assign.Span);
                        Emit(Opcode.Drop, default, oldValue, default, 0, assign.Span, "drop overwritten value");
                    }
                    Emit(Opcode.StoreRef, default, targetCell, derefValue, 0, assign.Span);
                    break;

                case TypedField field:
                    var obj = UnwrapAutoDeref(field.Target);
                    var operand = assign.Operator is null ? Value(assign.Value) : Expression(assign.Value)!.Value;
                    if (assign.Operator is { } fieldOp)
                    {
                        var current = NewRegister(null, field.Type);
                        Emit(Opcode.LoadField, current, obj, default, field.Index, assign.Span);
                        var updated = NewRegister(null, field.Type);
                        Emit(OpcodeOf(fieldOp), updated, current, operand, 0, assign.Span);
                        operand = updated;
                    }
                    else if (field.Type.NeedsDrop)
                    {
                        var oldField = NewRegister(null, field.Type);
                        Emit(Opcode.LoadField, oldField, obj, default, field.Index, assign.Span);
                        Emit(Opcode.Drop, default, oldField, default, 0, assign.Span, "drop overwritten field");
                    }

                    Emit(Opcode.StoreField, default, obj, operand, field.Index, assign.Span);
                    break;

                case TypedIndex index:
                    var arr = UnwrapAutoDeref(index.Target);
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
                    else if (index.Type.NeedsDrop)
                    {
                        var oldElem = NewRegister(null, index.Type);
                        Emit(Opcode.LoadIndex, oldElem, arr, idx, 0, assign.Span);
                        Emit(Opcode.Drop, default, oldElem, default, 0, assign.Span, "drop overwritten element");
                    }

                    Emit(Opcode.StoreIndex, elem, arr, idx, 0, assign.Span);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(assign), assign.Target.GetType().Name, null);
            }
        }

        private void If(TypedIf ifStatement)
        {
            PushTempScope();
            var condition = Expression(ifStatement.Condition)!.Value;
            PopTempScope(ifStatement.Span);
            var jumpToElse = _instructions.Count;
            Emit(Opcode.JumpIfFalse, default, condition, default, 0, ifStatement.Span);
            Block(ifStatement.ThenBody, ifStatement.Span);
            if (ifStatement.ElseBody is { } elseBody)
            {
                var jumpToEnd = _instructions.Count;
                Emit(Opcode.Jump, default, default, default, 0, ifStatement.Span);
                Patch(jumpToElse, _instructions.Count);
                Block(elseBody, ifStatement.Span);
                Patch(jumpToEnd, _instructions.Count);
            }
            else
                Patch(jumpToElse, _instructions.Count);
        }

        private void Loop(TypedLoop loop)
        {
            var preLoopDepth = _scopes.Count;
            PushScope();
            var initDepth = _scopes.Count;
            if (loop.Init is not null)
                Statement(loop.Init);

            var condLabel = _instructions.Count;
            int? exitJump = null;
            if (loop.Condition is not null)
            {
                PushTempScope();
                var condition = Expression(loop.Condition)!.Value;
                PopTempScope(loop.Span);
                exitJump = _instructions.Count;
                Emit(Opcode.JumpIfFalse, default, condition, default, 0, loop.Span);
            }

            var frame = (Breaks: new List<int>(), Continues: new List<int>(), BreakScopeDepth: preLoopDepth, ContinueScopeDepth: initDepth);
            _loopFrames.Push(frame);
            Block(loop.Body, loop.Span);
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

            PopScope(loop.Span);
        }

        private void CatchStmt(TypedCatchStatement catchStatement)
        {
            PushTempScope();
            var eu = Expression(catchStatement.Target)!.Value;
            var isErr = NewRegister(null, LumenType.Bool);
            Emit(Opcode.IsError, isErr, eu, default, 0, catchStatement.Span);
            var okJump = _instructions.Count;
            Emit(Opcode.JumpIfFalse, default, isErr, default, 0, catchStatement.Span);

            Register? errReg = null;
            LumenType? errType = null;
            if (catchStatement.ErrorName is { } errorName)
            {
                errType = catchStatement.Target.Type.ErrorSet?.Type ?? LumenType.ErrorValue;
                errReg = NewRegister(errorName, errType);
                Emit(Opcode.UnwrapErr, errReg.Value, eu, default, 0, catchStatement.Span);
            }
            var temps = _tempScopes.Pop();
            for (var idx = temps.Count - 1; idx >= 0; idx--)
                Emit(Opcode.Drop, default, temps[idx], default, 0, catchStatement.Span, "drop temporary");

            PushScope();
            if (catchStatement.ErrorName is { } boundName)
            {
                _scope[boundName] = errReg!.Value;
                var errEntry = new ScopeEntry(boundName, errReg.Value, errType!, null);
                _entries[boundName] = errEntry;
                _scopes[^1].Add(errEntry);
            }
            foreach (var statement in catchStatement.Body)
                Statement(statement);
            PopScope(catchStatement.Span);

            if (temps.Count > 0)
            {
                var endJump = _instructions.Count;
                Emit(Opcode.Jump, default, default, default, 0, catchStatement.Span);
                Patch(okJump, _instructions.Count);
                for (var idx = temps.Count - 1; idx >= 0; idx--)
                    Emit(Opcode.Drop, default, temps[idx], default, 0, catchStatement.Span, "drop temporary");
                Patch(endJump, _instructions.Count);
            }
            else
                Patch(okJump, _instructions.Count);
        }

        private void Block(IReadOnlyList<TypedStatement> statements, TextSpan span)
        {
            PushScope();
            foreach (var statement in statements)
                Statement(statement);
            PopScope(span);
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

        private Register UnwrapIfShared(TypedExpression expr)
        {
            var reg = Expression(expr)!.Value;
            if (expr.Type.IsShared)
            {
                var inner = NewRegister(null, expr.Type.InnerType!);
                Emit(Opcode.UnwrapShared, inner, reg, default, 0, expr.Span, "unwrap shared handle");
                return inner;
            }
            if (expr.Type.IsSlot)
            {
                var inner = NewRegister(null, expr.Type.InnerType!);
                Emit(Opcode.UnwrapSlot, inner, reg, default, 0, expr.Span, "unwrap slot handle");
                return inner;
            }
            return reg;
        }

        private Register UnwrapAutoDeref(TypedExpression expr)
        {
            var reg = Expression(expr)!.Value;
            if (expr.Type.IsShared)
            {
                var inner = NewRegister(null, expr.Type.InnerType!);
                Emit(Opcode.UnwrapShared, inner, reg, default, 0, expr.Span, "unwrap shared handle");
                return inner;
            }
            if (expr.Type.IsSlot)
            {
                var inner = NewRegister(null, expr.Type.InnerType!);
                Emit(Opcode.UnwrapSlot, inner, reg, default, 0, expr.Span, "unwrap slot handle");
                return inner;
            }
            if (expr.Type.IsBorrow && expr.Type.InnerType is { } borrowedInner && (borrowedInner.IsShared || borrowedInner.IsSlot))
            {
                var handle = NewRegister(null, borrowedInner);
                Emit(Opcode.LoadRef, handle, reg, default, 0, expr.Span);
                var inner = NewRegister(null, borrowedInner.InnerType!);
                Emit(borrowedInner.IsShared ? Opcode.UnwrapShared : Opcode.UnwrapSlot, inner, handle, default, 0, expr.Span);
                return inner;
            }
            return reg;
        }

        private Register UnwrapBufferHandle(TypedExpression expr)
        {
            var reg = Expression(expr)!.Value;
            if (expr.Type.IsBorrow)
            {
                var handle = NewRegister(null, expr.Type.InnerType!);
                Emit(Opcode.LoadRef, handle, reg, default, 0, expr.Span);
                return handle;
            }
            return reg;
        }

        private Register? LowerBufferOp(TypedBufferOp op)
        {
            switch (op.Kind)
            {
                case BufferOpKind.SlotInit:
                {
                    var bufReg = Value(op.Buffer);
                    TrackTemp(bufReg, op.Buffer.Type);
                    var valReg = Value(op.Value!);
                    ConsumeTemp(bufReg);
                    var zero = NewRegister(null, LumenType.Usize);
                    Emit(Opcode.LoadConst, zero, default, default, 0, op.Span);
                    var dst = NewRegister(null, op.Type);
                    _instructions.Add(new Instruction(Opcode.BufferInitAt, dst, bufReg, zero, 1, op.Span, [valReg], Comment: "init slot"));
                    TrackTemp(dst, op.Type);
                    return dst;
                }
                case BufferOpKind.SlotDeinit:
                {
                    var bufReg = Value(op.Buffer);
                    var zero = NewRegister(null, LumenType.Usize);
                    Emit(Opcode.LoadConst, zero, default, default, 0, op.Span);
                    var dst = NewRegister(null, op.Type);
                    Emit(Opcode.BufferDeinitAt, dst, bufReg, zero, 1, op.Span, "deinit slot");
                    TrackTemp(dst, op.Type);
                    return dst;
                }
                case BufferOpKind.SlotDealloc:
                case BufferOpKind.BufferDealloc:
                {
                    var bufReg = Value(op.Buffer);
                    Emit(Opcode.BufferDealloc, default, bufReg, default, 0, op.Span, "dealloc buffer");
                    return null;
                }
                case BufferOpKind.BufferCapacity:
                {
                    var bufReg = UnwrapBufferHandle(op.Buffer);
                    var dst = NewRegister(null, op.Type);
                    Emit(Opcode.BufferCapacity, dst, bufReg, default, 0, op.Span);
                    return dst;
                }
                case BufferOpKind.BufferInitAt:
                {
                    var bufReg = UnwrapBufferHandle(op.Buffer);
                    var idxReg = Expression(op.Index!)!.Value;
                    var valReg = Value(op.Value!);
                    _instructions.Add(new Instruction(Opcode.BufferInitAt, default, bufReg, idxReg, 0, op.Span, [valReg]));
                    return null;
                }
                case BufferOpKind.BufferTakeAt:
                {
                    var bufReg = UnwrapBufferHandle(op.Buffer);
                    var idxReg = Expression(op.Index!)!.Value;
                    var dst = NewRegister(null, op.Type);
                    Emit(Opcode.BufferTakeAt, dst, bufReg, idxReg, 0, op.Span);
                    TrackTemp(dst, op.Type);
                    return dst;
                }
                case BufferOpKind.BufferDeinitAt:
                {
                    var bufReg = UnwrapBufferHandle(op.Buffer);
                    var idxReg = Expression(op.Index!)!.Value;
                    Emit(Opcode.BufferDeinitAt, default, bufReg, idxReg, 0, op.Span);
                    return null;
                }
                case BufferOpKind.BufferGet:
                case BufferOpKind.BufferGetMut:
                {
                    var bufReg = UnwrapBufferHandle(op.Buffer);
                    var idxReg = Expression(op.Index!)!.Value;
                    var dst = NewRegister(null, op.Type);
                    Emit(Opcode.BufferGet, dst, bufReg, idxReg, 0, op.Span);
                    return dst;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(op), op.Kind, null);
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

                case TypedErrorTag errorTag:
                    if (!_stringIndices.TryGetValue(errorTag.FullName, out var errorIndex))
                    {
                        errorIndex = _strings.Count;
                        _strings.Add(errorTag.FullName);
                        _stringIndices[errorTag.FullName] = errorIndex;
                    }
                    var errorTagReg = NewRegister(null, errorTag.Type);
                    Emit(Opcode.LoadConst, errorTagReg, default, default, errorIndex, errorTag.Span);
                    return errorTagReg;

                case TypedName name:
                    if (_refCells.TryGetValue(name.Name, out var loadedCell))
                    {
                        var loadedScalar = NewRegister(null, name.Type);
                        Emit(Opcode.LoadRef, loadedScalar, loadedCell, default, 0, name.Span);
                        return loadedScalar;
                    }
                    return _scope[name.Name];

                case TypedBorrow borrow:
                    if (borrow.Operand is TypedName borrowedName && _refCells.TryGetValue(borrowedName.Name, out var borrowedCell))
                        return borrowedCell;
                    if (borrow.Operand is TypedField borrowedField && !borrowedField.Type.IsStruct && !borrowedField.Type.IsArray)
                    {
                        var fieldHolder = UnwrapAutoDeref(borrowedField.Target);
                        var fieldRef = NewRegister(null, borrow.Type);
                        Emit(Opcode.NewFieldRef, fieldRef, fieldHolder, default, borrowedField.Index, borrow.Span,
                            borrow.IsMutable ? "mutable borrow of scalar field" : "read-only borrow of scalar field");
                        return fieldRef;
                    }
                    if (borrow.Operand is TypedIndex borrowedIndex && !borrowedIndex.Type.IsStruct && !borrowedIndex.Type.IsArray)
                    {
                        var indexHolder = UnwrapAutoDeref(borrowedIndex.Target);
                        var indexValue = Expression(borrowedIndex.Index)!.Value;
                        var indexRef = NewRegister(null, borrow.Type);
                        Emit(Opcode.NewIndexRef, indexRef, indexHolder, indexValue, 0, borrow.Span,
                            borrow.IsMutable ? "mutable borrow of scalar element" : "read-only borrow of scalar element");
                        return indexRef;
                    }
                    if (borrow.Operand is TypedDeref borrowedDeref)
                        return UnwrapIfShared(borrowedDeref.Operand);
                    return Expression(borrow.Operand)!.Value;

                case TypedDeref deref:
                    var ptr = UnwrapIfShared(deref.Operand);
                    if (deref.Type.IsStruct || deref.Type.IsArray)
                        return ptr;
                    var derefLoaded = NewRegister(null, deref.Type);
                    Emit(Opcode.LoadRef, derefLoaded, ptr, default, 0, deref.Span);
                    return derefLoaded;

                case TypedNewShared newShared:
                    var sharedPayload = Value(newShared.Value);
                    var sharedReg = NewRegister(null, newShared.Type);
                    Emit(Opcode.NewShared, sharedReg, sharedPayload, default, 0, newShared.Span, $"new shared {newShared.Value.Type.Name}");
                    TrackTemp(sharedReg, newShared.Type);
                    return sharedReg;

                case TypedMakeWeak makeWeak:
                    var weakSource = Expression(makeWeak.Source)!.Value;
                    var weakReg = NewRegister(null, makeWeak.Type);
                    Emit(Opcode.MakeWeak, weakReg, weakSource, default, 0, makeWeak.Span, $"make weak {makeWeak.Type.InnerType!.Name}");
                    TrackTemp(weakReg, makeWeak.Type);
                    return weakReg;

                case TypedUpgradeWeak upgrade:
                    var weakToUpgrade = Expression(upgrade.WeakRef)!.Value;
                    var upgradedReg = NewRegister(null, upgrade.Type);
                    Emit(Opcode.UpgradeWeak, upgradedReg, weakToUpgrade, default, 0, upgrade.Span, "upgrade weak -> !shared");
                    TrackTemp(upgradedReg, upgrade.Type);
                    return upgradedReg;

                case TypedAllocSlot allocSlot:
                {
                    var one = NewRegister(null, LumenType.Usize);
                    Emit(Opcode.LoadConst, one, default, default, 1, allocSlot.Span);
                    var dst = NewRegister(null, allocSlot.Type);
                    Emit(Opcode.AllocBuffer, dst, one, default, 1, allocSlot.Span, $"alloc {allocSlot.Type.PayloadType!.InnerType!.Name}");
                    TrackTemp(dst, allocSlot.Type);
                    return dst;
                }

                case TypedAllocBuffer allocBuf:
                {
                    Register capReg;
                    long wrapError;
                    if (allocBuf.Capacity is { } capExpr)
                    {
                        capReg = Expression(capExpr)!.Value;
                        wrapError = 1;
                    }
                    else
                    {
                        capReg = NewRegister(null, LumenType.Usize);
                        Emit(Opcode.LoadConst, capReg, default, default, 0, allocBuf.Span);
                        wrapError = 0;
                    }
                    var dst = NewRegister(null, allocBuf.Type);
                    Emit(Opcode.AllocBuffer, dst, capReg, default, wrapError, allocBuf.Span);
                    TrackTemp(dst, allocBuf.Type);
                    return dst;
                }

                case TypedBufferOp op:
                    return LowerBufferOp(op);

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

                case TypedTestCheck check:
                {
                    var lhs = Expression(check.Left)!.Value;
                    var rhs = check.Right is null ? default : Expression(check.Right)!.Value;
                    var args = new List<Register>();
                    if (check.Tolerance is not null)
                        args.Add(Expression(check.Tolerance)!.Value);
                    var hasMsg = check.Message is not null;
                    if (hasMsg)
                        args.Add(Expression(check.Message!)!.Value);
                    var flags = (int)check.Kind | (check.Fatal ? 16 : 0) | (hasMsg ? 32 : 0);
                    _instructions.Add(new Instruction(
                        Opcode.TestCheck, default, lhs, rhs, flags, check.Span,
                        Args: args.Count > 0 ? args : null));
                    return null;
                }

                case TypedTestErrorCheck errCheck:
                {
                    var target = Expression(errCheck.Target)!.Value;
                    var hasMsg = errCheck.Message is not null;
                    Register[]? args = hasMsg ? [Expression(errCheck.Message!)!.Value] : null;
                    var flags = (int)errCheck.Kind | (errCheck.Fatal ? 16 : 0) | (hasMsg ? 32 : 0);
                    _instructions.Add(new Instruction(
                        Opcode.TestErrorCheck, default, target, default, flags, errCheck.Span,
                        Args: args,
                        CapturedNames: errCheck.ExpectedErrors.Count > 0 ? errCheck.ExpectedErrors : null));
                    return null;
                }

                case TypedCall call:
                {
                    var argNotes = new List<string>();
                    var arguments = new Register[call.Arguments.Count];
                    var trackedArgs = new List<Register>();
                    for (var idx = 0; idx < call.Arguments.Count; idx++)
                    {
                        var a = call.Arguments[idx];
                        var isBorrowedSelf = call.HasSelf && !call.MovesSelf && idx == 0;
                        if (a is TypedBorrow br)
                            argNotes.Add($"arg {idx}: {(br.IsInferred ? "auto-borrow" : "borrow")} as {br.Type.Name}");
                        else if (a.Type.NeedsDrop && !isBorrowedSelf)
                            argNotes.Add($"arg {idx}: move {a.Type.Name}");
                        var argReg = isBorrowedSelf ? UnwrapAutoDeref(a) : Value(a);
                        arguments[idx] = argReg;
                        if (!isBorrowedSelf && a.Type.NeedsDrop)
                        {
                            TrackTemp(argReg, a.Type);
                            trackedArgs.Add(argReg);
                        }
                    }
                    foreach (var tracked in trackedArgs)
                        ConsumeTemp(tracked);
                    var destination = NewRegister(null, call.Type);
                    _instructions.Add(new Instruction(
                        Opcode.Call, destination, default, default, _indexMap[call.FunctionIndex], call.Span, arguments,
                        Comment: argNotes.Count > 0 ? string.Join("; ", argNotes) : null));
                    if (call.Type.Kind == TypeKind.Void)
                        return null;
                    TrackTemp(destination, call.Type);
                    return destination;
                }

                case TypedExternCall extCall:
                {
                    var arguments = new Register[extCall.Arguments.Count];
                    var trackedArgs = new List<Register>();
                    for (var idx = 0; idx < extCall.Arguments.Count; idx++)
                    {
                        var a = extCall.Arguments[idx];
                        var argReg = Value(a);
                        arguments[idx] = argReg;
                        if (a.Type.NeedsDrop)
                        {
                            TrackTemp(argReg, a.Type);
                            trackedArgs.Add(argReg);
                        }
                    }
                    foreach (var tracked in trackedArgs)
                        ConsumeTemp(tracked);
                    var destination = extCall.Type.Kind == TypeKind.Void ? default : NewRegister(null, extCall.Type);
                    _instructions.Add(new Instruction(
                        Opcode.CallExtern, destination, default, default, extCall.ExternIndex, extCall.Span, arguments));
                    if (extCall.Type.Kind == TypeKind.Void)
                        return null;
                    TrackTemp(destination, extCall.Type);
                    return destination;
                }

                case TypedInterfaceConvert convert:
                    var source = Value(convert.Value);
                    var boxed = NewRegister(null, convert.Type);
                    Emit(Opcode.BoxInterface, boxed, source, default, 0, convert.Span);
                    return boxed;

                case TypedInterfaceCall interfaceCall:
                {
                    var receiver = Expression(interfaceCall.Receiver)!.Value;
                    var interfaceArgs = new Register[interfaceCall.Arguments.Count];
                    var trackedArgs = new List<Register>();
                    for (var idx = 0; idx < interfaceCall.Arguments.Count; idx++)
                    {
                        var a = interfaceCall.Arguments[idx];
                        var argReg = Value(a);
                        interfaceArgs[idx] = argReg;
                        if (a.Type.NeedsDrop)
                        {
                            TrackTemp(argReg, a.Type);
                            trackedArgs.Add(argReg);
                        }
                    }
                    foreach (var tracked in trackedArgs)
                        ConsumeTemp(tracked);
                    var interfaceDestination = NewRegister(null, interfaceCall.Type);
                    _instructions.Add(new Instruction(Opcode.CallInterface, interfaceDestination, receiver, default, 0,
                        interfaceCall.Span, interfaceArgs, interfaceCall.Method));
                    if (interfaceCall.Type.Kind == TypeKind.Void)
                        return null;
                    TrackTemp(interfaceDestination, interfaceCall.Type);
                    return interfaceDestination;
                }

                case TypedField field:
                    var holder = UnwrapAutoDeref(field.Target);
                    var loaded = NewRegister(null, field.Type);
                    Emit(Opcode.LoadField, loaded, holder, default, field.Index, field.Span);
                    return loaded;

                case TypedStructLiteral literal:
                    if (literal.Type.NeedsDrop)
                    {
                        var fieldRegs = new Register[literal.Values.Count];
                        for (var index = 0; index < literal.Values.Count; index++)
                        {
                            var fieldVal = Value(literal.Values[index]);
                            fieldRegs[index] = fieldVal;
                            TrackTemp(fieldVal, literal.Values[index].Type);
                        }
                        for (var index = 0; index < fieldRegs.Length; index++)
                        {
                            if (literal.Values[index].Type.NeedsDrop)
                                ConsumeTemp(fieldRegs[index]);
                        }
                        var createdOwning = NewRegister(null, literal.Type);
                        Emit(Opcode.NewStruct, createdOwning, default, default, literal.Values.Count, literal.Span);
                        for (var index = 0; index < fieldRegs.Length; index++)
                            Emit(Opcode.StoreField, default, createdOwning, fieldRegs[index], index, literal.Span);
                        TrackTemp(createdOwning, literal.Type);
                        return createdOwning;
                    }
                    var created = NewRegister(null, literal.Type);
                    Emit(Opcode.NewStruct, created, default, default, literal.Values.Count, literal.Span);
                    for (var index = 0; index < literal.Values.Count; index++)
                        Emit(Opcode.StoreField, default, created, Value(literal.Values[index]), index, literal.Span);
                    return created;

                case TypedArrayLiteral array:
                    if (array.Type.NeedsDrop)
                    {
                        var elemRegs = new Register[array.Elements.Count];
                        for (var elementIndex = 0; elementIndex < array.Elements.Count; elementIndex++)
                        {
                            var elemVal = Value(array.Elements[elementIndex]);
                            elemRegs[elementIndex] = elemVal;
                            TrackTemp(elemVal, array.Elements[elementIndex].Type);
                        }
                        for (var elementIndex = 0; elementIndex < elemRegs.Length; elementIndex++)
                        {
                            if (array.Elements[elementIndex].Type.NeedsDrop)
                                ConsumeTemp(elemRegs[elementIndex]);
                        }
                        var createdOwningArray = NewRegister(null, array.Type);
                        Emit(Opcode.NewArray, createdOwningArray, default, default, array.Elements.Count, array.Span);
                        for (var elementIndex = 0; elementIndex < elemRegs.Length; elementIndex++)
                        {
                            var idxReg = NewRegister(null, LumenType.Usize);
                            Emit(Opcode.LoadConst, idxReg, default, default, elementIndex, array.Span);
                            Emit(Opcode.StoreIndex, elemRegs[elementIndex], createdOwningArray, idxReg, 0, array.Span);
                        }
                        TrackTemp(createdOwningArray, array.Type);
                        return createdOwningArray;
                    }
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
                    var arrayReg = UnwrapAutoDeref(index.Target);
                    var indexReg = Expression(index.Index)!.Value;
                    var element = NewRegister(null, index.Type);
                    Emit(Opcode.LoadIndex, element, arrayReg, indexReg, 0, index.Span);
                    return element;

                case TypedErrorValue errorValue:
                    var messageReg = Expression(errorValue.Message)!.Value;
                    var errReg = NewRegister(null, errorValue.Type);
                    Emit(Opcode.MakeErr, errReg, messageReg, default, 0, errorValue.Span);
                    TrackTemp(errReg, errorValue.Type);
                    return errReg;

                case TypedWrapOk wrapOk:
                    var okReg = NewRegister(null, wrapOk.Type);
                    if (wrapOk.Value is null)
                        Emit(Opcode.MakeOk, okReg, default, default, 0, wrapOk.Span);
                    else
                        Emit(Opcode.MakeOk, okReg, Value(wrapOk.Value), default, 1, wrapOk.Span);
                    TrackTemp(okReg, wrapOk.Type);
                    return okReg;

                case TypedTry tryExpr:
                {
                    var eu = tryExpr.Operand.Type.NeedsDrop ? Value(tryExpr.Operand) : Expression(tryExpr.Operand)!.Value;
                    var isErr = NewRegister(null, LumenType.Bool);
                    Emit(Opcode.IsError, isErr, eu, default, 0, tryExpr.Span);
                    var okJump = _instructions.Count;
                    Emit(Opcode.JumpIfFalse, default, isErr, default, 0, tryExpr.Span);
                    var msg = NewRegister(null, LumenType.String);
                    Emit(Opcode.UnwrapErr, msg, eu, default, 0, tryExpr.Span);
                    if (tryExpr.Operand.Type.NeedsDrop)
                        Emit(Opcode.Drop, default, eu, default, 0, tryExpr.Span, "drop error union wrapper");
                    var propagated = NewRegister(null, tryExpr.ReturnUnionType);
                    Emit(Opcode.MakeErr, propagated, msg, default, 0, tryExpr.Span);
                    EmitDropAllTempsWithoutClearing(tryExpr.Span);
                    EmitDropToDepth(0, tryExpr.Span, "try error propagation");
                    Emit(Opcode.Ret, default, propagated, default, 0, tryExpr.Span);
                    Patch(okJump, _instructions.Count);
                    if (tryExpr.Type.Kind == TypeKind.Void)
                        return null;
                    var unwrapped = NewRegister(null, tryExpr.Type);
                    Emit(Opcode.UnwrapOk, unwrapped, eu, default, 0, tryExpr.Span,
                        tryExpr.Type.NeedsDrop ? "move ok payload from error union" : null);
                    if (tryExpr.Operand.Type.NeedsDrop)
                        Emit(Opcode.Drop, default, eu, default, 0, tryExpr.Span, "drop error union wrapper");
                    TrackTemp(unwrapped, tryExpr.Type);
                    return unwrapped;
                }

                case TypedCatch catchExpr:
                {
                    var eu = catchExpr.Target.Type.NeedsDrop ? Value(catchExpr.Target) : Expression(catchExpr.Target)!.Value;
                    var dst = NewRegister(null, catchExpr.Type);
                    var isErr = NewRegister(null, LumenType.Bool);
                    Emit(Opcode.IsError, isErr, eu, default, 0, catchExpr.Span);
                    var okJump = _instructions.Count;
                    Emit(Opcode.JumpIfFalse, default, isErr, default, 0, catchExpr.Span);
                    if (catchExpr.Target.Type.NeedsDrop)
                        Emit(Opcode.Drop, default, eu, default, 0, catchExpr.Span, "drop error union wrapper");
                    PushTempScope();
                    Emit(Opcode.Copy, dst, Value(catchExpr.Fallback), default, 0, catchExpr.Span);
                    PopTempScope(catchExpr.Span);
                    var endJump = _instructions.Count;
                    Emit(Opcode.Jump, default, default, default, 0, catchExpr.Span);
                    Patch(okJump, _instructions.Count);
                    var unwrapped = NewRegister(null, catchExpr.Type);
                    Emit(Opcode.UnwrapOk, unwrapped, eu, default, 0, catchExpr.Span,
                        catchExpr.Type.NeedsDrop ? "move ok payload from error union" : null);
                    if (catchExpr.Target.Type.NeedsDrop)
                        Emit(Opcode.Drop, default, eu, default, 0, catchExpr.Span, "drop error union wrapper");
                    Emit(Opcode.Copy, dst, unwrapped, default, 0, catchExpr.Span);
                    Patch(endJump, _instructions.Count);
                    TrackTemp(dst, catchExpr.Type);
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

        public void Emit(Opcode opcode, Register dst, Register a, Register b, long constant, TextSpan span, string? comment = null) =>
            _instructions.Add(new Instruction(opcode, dst, a, b, constant, span, Comment: comment));
    }
}
