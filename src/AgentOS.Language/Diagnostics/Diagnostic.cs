using AgentOS.Language.Syntax;

namespace AgentOS.Language.Diagnostics;

public enum DiagnosticSeverity { Error, Warning, Info }

/// <summary>
/// A compiler diagnostic with a stable code (AOL §11.4, e.g. "AOL1001"). Codes below 2000 are
/// lexer/parser errors; the checker and later passes use higher ranges, reserved here so codes
/// never collide as later passes (AOL §11.3) are added.
/// </summary>
public sealed record Diagnostic(string Code, DiagnosticSeverity Severity, string Message, TextSpan Span)
{
    public override string ToString() => $"{Code} {Severity} {Span}: {Message}";
}

public sealed class DiagnosticBag
{
    private readonly List<Diagnostic> _diagnostics = [];
    public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;
    public bool HasErrors => _diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    public void ReportError(string code, string message, TextSpan span) =>
        _diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, message, span));

    public void ReportWarning(string code, string message, TextSpan span) =>
        _diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Warning, message, span));
}
