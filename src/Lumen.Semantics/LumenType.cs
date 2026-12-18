namespace Lumen.Semantics;

public enum TypeKind
{
    Void,
    Int,
    Float,

    /// <summary>Integer literal (or arithmetic on literals) whose type is not decided yet.</summary>
    UntypedInt,

    /// <summary>Float literal (or arithmetic on literals) whose type is not decided yet.</summary>
    UntypedFloat,

    /// <summary>Result of an expression that already produced a diagnostic; suppresses cascading errors.</summary>
    Error,
}

public sealed record LumenType(string Name, TypeKind Kind, int Bits = 0, bool Signed = false)
{
    public static readonly LumenType I8 = new("i8", TypeKind.Int, 8, true);
    public static readonly LumenType I16 = new("i16", TypeKind.Int, 16, true);
    public static readonly LumenType I32 = new("i32", TypeKind.Int, 32, true);
    public static readonly LumenType I64 = new("i64", TypeKind.Int, 64, true);
    public static readonly LumenType U8 = new("u8", TypeKind.Int, 8);
    public static readonly LumenType U16 = new("u16", TypeKind.Int, 16);
    public static readonly LumenType U32 = new("u32", TypeKind.Int, 32);
    public static readonly LumenType U64 = new("u64", TypeKind.Int, 64);
    public static readonly LumenType F32 = new("f32", TypeKind.Float, 32, true);
    public static readonly LumenType F64 = new("f64", TypeKind.Float, 64, true);
    public static readonly LumenType Void = new("void", TypeKind.Void);
    public static readonly LumenType UntypedInt = new("integer literal", TypeKind.UntypedInt);
    public static readonly LumenType UntypedFloat = new("float literal", TypeKind.UntypedFloat);
    public static readonly LumenType Error = new("<error>", TypeKind.Error);

    private static readonly LumenType[] Named = [I8, I16, I32, I64, U8, U16, U32, U64, F32, F64];

    public bool IsInteger => Kind == TypeKind.Int;
    public bool IsFloat => Kind == TypeKind.Float;
    public bool IsUntyped => Kind is TypeKind.UntypedInt or TypeKind.UntypedFloat;

    public Int128 MinValue => Signed ? -(Int128.One << (Bits - 1)) : Int128.Zero;
    public Int128 MaxValue => Signed ? (Int128.One << (Bits - 1)) - 1 : (Int128.One << Bits) - 1;

    public static LumenType? TryParse(string name) => Named.FirstOrDefault(t => t.Name == name);

    public override string ToString() => Name;
}
