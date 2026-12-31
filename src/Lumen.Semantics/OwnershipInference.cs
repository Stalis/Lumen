using System.Text;
using Lumen.Parser.Syntax;

namespace Lumen.Semantics;

public enum OwnershipMode
{
    Borrow = 0,
    BorrowMut = 1,
    Owned = 2,
}

public sealed record OwnershipDecision(
    string FunctionName,
    string ParameterName,
    LumenType OriginalType,
    LumenType EffectiveType,
    OwnershipMode Mode,
    bool IsExplicit,
    string Reason);

public static class OwnershipPrinter
{
    public static string Print(IReadOnlyList<OwnershipDecision> decisions)
    {
        if (decisions.Count == 0)
            return "No owning parameter decisions.\n";

        var sb = new StringBuilder();
        foreach (var d in decisions)
        {
            sb.Append(d.FunctionName)
              .Append('(')
              .Append(d.ParameterName)
              .Append(": ")
              .Append(d.OriginalType.Name)
              .Append(") -> ")
              .Append(d.EffectiveType.Name)
              .Append(" [")
              .Append(FormatLabel(d))
              .Append("]\n");
        }
        return sb.ToString();
    }

    public static string FormatLabel(OwnershipDecision d) =>
        d.IsExplicit
            ? $"explicit: {d.Reason}"
            : d.OriginalType.IsRc
                ? d.Reason
                : $"inferred: {d.Reason}";
}

/// <summary>
/// Infers ownership modes for unannotated owning (<see cref="LumenType.NeedsDrop"/>) function parameters
/// over the monotone lattice Borrow &lt; BorrowMut &lt; Owned.
/// </summary>
internal static class OwnershipInference
{
    internal sealed record ParamCandidate(
        string FunctionName,
        FunctionDeclaration Declaration,
        IReadOnlyList<LumenType> DeclaredParameterTypes,
        Dictionary<string, int> NameToSignatureIndex,
        IReadOnlyDictionary<string, StructInfo> Structs);

    public static (OwnershipMode[][] Modes, bool[][] IsInferred, List<OwnershipDecision> Decisions) Infer(
        IReadOnlyList<ParamCandidate> candidates,
        IReadOnlyDictionary<int, OwnershipMode[]>? knownModes = null,
        int candidateIndexOffset = 0)
    {
        var count = candidates.Count;
        var modes = new OwnershipMode[count][];
        var isInferred = new bool[count][];
        var isExplicit = new bool[count][];
        var reasons = new string[count][];

        for (var i = 0; i < count; i++)
        {
            var c = candidates[i];
            var pCount = c.DeclaredParameterTypes.Count;
            modes[i] = new OwnershipMode[pCount];
            isInferred[i] = new bool[pCount];
            isExplicit[i] = new bool[pCount];
            reasons[i] = new string[pCount];

            for (var p = 0; p < pCount; p++)
            {
                var paramDecl = c.Declaration.Parameters[p];
                var paramType = c.DeclaredParameterTypes[p];
                if (paramType.IsBorrow)
                {
                    modes[i][p] = paramType.IsMutable ? OwnershipMode.BorrowMut : OwnershipMode.Borrow;
                    isExplicit[i][p] = true;
                    reasons[i][p] = paramType.IsMutable ? "&mut annotation" : "& annotation";
                }
                else if (paramDecl.IsMove && paramType.NeedsDrop)
                {
                    modes[i][p] = OwnershipMode.Owned;
                    isExplicit[i][p] = true;
                    reasons[i][p] = "move annotation";
                }
                else if (paramType.NeedsDrop && !paramType.IsRc)
                {
                    modes[i][p] = OwnershipMode.Borrow;
                    isInferred[i][p] = true;
                    reasons[i][p] = "read-only: never mutated or moved";
                }
                else
                {
                    modes[i][p] = OwnershipMode.Owned;
                    reasons[i][p] = paramType.IsRc ? "reference-counted handle" : "value copy (POD)";
                }
            }
        }

        // Fixed-point iteration across call graphs (guaranteed to terminate: lattice height is 2).
        bool changed;
        do
        {
            changed = false;
            for (var i = 0; i < count; i++)
            {
                var c = candidates[i];
                var paramIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
                var paramTypesByName = new Dictionary<string, LumenType>(StringComparer.Ordinal);
                for (var p = 0; p < c.DeclaredParameterTypes.Count; p++)
                {
                    if (!isInferred[i][p]) continue;
                    var pName = c.Declaration.Parameters[p].Name;
                    paramIndexByName[pName] = p;
                    paramTypesByName[pName] = c.DeclaredParameterTypes[p];
                }
                if (paramIndexByName.Count == 0)
                    continue;

                void Escalate(string name, OwnershipMode needed, string reason)
                {
                    if (!paramIndexByName.TryGetValue(name, out var pIdx))
                        return;
                    if (needed > modes[i][pIdx])
                    {
                        modes[i][pIdx] = needed;
                        reasons[i][pIdx] = reason;
                        changed = true;
                    }
                }

                void ScanStatements(IReadOnlyList<Statement> stmts)
                {
                    foreach (var stmt in stmts)
                        ScanStatement(stmt);
                }

                void ScanStatement(Statement stmt)
                {
                    switch (stmt)
                    {
                        case LetStatement let:
                            ScanExpr(let.Initializer, consume: true);
                            break;
                        case AssignStatement assign:
                            if (assign.Target is NameExpression lhsName)
                                ScanExpr(assign.Value, consume: true);
                            else
                            {
                                if (RootName(assign.Target) is { } mutatedRoot)
                                    Escalate(mutatedRoot, OwnershipMode.BorrowMut, "mutated via assignment");
                                ScanExpr(assign.Target, consume: false);
                                ScanExpr(assign.Value, consume: true);
                            }
                            break;
                        case ReturnStatement ret:
                            if (ret.Value is not null)
                                ScanExpr(ret.Value, consume: true);
                            break;
                        case IfStatement ifs:
                            ScanExpr(ifs.Condition, consume: false);
                            ScanStatements(ifs.ThenBody);
                            if (ifs.ElseBody is not null)
                                ScanStatements(ifs.ElseBody);
                            break;
                        case LoopStatement lp:
                            if (lp.Init is not null) ScanStatement(lp.Init);
                            if (lp.Condition is not null) ScanExpr(lp.Condition, consume: false);
                            if (lp.Step is not null) ScanStatement(lp.Step);
                            ScanStatements(lp.Body);
                            break;
                        case CatchStatement cs:
                            ScanExpr(cs.Target, consume: false);
                            ScanStatements(cs.Body);
                            break;
                        case ExpressionStatement es:
                            ScanExpr(es.Expression, consume: false);
                            break;
                    }
                }

                void ScanCallArgs(int? calleeIdx, IReadOnlyList<Expression> args)
                {
                    OwnershipMode[]? calleeModes = null;
                    if (calleeIdx is { } ci && ci >= 0)
                    {
                        var localIdx = ci - candidateIndexOffset;
                        if (localIdx >= 0 && localIdx < modes.Length)
                            calleeModes = modes[localIdx];
                        else if (knownModes is not null && knownModes.TryGetValue(ci, out var extModes))
                            calleeModes = extModes;
                    }
                    for (var a = 0; a < args.Count; a++)
                    {
                        var argMode = calleeModes is not null && a < calleeModes.Length
                            ? calleeModes[a]
                            : OwnershipMode.Owned;
                        if (args[a] is NameExpression argName && paramIndexByName.ContainsKey(argName.Name))
                        {
                            if (argMode == OwnershipMode.Owned)
                                Escalate(argName.Name, OwnershipMode.Owned, "passed to consuming parameter");
                            else if (argMode == OwnershipMode.BorrowMut)
                                Escalate(argName.Name, OwnershipMode.BorrowMut, "passed to mutable borrow parameter");
                        }
                        else
                        {
                            ScanExpr(args[a], consume: argMode == OwnershipMode.Owned);
                        }
                    }
                }

                void ScanExpr(Expression expr, bool consume)
                {
                    switch (expr)
                    {
                        case NameExpression n:
                            if (consume)
                                Escalate(n.Name, OwnershipMode.Owned, "moved, returned, or stored");
                            break;
                        case BorrowExpression b:
                            if (RootName(b.Operand) is { } borrowRoot && b.IsMutable)
                                Escalate(borrowRoot, OwnershipMode.BorrowMut, "borrowed mutably");
                            ScanExpr(b.Operand, consume: false);
                            break;
                        case DerefExpression d:
                            ScanExpr(d.Operand, consume: false);
                            break;
                        case SharedExpression sh:
                            ScanExpr(sh.Operand, consume: true);
                            break;
                        case WeakExpression wk:
                            ScanExpr(wk.Operand, consume: false);
                            break;
                        case UnaryExpression u:
                            ScanExpr(u.Operand, consume: false);
                            break;
                        case BinaryExpression bin:
                            ScanExpr(bin.Left, consume: false);
                            ScanExpr(bin.Right, consume: false);
                            break;
                        case TryExpression t:
                            if (t.Operand is NameExpression tryName && paramTypesByName.TryGetValue(tryName.Name, out var tryType) && tryType.IsErrorUnion)
                                Escalate(tryName.Name, OwnershipMode.Owned, "consumed by 'try'");
                            else
                                ScanExpr(t.Operand, consume: consume);
                            break;
                        case CatchExpression ce:
                            if (ce.Target is NameExpression catchName && paramTypesByName.TryGetValue(catchName.Name, out var catchType) && catchType.IsErrorUnion)
                                Escalate(catchName.Name, OwnershipMode.Owned, "consumed by 'catch'");
                            else
                                ScanExpr(ce.Target, consume: false);
                            ScanExpr(ce.Fallback, consume: consume);
                            break;
                        case CallExpression call:
                            if (call.Callee is "print" or "sqrt" or "alloc" or "allocBuffer" or "emptyBuffer")
                            {
                                foreach (var a in call.Arguments)
                                    ScanExpr(a, consume: false);
                            }
                            else
                            {
                                int? calleeIdx = c.NameToSignatureIndex.TryGetValue(call.Callee, out var found) ? found : null;
                                ScanCallArgs(calleeIdx, call.Arguments);
                            }
                            break;
                        case MemberExpression m:
                            ScanExpr(m.Target, consume: false);
                            break;
                        case MethodCallExpression mc:
                            int? methodCallee = null;
                            if (mc.Target is NameExpression staticTarget
                                && !paramIndexByName.ContainsKey(staticTarget.Name)
                                && c.Structs.TryGetValue(staticTarget.Name, out var staticStruct)
                                && staticStruct.Methods.TryGetValue(mc.Method, out var staticMethod))
                            {
                                methodCallee = staticMethod.FunctionIndex;
                            }
                            else
                            {
                                if (RootName(mc.Target) is { } receiverRoot && paramTypesByName.TryGetValue(receiverRoot, out var rType))
                                {
                                    var targetType = TargetStructType(mc.Target, rType);
                                    if (targetType is { IsMemoryHandle: true })
                                    {
                                        if (mc.Method is "init" or "deinit" or "dealloc")
                                            Escalate(receiverRoot, OwnershipMode.Owned, $"consumed via '{mc.Method}'");
                                        else if (mc.Method is "initAt" or "takeAt" or "deinitAt" or "getMut")
                                            Escalate(receiverRoot, OwnershipMode.BorrowMut, $"mutated via '{mc.Method}'");
                                        else if (targetType.IsSlot && targetType.InnerType?.Struct is { } slotStruct
                                            && slotStruct.Methods.TryGetValue(mc.Method, out var slotMethod))
                                        {
                                            if (slotMethod.MovesSelf)
                                                Escalate(receiverRoot, OwnershipMode.Owned, $"consumed via 'move self' method '{mc.Method}'");
                                            else if (!slotMethod.IsConst)
                                                Escalate(receiverRoot, OwnershipMode.BorrowMut, $"mutated via non-const method '{mc.Method}'");
                                            methodCallee = slotMethod.FunctionIndex;
                                        }
                                        else if (mc.Method is not ("capacity" or "get"))
                                        {
                                            Escalate(receiverRoot, OwnershipMode.BorrowMut, $"mutated via method '{mc.Method}'");
                                        }
                                    }
                                    else if (targetType?.Struct is { } sInfo && sInfo.Methods.TryGetValue(mc.Method, out var method))
                                    {
                                        if (method.MovesSelf)
                                            Escalate(receiverRoot, OwnershipMode.Owned, $"consumed via 'move self' method '{mc.Method}'");
                                        else if (!method.IsConst)
                                            Escalate(receiverRoot, OwnershipMode.BorrowMut, $"mutated via non-const method '{mc.Method}'");
                                        methodCallee = method.FunctionIndex;
                                    }
                                    else
                                    {
                                        Escalate(receiverRoot, OwnershipMode.BorrowMut, $"mutated via method '{mc.Method}'");
                                    }
                                }
                                ScanExpr(mc.Target, consume: false);
                            }
                            if (mc.Method is "init" or "initAt")
                            {
                                foreach (var arg in mc.Arguments)
                                    ScanExpr(arg, consume: true);
                            }
                            else
                            {
                                ScanCallArgs(methodCallee, mc.Arguments);
                            }
                            break;
                        case StructLiteral sl:
                            foreach (var v in sl.Values)
                                ScanExpr(v, consume: true);
                            break;
                        case ArrayLiteral al:
                            foreach (var e in al.Elements)
                                ScanExpr(e, consume: true);
                            break;
                        case IndexExpression ix:
                            ScanExpr(ix.Target, consume: false);
                            ScanExpr(ix.Index, consume: false);
                            break;
                    }
                }

                if (c.Declaration.Initializers is { Count: > 0 } inits)
                    foreach (var init in inits)
                        ScanExpr(init.Value, consume: true);
                if (c.Declaration.ExpressionBody is { } exprBody)
                    ScanExpr(exprBody, consume: true);
                ScanStatements(c.Declaration.Body);
            }
        }
        while (changed);

        var decisions = new List<OwnershipDecision>();
        for (var i = 0; i < count; i++)
        {
            var c = candidates[i];
            for (var p = 0; p < c.DeclaredParameterTypes.Count; p++)
            {
                var orig = c.DeclaredParameterTypes[p];
                if (!orig.NeedsDrop && !orig.IsBorrow)
                    continue;
                var effective = isInferred[i][p] && modes[i][p] != OwnershipMode.Owned
                    ? LumenType.Borrow(orig, modes[i][p] == OwnershipMode.BorrowMut)
                    : orig;
                decisions.Add(new OwnershipDecision(
                    c.FunctionName,
                    c.Declaration.Parameters[p].Name,
                    orig,
                    effective,
                    modes[i][p],
                    isExplicit[i][p],
                    reasons[i][p]));
            }
        }

        return (modes, isInferred, decisions);
    }

    private static string? RootName(Expression expr) => expr switch
    {
        NameExpression n => n.Name,
        MemberExpression m => RootName(m.Target),
        IndexExpression i => RootName(i.Target),
        DerefExpression d => RootName(d.Operand),
        BorrowExpression b => RootName(b.Operand),
        _ => null,
    };

    private static LumenType? TargetStructType(Expression expr, LumenType rootType)
    {
        if (expr is NameExpression)
            return rootType;
        if (expr is DerefExpression d)
            return TargetStructType(d.Operand, rootType);
        if (expr is MemberExpression m)
        {
            var parent = TargetStructType(m.Target, rootType);
            var idx = parent?.Struct?.FieldIndex(m.Member) ?? -1;
            return idx >= 0 ? parent!.Struct!.Fields[idx].Type : null;
        }
        if (expr is IndexExpression ix)
            return TargetStructType(ix.Target, rootType)?.ElementType;
        return null;
    }
}

/// <summary>
/// Computes conservative variable liveness over statement lists for non-lexical lifetimes (NLL).
/// A borrow variable is kept active only while it may still be used later in control flow.
/// </summary>
internal static class NllLiveness
{
    public static HashSet<string>[] ComputeLiveAfterAll(
        IReadOnlyList<Statement> statements,
        IReadOnlySet<string>? liveAfterBlock)
    {
        var result = new HashSet<string>[statements.Count];
        if (statements.Count == 0)
            return result;
        var live = liveAfterBlock is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(liveAfterBlock, StringComparer.Ordinal);
        for (var i = statements.Count - 1; i >= 0; i--)
        {
            result[i] = new HashSet<string>(live, StringComparer.Ordinal);
            UpdateForStatement(statements[i], live);
        }
        return result;
    }

    public static HashSet<string> CollectStatementVars(Statement? statement)
    {
        var vars = new HashSet<string>(StringComparer.Ordinal);
        if (statement is not null)
            CollectStatement(statement, vars);
        return vars;
    }

    public static HashSet<string> CollectExpressionVars(Expression? expression)
    {
        var vars = new HashSet<string>(StringComparer.Ordinal);
        if (expression is not null)
            CollectExpr(expression, vars);
        return vars;
    }

    public static HashSet<string> CollectBlockVars(IReadOnlyList<Statement> statements)
    {
        var vars = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stmt in statements)
            CollectStatement(stmt, vars);
        return vars;
    }

    private static void UpdateForStatement(Statement stmt, HashSet<string> live)
    {
        switch (stmt)
        {
            case LetStatement let:
                live.Remove(let.Name);
                CollectExpr(let.Initializer, live);
                break;
            case AssignStatement assign:
                if (assign.Target is NameExpression lhs && assign.Operator is null)
                    live.Remove(lhs.Name);
                else
                    CollectExpr(assign.Target, live);
                CollectExpr(assign.Value, live);
                break;
            case IfStatement ifs:
                var thenLive = new HashSet<string>(live, StringComparer.Ordinal);
                for (var i = ifs.ThenBody.Count - 1; i >= 0; i--)
                    UpdateForStatement(ifs.ThenBody[i], thenLive);
                var elseLive = new HashSet<string>(live, StringComparer.Ordinal);
                if (ifs.ElseBody is not null)
                {
                    for (var i = ifs.ElseBody.Count - 1; i >= 0; i--)
                        UpdateForStatement(ifs.ElseBody[i], elseLive);
                }
                live.Clear();
                live.UnionWith(thenLive);
                live.UnionWith(elseLive);
                CollectExpr(ifs.Condition, live);
                break;
            case LoopStatement lp:
                // Conservative: any variable used anywhere in the loop may be read on a subsequent iteration.
                if (lp.Condition is not null) CollectExpr(lp.Condition, live);
                if (lp.Step is not null) CollectStatement(lp.Step, live);
                foreach (var bodyStmt in lp.Body)
                    CollectStatement(bodyStmt, live);
                if (lp.Init is not null)
                    UpdateForStatement(lp.Init, live);
                break;
            case CatchStatement cs:
                CollectExpr(cs.Target, live);
                foreach (var bodyStmt in cs.Body)
                    CollectStatement(bodyStmt, live);
                break;
            case ReturnStatement ret:
                // Early return exits the block; anything read by the return value is live here.
                live.Clear();
                if (ret.Value is not null)
                    CollectExpr(ret.Value, live);
                break;
            case ExpressionStatement es:
                CollectExpr(es.Expression, live);
                break;
        }
    }

    private static void CollectStatement(Statement stmt, HashSet<string> vars)
    {
        switch (stmt)
        {
            case LetStatement let:
                CollectExpr(let.Initializer, vars);
                break;
            case AssignStatement assign:
                if (assign.Target is not NameExpression || assign.Operator is not null)
                    CollectExpr(assign.Target, vars);
                CollectExpr(assign.Value, vars);
                break;
            case ReturnStatement ret:
                if (ret.Value is not null) CollectExpr(ret.Value, vars);
                break;
            case IfStatement ifs:
                CollectExpr(ifs.Condition, vars);
                foreach (var s in ifs.ThenBody) CollectStatement(s, vars);
                if (ifs.ElseBody is not null)
                    foreach (var s in ifs.ElseBody) CollectStatement(s, vars);
                break;
            case LoopStatement lp:
                if (lp.Init is not null) CollectStatement(lp.Init, vars);
                if (lp.Condition is not null) CollectExpr(lp.Condition, vars);
                if (lp.Step is not null) CollectStatement(lp.Step, vars);
                foreach (var s in lp.Body) CollectStatement(s, vars);
                break;
            case CatchStatement cs:
                CollectExpr(cs.Target, vars);
                foreach (var s in cs.Body) CollectStatement(s, vars);
                break;
            case ExpressionStatement es:
                CollectExpr(es.Expression, vars);
                break;
        }
    }

    private static void CollectExpr(Expression expr, HashSet<string> vars)
    {
        switch (expr)
        {
            case NameExpression n:
                vars.Add(n.Name);
                break;
            case BorrowExpression b:
                CollectExpr(b.Operand, vars);
                break;
            case DerefExpression d:
                CollectExpr(d.Operand, vars);
                break;
            case SharedExpression sh:
                CollectExpr(sh.Operand, vars);
                break;
            case WeakExpression wk:
                CollectExpr(wk.Operand, vars);
                break;
            case UnaryExpression u:
                CollectExpr(u.Operand, vars);
                break;
            case BinaryExpression bin:
                CollectExpr(bin.Left, vars);
                CollectExpr(bin.Right, vars);
                break;
            case TryExpression t:
                CollectExpr(t.Operand, vars);
                break;
            case CatchExpression ce:
                CollectExpr(ce.Target, vars);
                CollectExpr(ce.Fallback, vars);
                break;
            case CallExpression call:
                foreach (var a in call.Arguments) CollectExpr(a, vars);
                break;
            case MemberExpression m:
                CollectExpr(m.Target, vars);
                break;
            case MethodCallExpression mc:
                CollectExpr(mc.Target, vars);
                foreach (var a in mc.Arguments) CollectExpr(a, vars);
                break;
            case StructLiteral sl:
                foreach (var v in sl.Values) CollectExpr(v, vars);
                break;
            case ArrayLiteral al:
                foreach (var e in al.Elements) CollectExpr(e, vars);
                break;
            case IndexExpression ix:
                CollectExpr(ix.Target, vars);
                CollectExpr(ix.Index, vars);
                break;
        }
    }
}
