using ReportScheduler.Services.Monitoring.Ai;
using ReportScheduler.Services.Toolkit;

namespace ReportScheduler.Services.Guardrails;

/// <summary>
/// AI guardrail: what leaves the server for the AI service. Secrets (passwords, keys, SAS signatures, connection-string passwords) are always
/// removed; SQL, server error text and text a person selected on a page also lose their string and number literals (customer values).
/// Not a setting: it cannot be switched off.
/// </summary>
public static class AiScrub
{
    /// <summary>Free text (a question typed in the chat): secrets removed, wording kept.</summary>
    public static string Secrets(string? text) => string.IsNullOrEmpty(text) ? "" : ToolkitImporter.Scrub(text, out _);

    /// <summary>SQL, error messages, selected text: secrets and literals removed, whitespace compacted, length capped.</summary>
    public static string Sql(string? text, int maxLength = 20_000) => string.IsNullOrEmpty(text) ? "" : LiteralRedactor.Redact(Secrets(text), maxLength);
}
