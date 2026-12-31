using System.Globalization;
using Lumen.Parser;

namespace Lumen.Semantics;

public abstract record ComptimeValue(LumenType Type)
{
    public sealed record TypeValue(LumenType Value) : ComptimeValue(LumenType.MetaType);
    public sealed record IntValue(Int128 Value, LumenType IntType) : ComptimeValue(IntType)
    {
        public override string FormatDisplay() => Value.ToString(CultureInfo.InvariantCulture);
    }
    public sealed record FloatValue(double Value, LumenType FloatType) : ComptimeValue(FloatType)
    {
        public override string FormatDisplay() => Value.ToString("R", CultureInfo.InvariantCulture);
    }
    public sealed record BoolValue(bool Value) : ComptimeValue(LumenType.Bool);
    public sealed record StringValue(string Value) : ComptimeValue(LumenType.String);
    public sealed record StructValue(LumenType StructType, IReadOnlyList<ComptimeValue> Fields) : ComptimeValue(StructType)
    {
        public override string FormatDisplay() => $"{StructType.Name}{{{string.Join(", ", Fields.Select(f => f.FormatDisplay()))}}}";
    }
    public sealed record ArrayValue(LumenType ArrayType, IReadOnlyList<ComptimeValue> Elements) : ComptimeValue(ArrayType)
    {
        public override string FormatDisplay() => $"[{string.Join(", ", Elements.Select(e => e.FormatDisplay()))}]";
    }
    public sealed record ErrorUnionValue(bool IsError, ComptimeValue? Payload, string? ErrorMessage, LumenType UnionType)
        : ComptimeValue(UnionType)
    {
        public override string FormatDisplay() => IsError ? ErrorMessage! : Payload is null ? "ok" : Payload.FormatDisplay();
    }

    public string FormatKey() => this switch
    {
        TypeValue t => t.Value.Name,
        IntValue i => $"{i.IntType.Name}:{i.Value.ToString(CultureInfo.InvariantCulture)}",
        FloatValue f => $"{f.FloatType.Name}:{f.Value.ToString("R", CultureInfo.InvariantCulture)}",
        BoolValue b => b.Value ? "true" : "false",
        StringValue s => $"\"{s.Value}\"",
        StructValue st => $"{st.StructType.Name}{{{string.Join(", ", st.Fields.Select(f => f.FormatKey()))}}}",
        ArrayValue a => $"[{string.Join(", ", a.Elements.Select(e => e.FormatKey()))}]",
        ErrorUnionValue eu => eu.IsError ? eu.ErrorMessage! : eu.Payload is null ? "ok" : eu.Payload.FormatKey(),
        _ => throw new ArgumentOutOfRangeException(),
    };

    public virtual string FormatDisplay() => FormatKey();

    public TypedExpression ToTypedExpression(TextSpan span) => this switch
    {
        IntValue i => new TypedInt(i.Value, i.IntType, span),
        FloatValue f => new TypedFloat(f.Value, f.FloatType, span),
        BoolValue b => new TypedBool(b.Value, span),
        StringValue s => new TypedString(s.Value, span),
        StructValue st => new TypedStructLiteral(st.Fields.Select(f => f.ToTypedExpression(span)).ToArray(), st.StructType, span),
        ArrayValue a => new TypedArrayLiteral(a.Elements.Select(e => e.ToTypedExpression(span)).ToArray(), a.ArrayType, span),
        ErrorUnionValue eu => eu.IsError
            ? new TypedErrorValue(new TypedString(eu.ErrorMessage!, span), eu.UnionType, span)
            : new TypedWrapOk(eu.Payload?.ToTypedExpression(span), eu.UnionType, span),
        _ => throw new InvalidOperationException($"Cannot materialize comptime value of type '{Type}' as a runtime expression."),
    };
}

public sealed record ComptimeExecutionResult(ComptimeValue? Value, IReadOnlyList<Diagnostic> Diagnostics)
{
    public bool Succeeded => Value is not null && Diagnostics.Count == 0;
}

public interface IComptimeHost
{
    /// <summary>Creates a nominal struct or interface type from the registered type expression and captured comptime locals.</summary>
    LumenType? CreateType(
        int typeExprId,
        IReadOnlyList<string> capturedNames,
        IReadOnlyList<ComptimeValue> capturedValues,
        TextSpan span);

    /// <summary>Enters a canonical comptime call scope so generated types receive readable, cached names.</summary>
    void EnterCall(string name, IReadOnlyList<ComptimeValue> arguments, out ComptimeValue? cached);

    void ExitCall();

    void CacheResult(string name, IReadOnlyList<ComptimeValue> arguments, ComptimeValue value);
}

public interface IComptimeExecutor
{
    ComptimeExecutionResult Execute(
        TypedProgram program,
        int entryFunctionIndex,
        IReadOnlyList<ComptimeValue> arguments,
        LumenType returnType,
        IComptimeHost host,
        TextSpan callSpan);
}
