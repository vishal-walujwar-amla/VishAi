namespace ReportScheduler.Services.Guardrails;

/// <summary>
/// Compares a typed confirmation with the name it must match. Spaces and letter case are ignored: server names such as
/// "9x-MVSport | Clarkwire CWAC |Munro | Dexko" carry uneven spacing nobody types back exactly, and requiring it only blocked DBAs.
/// Every other character (letters, digits, punctuation) must still be there, in order.
/// </summary>
public static class ConfirmText
{
    public static bool Matches(string? typed, string? expected)
    {
        var a = Squash(typed); var b = Squash(expected);
        return b.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string Squash(string? s) => new((s ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());
}
