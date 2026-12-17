namespace Lumen.Parser;

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Error
}

public sealed record Diagnostic(
    string Code,
    string Message,
    DiagnosticSeverity Severity,
    TextSpan Span
);
