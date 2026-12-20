namespace Lumen.Parser;

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error
}

public sealed record DiagnosticLabel(TextSpan Span, string Message);

public sealed record Diagnostic(
    string Code,
    string Message,
    DiagnosticSeverity Severity,
    TextSpan Span,
    IReadOnlyList<DiagnosticLabel>? Labels = null,
    string? Hint = null,
    string? FilePath = null
);
