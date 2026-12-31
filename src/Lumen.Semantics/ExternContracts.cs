using Lumen.Parser;

namespace Lumen.Semantics;

/// <summary>Key-value provider directive declared inside an <c>extern "&lt;abi&gt;"</c> block.</summary>
public sealed record ExternDirective(string Key, string Value, TextSpan Span);

/// <summary>Nominal opaque external type declared inside an <c>extern "&lt;abi&gt;"</c> block.</summary>
public sealed class ExternTypeInfo
{
    public ExternTypeInfo(
        string name,
        string abi,
        string nativeName,
        bool isOwned,
        IReadOnlyList<ExternDirective> directives)
    {
        Name = name;
        Abi = abi;
        NativeName = nativeName;
        IsOwned = isOwned;
        Directives = directives;
        Type = new LumenType(name, TypeKind.Extern) { ExternType = this };
    }

    public string Name { get; }
    public string Abi { get; }
    public string NativeName { get; }
    public bool IsOwned { get; }
    public IReadOnlyList<ExternDirective> Directives { get; }
    public LumenType Type { get; }
}

/// <summary>Resolved external function (or monomorphized generic extern function instance).</summary>
public sealed record ExternFunctionInfo(
    int Index,
    string Name,
    string Abi,
    string NativeBinding,
    IReadOnlyList<LumenType> ParameterTypes,
    LumenType ReturnType,
    IReadOnlyList<ExternDirective> Directives,
    IReadOnlyDictionary<string, LumenType>? TypeArguments = null,
    bool HasTemplateBinding = false);

/// <summary>
/// Semantic validation contract for an <c>extern "&lt;abi&gt;"</c> language provider.
/// Implement this alongside a VM codegen/runtime provider to plug in a new foreign language ABI.
/// </summary>
public interface IExternSemanticsProvider
{
    string Abi { get; }
    bool SupportsGenerics { get; }
    void ValidateDirective(ExternDirective directive, Action<string, string, TextSpan> report);
    void ValidateType(ExternTypeInfo type, TextSpan span, Action<string, string, TextSpan> report);
    void ValidateFunction(ExternFunctionInfo function, TextSpan span, Action<string, string, TextSpan> report);
}

/// <summary>Immutable registry of <see cref="IExternSemanticsProvider"/> implementations keyed by ABI name.</summary>
public sealed class ExternSemanticsRegistry
{
    private readonly Dictionary<string, IExternSemanticsProvider> _providers;

    public static ExternSemanticsRegistry Default { get; } = new(
    [
        new CExternSemanticsProvider(),
        new CppExternSemanticsProvider(),
    ]);

    public ExternSemanticsRegistry(IEnumerable<IExternSemanticsProvider> providers)
    {
        _providers = new Dictionary<string, IExternSemanticsProvider>(StringComparer.Ordinal);
        foreach (var provider in providers)
            _providers[provider.Abi] = provider;
    }

    public ExternSemanticsRegistry With(IExternSemanticsProvider provider)
    {
        var copy = new Dictionary<string, IExternSemanticsProvider>(_providers, StringComparer.Ordinal)
        {
            [provider.Abi] = provider,
        };
        return new ExternSemanticsRegistry(copy.Values);
    }

    public bool TryGet(string abi, out IExternSemanticsProvider provider) =>
        _providers.TryGetValue(abi, out provider!);
}

internal sealed class CExternSemanticsProvider : IExternSemanticsProvider
{
    private static readonly HashSet<string> AllowedDirectives = new(StringComparer.Ordinal)
    {
        "header", "link", "include_dir", "lib_dir", "flag",
    };

    public string Abi => "C";
    public bool SupportsGenerics => false;

    public void ValidateDirective(ExternDirective directive, Action<string, string, TextSpan> report)
    {
        if (!AllowedDirectives.Contains(directive.Key))
            report(SemanticAnalyzer.ExternError, $"Unknown directive '{directive.Key}' for extern \"C\" (allowed: header, link, include_dir, lib_dir, flag).", directive.Span);
        else if (string.IsNullOrWhiteSpace(directive.Value))
            report(SemanticAnalyzer.ExternError, $"Directive '{directive.Key}' in extern \"C\" cannot be empty.", directive.Span);
    }

    public void ValidateType(ExternTypeInfo type, TextSpan span, Action<string, string, TextSpan> report)
    {
        if (string.IsNullOrWhiteSpace(type.NativeName))
            report(SemanticAnalyzer.ExternTypeError, $"Extern \"C\" type '{type.Name}' requires a non-empty native name.", span);
    }

    public void ValidateFunction(ExternFunctionInfo function, TextSpan span, Action<string, string, TextSpan> report)
    {
        if (function.HasTemplateBinding || function.NativeBinding.Contains('{') || function.NativeBinding.Contains('}'))
            report(SemanticAnalyzer.ExternTypeError, $"Extern \"C\" function '{function.Name}' cannot use template bindings ('{function.NativeBinding}'); use extern \"C++\" instead.", span);
        if (string.IsNullOrWhiteSpace(function.NativeBinding))
            report(SemanticAnalyzer.ExternTypeError, $"Extern \"C\" function '{function.Name}' requires a non-empty symbol name.", span);
        for (var i = 0; i < function.ParameterTypes.Count; i++)
            ValidateTypeAllowed(function.ParameterTypes[i], allowVoid: false, span, report, "C");
        ValidateTypeAllowed(function.ReturnType, allowVoid: true, span, report, "C");
    }

    internal static void ValidateTypeAllowed(
        LumenType type,
        bool allowVoid,
        TextSpan span,
        Action<string, string, TextSpan> report,
        string abi,
        HashSet<StructInfo>? visited = null)
    {
        if (type.Kind == TypeKind.Error)
            return;
        if (type.Kind == TypeKind.Void)
        {
            if (!allowVoid)
                report(SemanticAnalyzer.ExternTypeError, $"Extern \"{abi}\" parameter cannot have type 'void'.", span);
            return;
        }
        if (type.IsInteger || type.IsFloat || type.IsBool || type.IsString || type.IsExtern)
            return;
        if (type.IsBorrow && type.InnerType is { } inner)
        {
            ValidateTypeAllowed(inner, allowVoid: false, span, report, abi, visited);
            return;
        }
        if (type.Struct is { } s)
        {
            visited ??= [];
            if (!visited.Add(s))
                return;
            if (abi == "C" && type.NeedsDrop)
            {
                report(SemanticAnalyzer.ExternTypeError, $"Extern \"C\" does not support owning struct '{type.Name}' with destructors; use extern \"C++\" or a POD struct.", span);
                return;
            }
            foreach (var field in s.Fields)
                ValidateTypeAllowed(field.Type, allowVoid: false, span, report, abi, visited);
            return;
        }
        report(SemanticAnalyzer.ExternTypeError, $"Type '{type.Name}' is not supported across extern \"{abi}\" boundary.", span);
    }
}

internal sealed class CppExternSemanticsProvider : IExternSemanticsProvider
{
    private static readonly HashSet<string> AllowedDirectives = new(StringComparer.Ordinal)
    {
        "header", "link", "include_dir", "lib_dir", "flag", "std",
    };

    public string Abi => "C++";
    public bool SupportsGenerics => true;

    public void ValidateDirective(ExternDirective directive, Action<string, string, TextSpan> report)
    {
        if (!AllowedDirectives.Contains(directive.Key))
            report(SemanticAnalyzer.ExternError, $"Unknown directive '{directive.Key}' for extern \"C++\" (allowed: header, link, include_dir, lib_dir, flag, std).", directive.Span);
        else if (string.IsNullOrWhiteSpace(directive.Value))
            report(SemanticAnalyzer.ExternError, $"Directive '{directive.Key}' in extern \"C++\" cannot be empty.", directive.Span);
    }

    public void ValidateType(ExternTypeInfo type, TextSpan span, Action<string, string, TextSpan> report)
    {
        if (string.IsNullOrWhiteSpace(type.NativeName))
            report(SemanticAnalyzer.ExternTypeError, $"Extern \"C++\" type '{type.Name}' requires a non-empty native type name.", span);
    }

    public void ValidateFunction(ExternFunctionInfo function, TextSpan span, Action<string, string, TextSpan> report)
    {
        if (string.IsNullOrWhiteSpace(function.NativeBinding))
            report(SemanticAnalyzer.ExternTypeError, $"Extern \"C++\" function '{function.Name}' requires a non-empty binding.", span);

        for (var i = 0; i < function.ParameterTypes.Count; i++)
            CExternSemanticsProvider.ValidateTypeAllowed(function.ParameterTypes[i], allowVoid: false, span, report, "C++");
        CExternSemanticsProvider.ValidateTypeAllowed(function.ReturnType, allowVoid: true, span, report, "C++");

        if (function.TypeArguments is { Count: > 0 })
        {
            foreach (var (tpName, tpType) in function.TypeArguments)
                CExternSemanticsProvider.ValidateTypeAllowed(tpType, allowVoid: false, span, report, "C++");
        }

        ValidateTemplateBinding(function, span, report);
    }

    private static void ValidateTemplateBinding(ExternFunctionInfo function, TextSpan span, Action<string, string, TextSpan> report)
    {
        var binding = function.NativeBinding;
        for (var i = 0; i < binding.Length; i++)
        {
            if (binding[i] == '{')
            {
                if (i + 1 < binding.Length && binding[i + 1] == '{')
                {
                    i++;
                    continue;
                }
                var end = binding.IndexOf('}', i + 1);
                if (end < 0)
                {
                    report(SemanticAnalyzer.ExternTypeError, $"Unclosed '{{' in extern \"C++\" binding '{binding}'.", span);
                    return;
                }
                var token = binding[(i + 1)..end];
                if (token.Length == 0)
                {
                    report(SemanticAnalyzer.ExternTypeError, $"Empty placeholder '{{}}' in extern \"C++\" binding '{binding}'.", span);
                }
                else if (int.TryParse(token, out var paramIndex))
                {
                    if (paramIndex < 0 || paramIndex >= function.ParameterTypes.Count)
                        report(SemanticAnalyzer.ExternTypeError, $"Parameter placeholder '{{{paramIndex}}}' out of range for '{function.Name}' ({function.ParameterTypes.Count} parameter(s)).", span);
                }
                else if (function.TypeArguments is null || !function.TypeArguments.ContainsKey(token))
                {
                    report(SemanticAnalyzer.ExternTypeError, $"Unknown type placeholder '{{{token}}}' in extern \"C++\" binding '{binding}'.", span);
                }
                i = end;
            }
            else if (binding[i] == '}')
            {
                if (i + 1 < binding.Length && binding[i + 1] == '}')
                {
                    i++;
                    continue;
                }
                report(SemanticAnalyzer.ExternTypeError, $"Unmatched '}}' in extern \"C++\" binding '{binding}'.", span);
                return;
            }
        }
    }
}
