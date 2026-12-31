namespace Lumen.Semantics;

public enum TypeKind
{
    Void,
    Struct,
    Interface,
    ErrorSet,
    Array,
    ErrorUnion,
    Borrow,
    Shared,
    Weak,
    UninitSlot,
    Slot,
    RawBuffer,
    Extern,
    MetaType,
    Bool,
    String,
    Int,
    Float,

    /// <summary>Integer literal (or arithmetic on literals) whose type is not decided yet.</summary>
    UntypedInt,

    /// <summary>Float literal (or arithmetic on literals) whose type is not decided yet.</summary>
    UntypedFloat,

    /// <summary>Array literal whose element type or length is not finalized yet.</summary>
    UntypedArray,

    /// <summary>Result of an error tag (<c>FileError.NotFound</c> or <c>error.NotFound</c>) before coercion to an error union.</summary>
    ErrorValue,

    /// <summary>Result of an expression that already produced a diagnostic; suppresses cascading errors.</summary>
    Error,
}

public sealed record StructField(string Name, LumenType Type);

/// <summary>FunctionIndex is the position in <see cref="TypedProgram.Functions"/>.</summary>
public sealed record StructMethod(string Name, bool IsStatic, int FunctionIndex, bool IsPublic = false, bool IsConst = false, bool MovesSelf = false);

/// <summary>Declared shape of a struct. A class so that struct types are nominal (identity by declaration).</summary>
public sealed class StructInfo
{
    public StructInfo(string name)
    {
        Name = name;
        Type = new LumenType(name, TypeKind.Struct) { Struct = this };
    }

    public string Name { get; }
    public LumenType Type { get; }
    public List<StructField> Fields { get; } = [];
    public Dictionary<string, StructMethod> Methods { get; } = new(StringComparer.Ordinal);

    public int FieldIndex(string name) => Fields.FindIndex(f => f.Name == name);
}

public sealed record InterfaceMethod(string Name, IReadOnlyList<LumenType> ParameterTypes, LumenType ReturnType, bool IsConst);

public sealed class InterfaceInfo
{
    public InterfaceInfo(string name)
    {
        Name = name;
        Type = new LumenType(name, TypeKind.Interface) { Interface = this };
    }

    public string Name { get; }
    public LumenType Type { get; }
    public Dictionary<string, InterfaceMethod> Methods { get; } = new(StringComparer.Ordinal);
}

public sealed class ErrorSetInfo
{
    public ErrorSetInfo(string name)
    {
        Name = name;
        Type = new LumenType(name, TypeKind.ErrorSet) { ErrorSet = this };
    }

    public string Name { get; }
    public LumenType Type { get; }
    public HashSet<string> Tags { get; } = new(StringComparer.Ordinal);

    public bool Contains(string tag) => Tags.Contains(tag);
}

public sealed record LumenType(string Name, TypeKind Kind, int Bits = 0, bool Signed = false)
{
    public StructInfo? Struct { get; init; }
    public InterfaceInfo? Interface { get; init; }
    public ErrorSetInfo? ErrorSet { get; init; }
    public ExternTypeInfo? ExternType { get; init; }
    public LumenType? ElementType { get; init; }
    public int ArrayLength { get; init; }
    public LumenType? PayloadType { get; init; }
    public LumenType? InnerType { get; init; }
    public bool IsMutable { get; init; }

    public static readonly LumenType I8 = new("i8", TypeKind.Int, 8, true);
    public static readonly LumenType I16 = new("i16", TypeKind.Int, 16, true);
    public static readonly LumenType I32 = new("i32", TypeKind.Int, 32, true);
    public static readonly LumenType I64 = new("i64", TypeKind.Int, 64, true);
    public static readonly LumenType U8 = new("u8", TypeKind.Int, 8);
    public static readonly LumenType U16 = new("u16", TypeKind.Int, 16);
    public static readonly LumenType U32 = new("u32", TypeKind.Int, 32);
    public static readonly LumenType U64 = new("u64", TypeKind.Int, 64);
    public static readonly LumenType Usize = new("usize", TypeKind.Int, 64);
    public static readonly LumenType F32 = new("f32", TypeKind.Float, 32, true);
    public static readonly LumenType F64 = new("f64", TypeKind.Float, 64, true);
    public static readonly LumenType Bool = new("bool", TypeKind.Bool);
    public static readonly LumenType String = new("string", TypeKind.String);
    public static readonly LumenType Void = new("void", TypeKind.Void);
    public static readonly LumenType UntypedInt = new("integer literal", TypeKind.UntypedInt);
    public static readonly LumenType UntypedFloat = new("float literal", TypeKind.UntypedFloat);
    public static readonly LumenType UntypedArray = new("array literal", TypeKind.UntypedArray);
    public static readonly LumenType ErrorValue = new("error", TypeKind.ErrorValue);
    public static readonly LumenType MetaType = new("type", TypeKind.MetaType);
    public static readonly LumenType Error = new("<error>", TypeKind.Error);

    public static LumenType Array(LumenType element, int length) =>
        new($"[{length}]{element.Name}", TypeKind.Array) { ElementType = element, ArrayLength = length };

    public static LumenType ErrorUnion(LumenType payload, ErrorSetInfo? errorSet = null) =>
        new(errorSet is null ? $"!{payload.Name}" : $"{errorSet.Name}!{payload.Name}", TypeKind.ErrorUnion)
        {
            PayloadType = payload,
            ErrorSet = errorSet,
        };

    public static LumenType Borrow(LumenType inner, bool isMutable) =>
        new(isMutable ? $"&mut {inner.Name}" : $"&{inner.Name}", TypeKind.Borrow) { InnerType = inner, IsMutable = isMutable };

    public static LumenType Shared(LumenType inner) =>
        new($"shared {inner.Name}", TypeKind.Shared) { InnerType = inner };

    public static LumenType Weak(LumenType inner) =>
        new($"weak {inner.Name}", TypeKind.Weak) { InnerType = inner };

    public static LumenType UninitSlot(LumenType inner) =>
        new($"UninitSlot<{inner.Name}>", TypeKind.UninitSlot) { InnerType = inner };

    public static LumenType Slot(LumenType inner) =>
        new($"Slot<{inner.Name}>", TypeKind.Slot) { InnerType = inner };

    public static LumenType RawBuffer(LumenType inner) =>
        new($"RawBuffer<{inner.Name}>", TypeKind.RawBuffer) { InnerType = inner };

    private static readonly LumenType[] Named = [I8, I16, I32, I64, U8, U16, U32, U64, Usize, F32, F64, Bool, String];

    public bool IsStruct => Kind == TypeKind.Struct;
    public bool IsInterface => Kind == TypeKind.Interface;
    public bool IsErrorSet => Kind == TypeKind.ErrorSet;
    public bool IsArray => Kind == TypeKind.Array;
    public bool IsErrorUnion => Kind == TypeKind.ErrorUnion;
    public bool IsBorrow => Kind == TypeKind.Borrow;
    public bool IsBorrowErrorUnion => Kind == TypeKind.ErrorUnion && PayloadType is { IsBorrow: true };
    public bool IsBorrowLike => IsBorrow || IsBorrowErrorUnion;
    public bool IsMutableBorrowLike => IsBorrow ? IsMutable : PayloadType is { IsBorrow: true, IsMutable: true };
    public bool IsShared => Kind == TypeKind.Shared;
    public bool IsWeak => Kind == TypeKind.Weak;
    public bool IsRc => Kind is TypeKind.Shared or TypeKind.Weak;
    public bool IsUninitSlot => Kind == TypeKind.UninitSlot;
    public bool IsSlot => Kind == TypeKind.Slot;
    public bool IsRawBuffer => Kind == TypeKind.RawBuffer;
    public bool IsMemoryHandle => Kind is TypeKind.UninitSlot or TypeKind.Slot or TypeKind.RawBuffer;
    public bool IsExtern => Kind == TypeKind.Extern;
    public bool IsMetaType => Kind == TypeKind.MetaType;
    public bool IsBool => Kind == TypeKind.Bool;
    public bool IsString => Kind == TypeKind.String;
    public bool IsInteger => Kind == TypeKind.Int;
    public bool IsFloat => Kind == TypeKind.Float;
    public bool IsUntyped => Kind is TypeKind.UntypedInt or TypeKind.UntypedFloat or TypeKind.UntypedArray;

    public bool NeedsDrop => NeedsDropCore(this, []);

    private static bool NeedsDropCore(LumenType type, HashSet<StructInfo> visited)
    {
        if (type.IsRc || type.IsMemoryHandle || type.ExternType is { IsOwned: true })
            return true;
        if (type.Struct is { } s)
        {
            if (!visited.Add(s))
                return false;
            return s.Methods.ContainsKey("deinit") || s.Fields.Any(f => NeedsDropCore(f.Type, visited));
        }
        if (type.IsErrorUnion && type.PayloadType is { } payload)
            return NeedsDropCore(payload, visited);
        return type.IsArray && type.ElementType is { } elem && NeedsDropCore(elem, visited);
    }

    public Int128 MinValue => Signed ? -(Int128.One << (Bits - 1)) : Int128.Zero;
    public Int128 MaxValue => Signed ? (Int128.One << (Bits - 1)) - 1 : (Int128.One << Bits) - 1;

    public static LumenType? TryParse(string name) => Named.FirstOrDefault(t => t.Name == name);

    public override string ToString() => Name;
}
