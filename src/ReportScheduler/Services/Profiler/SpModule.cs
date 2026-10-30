using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace ReportScheduler.Services.Profiler;

/// <summary>One parameter of a procedure as written in its definition: the contract a candidate must keep.</summary>
public sealed record ProcParameter(string Name, string Type, bool Output, string? Default, bool ReadOnly);

/// <summary>Parsing and text handling of a procedure definition with Microsoft ScriptDom. Pure.</summary>
public static class SpModule
{
    public static TSqlParser ParserFor(int compatibilityLevel, bool quotedIdentifier = true) => compatibilityLevel switch
    {
        >= 170 => new TSql170Parser(quotedIdentifier),
        160 => new TSql160Parser(quotedIdentifier),
        150 => new TSql150Parser(quotedIdentifier),
        140 => new TSql140Parser(quotedIdentifier),
        130 => new TSql130Parser(quotedIdentifier),
        120 => new TSql120Parser(quotedIdentifier),
        110 => new TSql110Parser(quotedIdentifier),
        > 0 => new TSql100Parser(quotedIdentifier),
        _ => new TSql160Parser(quotedIdentifier)
    };

    public sealed record Parsed(TSqlFragment? Fragment, ProcedureStatementBody? Body, IList<ParseError> Errors);

    public static Parsed Parse(string? definition, bool quotedIdentifier = true, int compatibilityLevel = 0)
    {
        if (string.IsNullOrWhiteSpace(definition)) return new Parsed(null, null, new List<ParseError>());
        var parser = ParserFor(compatibilityLevel, quotedIdentifier);
        using var reader = new StringReader(definition);
        var frag = parser.Parse(reader, out var errors);
        ProcedureStatementBody? body = null;
        if (frag is TSqlScript script)
            body = script.Batches.SelectMany(b => b.Statements).OfType<ProcedureStatementBody>().FirstOrDefault();
        return new Parsed(frag, body, errors);
    }

    /// <summary>
    /// The span of the header keywords: CREATE [OR ALTER] PROC[EDURE] or ALTER PROC[EDURE]. Located on the parsed token stream, so comments before the
    /// header and the words "create procedure" inside comments are never touched.
    /// </summary>
    public static (int Start, int End)? HeaderSpan(Parsed p)
    {
        if (p.Body is null || p.Fragment is null) return null;
        var tokens = p.Fragment.ScriptTokenStream;
        int? start = null;
        for (var i = p.Body.FirstTokenIndex; i <= p.Body.LastTokenIndex && i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.MultilineComment or TSqlTokenType.SingleLineComment) continue;
            start ??= t.Offset;
            var text = t.Text.ToUpperInvariant();
            if (text is "PROC" or "PROCEDURE") return (start.Value, t.Offset + t.Text.Length);
            if (text is not ("CREATE" or "OR" or "ALTER")) return null;
        }
        return null;
    }

    private static string? WithHeader(string definition, string header)
    {
        var p = Parse(definition);
        var span = HeaderSpan(p);
        return span is null ? null : definition[..span.Value.Start] + header + definition[span.Value.End..];
    }

    /// <summary>The definition with its header written as CREATE PROCEDURE: the form every hash is taken of, whatever the server stored.</summary>
    public static string Normalized(string definition) => WithHeader(definition, "CREATE PROCEDURE") ?? definition;

    public static string Hash(string? definition) => string.IsNullOrEmpty(definition) ? "" : ProfilerText.Sha256(Normalized(definition).TrimEnd());

    public static string? AsAlter(string definition) => WithHeader(definition, "ALTER PROCEDURE");

    /// <summary>The same definition as a new procedure named <paramref name="newName"/> (header and name replaced on the parse tree): the backup copy.</summary>
    public static string? RenamedCopy(string definition, string schema, string newName)
    {
        var p = Parse(definition);
        var span = HeaderSpan(p); var name = p.Body?.ProcedureReference?.Name;
        if (span is null || name is null) return null;
        var text = definition[..name.StartOffset] + ProfilerText.Quote(schema, newName) + definition[(name.StartOffset + name.FragmentLength)..];
        return text[..span.Value.Start] + "CREATE PROCEDURE" + text[span.Value.End..];
    }

    /// <summary>Backup procedure name: original name + "__bak_" + UTC time, kept within 128 characters.</summary>
    public static string BackupName(string name, DateTime utc)
    {
        var suffix = "__bak_" + utc.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        return (name.Length + suffix.Length > 128 ? name[..(128 - suffix.Length)] : name) + suffix;
    }

    /// <summary>
    /// Named parameter values of a captured call ("exec dbo.p @Year=2024,@Name=N'x'") as a test-case JSON object, read from the parse tree.
    /// Only literals are taken; OUTPUT arguments and anything that is not a literal are left out. Null when the text is not a procedure call.
    /// </summary>
    public static Dictionary<string, object?>? ExecParameters(string? statement)
    {
        if (string.IsNullOrWhiteSpace(statement)) return null;
        var parser = new TSql160Parser(true);
        using var reader = new StringReader(statement);
        var frag = parser.Parse(reader, out var errors);
        if (errors.Count > 0 || frag is not TSqlScript s) return null;
        var exec = s.Batches.SelectMany(b => b.Statements).OfType<ExecuteStatement>().FirstOrDefault();
        if (exec?.ExecuteSpecification?.ExecutableEntity is not ExecutableProcedureReference r) return null;
        var d = new Dictionary<string, object?>();
        foreach (var p in r.Parameters)
        {
            if (p.Variable is null || p.IsOutput) continue;
            var ok = true;
            object? v = null;
            switch (p.ParameterValue)
            {
                case NullLiteral: v = null; break;
                case IntegerLiteral i: v = long.TryParse(i.Value, out var l) ? l : i.Value; break;
                case NumericLiteral n: v = decimal.TryParse(n.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m) ? m : n.Value; break;
                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral ni }: v = long.TryParse("-" + ni.Value, out var nl) ? nl : null; break;
                case UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: NumericLiteral nn }: v = decimal.TryParse("-" + nn.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var nm) ? nm : null; break;
                case StringLiteral str: v = str.Value; break;
                case BinaryLiteral bin: v = bin.Value; break;
                default: ok = false; break;
            }
            if (ok) d[p.Variable.Name] = v;
        }
        return d;
    }

    public static (string Schema, string Name)? NameOf(Parsed p)
    {
        var n = p.Body?.ProcedureReference?.Name; if (n is null) return null;
        return (n.SchemaIdentifier?.Value ?? "dbo", n.BaseIdentifier.Value);
    }

    public static string TypeText(DataTypeReference? t)
    {
        if (t is null) return "";
        switch (t)
        {
            case SqlDataTypeReference s:
            {
                var name = s.SqlDataTypeOption.ToString().ToLowerInvariant();
                if (s.Parameters.Count == 0) return name;
                return name + "(" + string.Join(",", s.Parameters.Select(x => x is MaxLiteral ? "max" : x.Value?.ToLowerInvariant())) + ")";
            }
            case UserDataTypeReference u: return string.Join(".", u.Name.Identifiers.Select(i => i.Value)).ToLowerInvariant();
            case XmlDataTypeReference: return "xml";
            default: return t.GetType().Name;
        }
    }

    /// <summary>The base type name without length: "nvarchar(50)" → "nvarchar".</summary>
    public static string BaseType(string? type) { var t = (type ?? "").ToLowerInvariant(); var i = t.IndexOf('('); return (i < 0 ? t : t[..i]).Trim(); }

    public static string Text(TSqlFragment f, string script) => f.StartOffset >= 0 && f.StartOffset + f.FragmentLength <= script.Length ? script.Substring(f.StartOffset, f.FragmentLength) : "";

    public static List<ProcParameter> Parameters(Parsed p, string script) =>
        p.Body?.Parameters.Select(x => new ProcParameter(x.VariableName.Value, TypeText(x.DataType), x.Modifier == ParameterModifier.Output, x.Value is null ? null : Text(x.Value, script).Trim(), x.Modifier == ParameterModifier.ReadOnly)).ToList()
        ?? new List<ProcParameter>();

    /// <summary>Line-based diff (longest common subsequence). Each item: ' ' same, '-' only in the original, '+' only in the proposal.</summary>
    public static List<(char Op, string Line)> Diff(string a, string b)
    {
        var x = Lines(a); var y = Lines(b);
        int n = x.Length, m = y.Length;
        if ((long)n * m > 25_000_000) return x.Select(l => ('-', l)).Concat(y.Select(l => ('+', l))).ToList();
        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--) for (var j = m - 1; j >= 0; j--) lcs[i, j] = x[i] == y[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var r = new List<(char, string)>(); int p = 0, q = 0;
        while (p < n && q < m)
        {
            if (x[p] == y[q]) { r.Add((' ', x[p])); p++; q++; }
            else if (lcs[p + 1, q] >= lcs[p, q + 1]) r.Add(('-', x[p++]));
            else r.Add(('+', y[q++]));
        }
        while (p < n) r.Add(('-', x[p++]));
        while (q < m) r.Add(('+', y[q++]));
        return r;
    }

    private static string[] Lines(string s) => s.Replace("\r\n", "\n").Split('\n');

    /// <summary>Forward script for review and for the apply step: module settings, then the definition as ALTER (keeps permissions).</summary>
    public static string Script(string title, string schema, string name, string definition, bool ansiNulls, bool quotedIdentifier, string expectedHash)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"-- {title}");
        sb.AppendLine($"-- Procedure: {ProfilerText.Quote(schema, name)}");
        sb.AppendLine($"-- Applies only when the live definition hash is {expectedHash} (checked by the application before it runs this).");
        sb.AppendLine($"SET ANSI_NULLS {(ansiNulls ? "ON" : "OFF")};");
        sb.AppendLine($"SET QUOTED_IDENTIFIER {(quotedIdentifier ? "ON" : "OFF")};");
        sb.AppendLine("GO");
        sb.AppendLine((AsAlter(definition) ?? definition).TrimEnd());
        sb.AppendLine("GO");
        return sb.ToString();
    }
}
