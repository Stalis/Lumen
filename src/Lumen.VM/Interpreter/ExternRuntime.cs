using Lumen.Semantics;

namespace Lumen.VM.Interpreter;

/// <summary>
/// Optional interpreter-side runtime provider for an <c>extern "&lt;abi&gt;"</c> ABI.
/// Enables in-process execution, embedded runtimes, or mocking extern calls in <see cref="IrInterpreter"/>.
/// </summary>
public interface IExternRuntimeProvider
{
    string Abi { get; }
    void OnProgramStart(IReadOnlyList<ExternDirective> directives) { }
    void OnProgramEnd(IReadOnlyList<ExternDirective> directives) { }
    object? Invoke(ExternFunctionInfo function, IReadOnlyList<object?> arguments);
    void Drop(ExternTypeInfo type, long handle) { }
}

/// <summary>Immutable registry of <see cref="IExternRuntimeProvider"/> implementations keyed by ABI name.</summary>
public sealed class ExternRuntimeRegistry
{
    private readonly Dictionary<string, IExternRuntimeProvider> _providers;

    public static ExternRuntimeRegistry Empty { get; } = new([]);

    public ExternRuntimeRegistry(IEnumerable<IExternRuntimeProvider> providers)
    {
        _providers = new Dictionary<string, IExternRuntimeProvider>(StringComparer.Ordinal);
        foreach (var provider in providers)
            _providers[provider.Abi] = provider;
    }

    public ExternRuntimeRegistry With(IExternRuntimeProvider provider)
    {
        var copy = new Dictionary<string, IExternRuntimeProvider>(_providers, StringComparer.Ordinal)
        {
            [provider.Abi] = provider,
        };
        return new ExternRuntimeRegistry(copy.Values);
    }

    public bool TryGet(string abi, out IExternRuntimeProvider provider) =>
        _providers.TryGetValue(abi, out provider!);
}
