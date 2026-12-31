using System.Text;
using Lumen.Semantics;

namespace Lumen.VM.Native;

/// <summary>Compiler and linker options collected from extern providers and CLI flags.</summary>
public sealed class NativeBuildOptions
{
    public List<string> IncludeDirs { get; } = [];
    public List<string> LibDirs { get; } = [];
    public List<string> Libraries { get; } = [];
    public List<string> ExtraFlags { get; } = [];
    public string CppStandard { get; set; } = "c++23";

    public void AddIncludeDir(string dir) => AddUnique(IncludeDirs, dir);
    public void AddLibDir(string dir) => AddUnique(LibDirs, dir);
    public void AddLibrary(string lib) => AddUnique(Libraries, lib);
    public void AddFlag(string flag) => AddUnique(ExtraFlags, flag);

    private static void AddUnique(List<string> list, string value)
    {
        if (!string.IsNullOrWhiteSpace(value) && !list.Contains(value, StringComparer.Ordinal))
            list.Add(value);
    }
}

/// <summary>Formatted argument passed to an <see cref="IExternCodegenProvider.EmitCall"/> invocation.</summary>
public readonly record struct ExternCallArg(string Expr, LumenType Type);

/// <summary>
/// Modular native code-generation provider for an <c>extern "&lt;abi&gt;"</c> ABI.
/// Implement this interface to add native C++23-hosted codegen for any language or runtime
/// (e.g. C, C++, Python with Py_Initialize/Py_FinalizeEx, Lua, etc.).
/// </summary>
public interface IExternCodegenProvider
{
    string Abi { get; }
    void CollectBuildOptions(IReadOnlyList<ExternDirective> directives, NativeBuildOptions options);
    string FormatType(ExternTypeInfo type);
    void EmitHeadersAndDeclarations(
        StringBuilder code,
        IReadOnlyList<ExternDirective> directives,
        IReadOnlyList<ExternFunctionInfo> functions,
        Func<LumenType, string> formatType);
    void EmitProgramInit(StringBuilder code, IReadOnlyList<ExternDirective> directives) { }
    void EmitProgramShutdown(StringBuilder code, IReadOnlyList<ExternDirective> directives) { }
    void EmitCall(
        StringBuilder code,
        ExternFunctionInfo function,
        string? dstVar,
        IReadOnlyList<ExternCallArg> arguments,
        Func<LumenType, string> formatType);
    void EmitDrop(StringBuilder code, ExternTypeInfo type, string varExpr);
}

/// <summary>Immutable registry of <see cref="IExternCodegenProvider"/> implementations keyed by ABI name.</summary>
public sealed class ExternCodegenRegistry
{
    private readonly Dictionary<string, IExternCodegenProvider> _providers;

    public static ExternCodegenRegistry Default { get; } = new(
    [
        new CExternCodegenProvider(),
        new CppExternCodegenProvider(),
    ]);

    public ExternCodegenRegistry(IEnumerable<IExternCodegenProvider> providers)
    {
        _providers = new Dictionary<string, IExternCodegenProvider>(StringComparer.Ordinal);
        foreach (var provider in providers)
            _providers[provider.Abi] = provider;
    }

    public ExternCodegenRegistry With(IExternCodegenProvider provider)
    {
        var copy = new Dictionary<string, IExternCodegenProvider>(_providers, StringComparer.Ordinal)
        {
            [provider.Abi] = provider,
        };
        return new ExternCodegenRegistry(copy.Values);
    }

    public bool TryGet(string abi, out IExternCodegenProvider provider) =>
        _providers.TryGetValue(abi, out provider!);
}

internal sealed class CExternCodegenProvider : IExternCodegenProvider
{
    public string Abi => "C";

    public void CollectBuildOptions(IReadOnlyList<ExternDirective> directives, NativeBuildOptions options)
    {
        foreach (var d in directives)
        {
            switch (d.Key)
            {
                case "include_dir": options.AddIncludeDir(d.Value); break;
                case "lib_dir": options.AddLibDir(d.Value); break;
                case "link": options.AddLibrary(d.Value); break;
                case "flag": options.AddFlag(d.Value); break;
            }
        }
    }

    public string FormatType(ExternTypeInfo type) => type.NativeName;

    public void EmitHeadersAndDeclarations(
        StringBuilder code,
        IReadOnlyList<ExternDirective> directives,
        IReadOnlyList<ExternFunctionInfo> functions,
        Func<LumenType, string> formatType)
    {
        var emittedHeaders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in directives)
        {
            if (d.Key == "header" && emittedHeaders.Add(d.Value))
                code.AppendLine(FormatInclude(d.Value));
        }

        // Emit extern "C" forward declarations for functions declared without a header directive.
        var headerless = functions.Where(f => !f.Directives.Any(d => d.Key == "header")).ToList();
        if (headerless.Count > 0)
        {
            code.AppendLine("extern \"C\" {");
            var seenSymbols = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fn in headerless)
            {
                if (!seenSymbols.Add(fn.NativeBinding))
                    continue;
                var ret = formatType(fn.ReturnType);
                var ps = string.Join(", ", fn.ParameterTypes.Select(formatType));
                code.AppendLine($"  {ret} {fn.NativeBinding}({ps});");
            }
            code.AppendLine("}");
        }
    }

    public void EmitCall(
        StringBuilder code,
        ExternFunctionInfo function,
        string? dstVar,
        IReadOnlyList<ExternCallArg> arguments,
        Func<LumenType, string> formatType)
    {
        var formattedArgs = arguments.Select(FormatCArg).ToArray();
        var expr = $"{function.NativeBinding}({string.Join(", ", formattedArgs)})";
        EmitReturnAssignment(code, function.ReturnType, dstVar, expr, formatType, isCppReferenceReturn: false);
    }

    public void EmitDrop(StringBuilder code, ExternTypeInfo type, string varExpr) =>
        code.AppendLine($"  {varExpr}.reset();");

    private static string FormatCArg(ExternCallArg arg)
    {
        if (arg.Type.ExternType is { IsOwned: true })
            return $"std::move(*std::exchange({arg.Expr}, std::nullopt))";
        if (arg.Type.IsExtern)
            return $"(*{arg.Expr})";
        return arg.Expr;
    }

    internal static string FormatInclude(string header)
    {
        var trimmed = header.Trim();
        if ((trimmed.StartsWith('<') && trimmed.EndsWith('>'))
            || (trimmed.StartsWith('"') && trimmed.EndsWith('"')))
            return $"#include {trimmed}";
        return $"#include \"{trimmed}\"";
    }

    internal static void EmitReturnAssignment(
        StringBuilder code,
        LumenType returnType,
        string? dstVar,
        string callExpr,
        Func<LumenType, string> formatType,
        bool isCppReferenceReturn)
    {
        if (dstVar is null || returnType.Kind == TypeKind.Void)
        {
            code.AppendLine($"  {callExpr};");
            return;
        }
        if (returnType.IsExtern)
        {
            code.AppendLine($"  {dstVar}.emplace({callExpr});");
            return;
        }
        if (returnType.IsBorrow && isCppReferenceReturn)
        {
            code.AppendLine($"  {dstVar} = &({callExpr});");
            return;
        }
        if (returnType.IsInteger || returnType.IsFloat || returnType.IsBool)
        {
            code.AppendLine($"  {dstVar} = static_cast<{formatType(returnType)}>({callExpr});");
            return;
        }
        code.AppendLine($"  {dstVar} = {callExpr};");
    }
}

internal sealed class CppExternCodegenProvider : IExternCodegenProvider
{
    public string Abi => "C++";

    public void CollectBuildOptions(IReadOnlyList<ExternDirective> directives, NativeBuildOptions options)
    {
        foreach (var d in directives)
        {
            switch (d.Key)
            {
                case "include_dir": options.AddIncludeDir(d.Value); break;
                case "lib_dir": options.AddLibDir(d.Value); break;
                case "link": options.AddLibrary(d.Value); break;
                case "flag": options.AddFlag(d.Value); break;
                case "std": options.CppStandard = d.Value; break;
            }
        }
    }

    public string FormatType(ExternTypeInfo type) => type.NativeName;

    public void EmitHeadersAndDeclarations(
        StringBuilder code,
        IReadOnlyList<ExternDirective> directives,
        IReadOnlyList<ExternFunctionInfo> functions,
        Func<LumenType, string> formatType)
    {
        var emittedHeaders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in directives)
        {
            if (d.Key == "header" && emittedHeaders.Add(d.Value))
                code.AppendLine(CExternCodegenProvider.FormatInclude(d.Value));
        }
    }

    public void EmitCall(
        StringBuilder code,
        ExternFunctionInfo function,
        string? dstVar,
        IReadOnlyList<ExternCallArg> arguments,
        Func<LumenType, string> formatType)
    {
        var formattedArgs = arguments.Select(FormatCppArg).ToArray();
        string expr;
        if (function.HasTemplateBinding)
        {
            expr = ExpandTemplate(function.NativeBinding, formattedArgs, function.TypeArguments, formatType);
        }
        else if (function.ParameterTypes.Count == 0 && function.NativeBinding.EndsWith(')'))
        {
            expr = function.NativeBinding;
        }
        else if (function.TypeArguments is { Count: > 0 })
        {
            var tArgs = string.Join(", ", function.TypeArguments.Values.Select(formatType));
            expr = $"{function.NativeBinding}<{tArgs}>({string.Join(", ", formattedArgs)})";
        }
        else
        {
            expr = $"{function.NativeBinding}({string.Join(", ", formattedArgs)})";
        }

        CExternCodegenProvider.EmitReturnAssignment(code, function.ReturnType, dstVar, expr, formatType, isCppReferenceReturn: true);
    }

    public void EmitDrop(StringBuilder code, ExternTypeInfo type, string varExpr) =>
        code.AppendLine($"  {varExpr}.reset();");

    private static string FormatCppArg(ExternCallArg arg)
    {
        if (arg.Type.IsBorrow)
            return $"(*{arg.Expr})";
        if (arg.Type.ExternType is { IsOwned: true })
            return $"std::move(*std::exchange({arg.Expr}, std::nullopt))";
        if (arg.Type.IsExtern)
            return $"(*{arg.Expr})";
        if (arg.Type.NeedsDrop)
            return $"std::move({arg.Expr})";
        return arg.Expr;
    }

    private static string ExpandTemplate(
        string template,
        string[] formattedArgs,
        IReadOnlyDictionary<string, LumenType>? typeArgs,
        Func<LumenType, string> formatType)
    {
        var sb = new StringBuilder(template.Length + 32);
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    sb.Append('{');
                    i++;
                    continue;
                }
                var end = template.IndexOf('}', i + 1);
                var token = template[(i + 1)..end];
                if (int.TryParse(token, out var idx))
                    sb.Append(formattedArgs[idx]);
                else
                    sb.Append(formatType(typeArgs![token]));
                i = end;
            }
            else if (template[i] == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                sb.Append('}');
                i++;
            }
            else
            {
                sb.Append(template[i]);
            }
        }
        return sb.ToString();
    }
}
