using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using ClosedXML.Excel;

namespace ReportScheduler.Services;

/// <summary>Turns query results into an HTML email body, CSV and Excel attachments.</summary>
public sealed class ReportRenderer
{
    public static bool IsTruncated(DataTable t) => t.ExtendedProperties["Truncated"] is true;

    // ------------------------------------------------------------------ HTML (table layout + inline styles for email clients)
    private const string Indigo = "#4f46e5";
    private const string Cyan = "#06b6d4";
    private const string Font = "'Segoe UI',Roboto,Helvetica,Arial,sans-serif";

    // Signature shown under "Thanks and regards" in every email.
    public const string SignatureName = "Vishal Walujwar";
    public const string SignatureTitle = "Principal DBA";
    public const string SignatureCompany = "VishAi";
    public const string SignatureOrg = "Amla Commerce";

    public string BuildHtml(
        string reportName, string databaseName, string? intro, IReadOnlyList<DataTable> tables,
        DateTime localTime, string timeZoneName, bool includeTables, int maxHtmlRows, IEnumerable<string> attachmentNames)
    {
        var totalRows = tables.Sum(t => t.Rows.Count);
        var body = new StringBuilder();

        var hello = localTime.Hour < 12 ? "Good morning" : localTime.Hour < 17 ? "Good afternoon" : "Good evening";
        body.Append($"<p style=\"margin:0 0 6px 0;font-size:18px;font-weight:600;color:#111827;\">{hello} 👋</p>");
        body.Append("<p style=\"margin:0 0 20px 0;font-size:14px;line-height:22px;color:#4b5563;\">Your scheduled report has been generated and is ready for review. Here is the snapshot.</p>");

        // KPI cards
        body.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"margin:0 0 22px 0;\"><tr>");
        body.Append(Kpi("Rows", totalRows.ToString("N0"), Indigo));
        body.Append(Kpi("Result sets", tables.Count.ToString("N0"), "#8b5cf6"));
        body.Append(Kpi("Database", databaseName, Cyan, small: true));
        body.Append("</tr></table>");

        if (!string.IsNullOrWhiteSpace(intro))
            body.Append($"<div style=\"margin:0 0 20px 0;padding:14px 16px;background:#eef2ff;border-left:4px solid {Indigo};border-radius:6px;font-size:14px;line-height:22px;color:#1f2937;\">{intro}</div>");   // admin-authored HTML

        if (includeTables)
        {
            if (tables.Count == 0)
                body.Append("<p style=\"color:#6b7280;\"><i>The query returned no result set.</i></p>");

            foreach (var t in tables)
            {
                body.Append($"<div style=\"margin:22px 0 8px 0;font-size:15px;font-weight:700;color:#111827;\">📊 {Enc(tables.Count > 1 ? t.TableName : reportName)} " +
                            $"<span style=\"font-weight:500;color:#6b7280;font-size:12px;\">· {t.Rows.Count:N0} row{(t.Rows.Count == 1 ? "" : "s")}</span></div>");

                if (t.Rows.Count == 0)
                {
                    body.Append("<div style=\"padding:14px;background:#f9fafb;border:1px dashed #d1d5db;border-radius:8px;color:#6b7280;font-size:13px;\">No rows returned.</div>");
                    continue;
                }

                body.Append("<div style=\"overflow-x:auto;border:1px solid #e5e7eb;border-radius:10px;\">");
                body.Append("<table cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse;width:100%;font-size:12px;\">");
                body.Append("<tr>");
                foreach (DataColumn c in t.Columns)
                {
                    var align = IsNumeric(c.DataType) ? "right" : "left";
                    body.Append($"<th align=\"{align}\" bgcolor=\"{Indigo}\" style=\"background:{Indigo};background-image:linear-gradient(90deg,{Indigo},#6366f1);color:#ffffff;padding:10px 12px;text-align:{align};white-space:nowrap;font-size:11px;letter-spacing:.05em;text-transform:uppercase;\">{Enc(c.ColumnName)}</th>");
                }
                body.Append("</tr>");

                var shown = Math.Min(t.Rows.Count, maxHtmlRows);
                for (var r = 0; r < shown; r++)
                {
                    var bg = r % 2 == 0 ? "#ffffff" : "#f5f7ff";
                    body.Append($"<tr bgcolor=\"{bg}\" style=\"background:{bg};\">");
                    foreach (DataColumn c in t.Columns)
                    {
                        var v = t.Rows[r][c];
                        var align = IsNumeric(c.DataType) ? "right" : "left";
                        body.Append($"<td align=\"{align}\" style=\"padding:8px 12px;border-top:1px solid #eef0f6;text-align:{align};color:#1f2937;\">{Enc(Format(v))}</td>");
                    }
                    body.Append("</tr>");
                }
                body.Append("</table></div>");

                if (t.Rows.Count > shown)
                    body.Append($"<p style=\"margin:8px 0 0 0;color:#b45309;font-size:12px;\">⚠️ Showing the first {shown:N0} of {t.Rows.Count:N0} rows. See the attachment for the full data.</p>");
                if (IsTruncated(t))
                    body.Append("<p style=\"margin:8px 0 0 0;color:#b91c1c;font-size:12px;\">⚠️ The result was capped at the configured maximum row count.</p>");
            }
        }

        var att = attachmentNames.ToList();
        if (att.Count > 0)
        {
            body.Append("<div style=\"margin:22px 0 0 0;padding:12px 14px;background:#ecfeff;border:1px solid #a5f3fc;border-radius:8px;font-size:13px;color:#155e75;\">📎 <b>Attached:</b> ");
            body.Append(Enc(string.Join(", ", att)));
            body.Append("</div>");
        }

        return Shell(reportName,
            $"{localTime:dddd, dd MMM yyyy · HH:mm} ({Enc(timeZoneName)})",
            $"{reportName}: {totalRows:N0} rows from {databaseName}",
            body.ToString(), Indigo);
    }

    /// <summary>Failure alert in the same visual style, with a red accent.</summary>
    public static string BuildFailureHtml(string reportName, string databaseName, string message, DateTime utcNow)
    {
        var body = new StringBuilder();
        body.Append("<p style=\"margin:0 0 14px 0;font-size:16px;font-weight:600;color:#991b1b;\">A scheduled report did not complete 😟</p>");
        body.Append($"<p style=\"margin:0 0 14px 0;font-size:14px;color:#4b5563;line-height:22px;\"><b>Report:</b> {Enc(reportName)}<br/><b>Database:</b> {Enc(databaseName)}<br/><b>Time (UTC):</b> {utcNow:yyyy-MM-dd HH:mm:ss}</p>");
        body.Append($"<pre style=\"margin:0;padding:14px;background:#fef2f2;border:1px solid #fecaca;border-radius:8px;white-space:pre-wrap;font-family:Consolas,monospace;font-size:12px;color:#7f1d1d;\">{Enc(message)}</pre>");
        body.Append("<p style=\"margin:16px 0 0 0;font-size:13px;color:#6b7280;\">Open <b>Run history</b> in the scheduler for the full error details.</p>");
        return Shell("Report failed", $"{utcNow:dddd, dd MMM yyyy · HH:mm} UTC", $"Report failed: {reportName}", body.ToString(), "#dc2626");
    }

    /// <summary>Message used by the "Send test email" button.</summary>
    public static string BuildTestHtml() => Shell("Email delivery is working",
        $"{DateTime.UtcNow:dddd, dd MMM yyyy · HH:mm} UTC", "Your VishAi Report Scheduler email settings work.",
        "<p style=\"margin:0 0 8px 0;font-size:18px;font-weight:600;color:#111827;\">🎉 It works!</p>" +
        "<p style=\"margin:0;font-size:14px;line-height:22px;color:#4b5563;\">This is a test message from <b>VishAi Report Scheduler</b>. " +
        "Your sender settings are saved, and your scheduled reports will arrive looking just like this.</p>", Indigo);

    private static string Kpi(string label, string value, string color, bool small = false) =>
        "<td width=\"33%\" valign=\"top\" style=\"padding:0 5px;\">" +
        $"<div style=\"background:#ffffff;border:1px solid #e5e7eb;border-top:4px solid {color};border-radius:10px;padding:12px 14px;\">" +
        $"<div style=\"font-size:11px;letter-spacing:.08em;text-transform:uppercase;color:#6b7280;\">{label}</div>" +
        $"<div style=\"margin-top:4px;font-size:{(small ? 15 : 24)}px;font-weight:700;color:#111827;word-break:break-word;\">{Enc(value)}</div></div></td>";

    /// <summary>Branded email frame: gradient header with logo, white card, thanks and regards signature, footer.</summary>
    private static string Shell(string title, string subtitle, string preheader, string bodyHtml, string accent)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"/><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"/>");
        sb.Append("<meta name=\"color-scheme\" content=\"light\"/><meta name=\"supported-color-schemes\" content=\"light\"/>");
        sb.Append($"<title>{Enc(title)}</title></head>");
        sb.Append($"<body style=\"margin:0;padding:0;background:#eef1f8;font-family:{Font};\">");
        // Hidden preheader: the preview text shown in the inbox list.
        sb.Append($"<div style=\"display:none;max-height:0;overflow:hidden;opacity:0;color:transparent;\">{Enc(preheader)}</div>");
        sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" bgcolor=\"#eef1f8\" style=\"background:#eef1f8;\"><tr><td align=\"center\" style=\"padding:28px 12px;\">");
        sb.Append("<table role=\"presentation\" width=\"680\" cellpadding=\"0\" cellspacing=\"0\" style=\"width:100%;max-width:680px;\">");

        // Header
        sb.Append($"<tr><td bgcolor=\"{accent}\" style=\"background:{accent};background-image:linear-gradient(135deg,{accent} 0%,#6366f1 55%,{Cyan} 100%);border-radius:16px 16px 0 0;padding:26px 30px;\">");
        sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr>");
        sb.Append($"<td width=\"54\" valign=\"middle\"><div style=\"width:46px;height:46px;line-height:46px;text-align:center;background:#ffffff;border-radius:13px;font-size:26px;font-weight:800;color:{Indigo};font-family:{Font};\">V</div></td>");
        sb.Append($"<td valign=\"middle\" style=\"padding-left:6px;\"><div style=\"font-size:22px;font-weight:800;color:#ffffff;letter-spacing:.2px;\">Vish<span style=\"color:#a5f3fc;\">Ai</span></div>");
        sb.Append("<div style=\"font-size:11px;letter-spacing:.16em;text-transform:uppercase;color:#e0e7ff;margin-top:2px;\">Report Scheduler</div></td>");
        sb.Append("</tr></table>");
        sb.Append($"<div style=\"margin-top:20px;font-size:26px;line-height:32px;font-weight:700;color:#ffffff;\">{Enc(title)}</div>");
        sb.Append($"<div style=\"margin-top:6px;font-size:13px;color:#e0e7ff;\">{subtitle}</div>");
        sb.Append("</td></tr>");

        // Card
        sb.Append("<tr><td bgcolor=\"#ffffff\" style=\"background:#ffffff;padding:28px 30px 8px 30px;border-left:1px solid #e5e7eb;border-right:1px solid #e5e7eb;\">");
        sb.Append(bodyHtml);
        sb.Append("</td></tr>");

        // Thanks and regards + signature
        sb.Append("<tr><td bgcolor=\"#ffffff\" style=\"background:#ffffff;padding:8px 30px 30px 30px;border-left:1px solid #e5e7eb;border-right:1px solid #e5e7eb;\">");
        sb.Append("<div style=\"border-top:1px solid #e5e7eb;margin-top:22px;padding-top:20px;\">");
        sb.Append("<div style=\"font-size:14px;color:#374151;\">Thanks and regards,</div>");
        sb.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" style=\"margin-top:12px;\"><tr>");
        sb.Append($"<td valign=\"top\" style=\"border-left:4px solid {Indigo};padding-left:14px;\">");
        sb.Append($"<div style=\"font-size:17px;font-weight:700;color:#111827;\">{SignatureName}</div>");
        sb.Append($"<div style=\"font-size:13px;color:{Indigo};font-weight:600;margin-top:2px;\">{SignatureTitle}</div>");
        sb.Append($"<div style=\"font-size:13px;color:#4b5563;margin-top:2px;\">{SignatureCompany} &nbsp;|&nbsp; {SignatureOrg}</div>");
        sb.Append("</td></tr></table></div></td></tr>");

        // Footer
        sb.Append($"<tr><td bgcolor=\"#111827\" align=\"center\" style=\"background:#111827;border-radius:0 0 16px 16px;padding:18px 24px;\">");
        sb.Append("<div style=\"font-size:12px;color:#9ca3af;line-height:18px;\">Sent automatically by <b style=\"color:#e5e7eb;\">VishAi Report Scheduler</b><br/>");
        sb.Append($"{SignatureOrg} · This is an automated message, please do not reply.</div>");
        sb.Append("</td></tr>");

        sb.Append("</table></td></tr></table></body></html>");
        return sb.ToString();
    }
    // ------------------------------------------------------------------ CSV
    public byte[] BuildCsv(DataTable t)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", t.Columns.Cast<DataColumn>().Select(c => Csv(c.ColumnName))));
        foreach (DataRow row in t.Rows)
            sb.AppendLine(string.Join(",", t.Columns.Cast<DataColumn>().Select(c => Csv(Format(row[c])))));
        var preamble = Encoding.UTF8.GetPreamble();   // BOM so Excel opens UTF-8 correctly
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        return preamble.Concat(body).ToArray();
    }

    // ------------------------------------------------------------------ Excel
    public byte[] BuildExcel(IReadOnlyList<DataTable> tables)
    {
        using var wb = new XLWorkbook();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (tables.Count == 0) wb.Worksheets.Add("No data").Cell(1, 1).Value = "The query returned no result set.";

        foreach (var t in tables)
        {
            var name = SheetName(t.TableName, used);
            var ws = wb.Worksheets.Add(name);

            for (var c = 0; c < t.Columns.Count; c++)
            {
                var cell = ws.Cell(1, c + 1);
                cell.Value = t.Columns[c].ColumnName;
                cell.Style.Font.Bold = true;
                cell.Style.Font.FontColor = XLColor.White;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E3A8A");
            }

            for (var r = 0; r < t.Rows.Count; r++)
            {
                for (var c = 0; c < t.Columns.Count; c++)
                {
                    var cell = ws.Cell(r + 2, c + 1);
                    SetCell(cell, t.Rows[r][c]);
                }
            }

            if (t.Columns.Count > 0)
            {
                ws.Range(1, 1, Math.Max(1, t.Rows.Count + 1), t.Columns.Count).SetAutoFilter();
                ws.SheetView.FreezeRows(1);
                ws.Columns(1, t.Columns.Count).AdjustToContents(1, Math.Min(t.Rows.Count + 1, 300));
                foreach (var col in ws.Columns(1, t.Columns.Count))
                    if (col.Width > 60) col.Width = 60;
            }
        }

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static void SetCell(IXLCell cell, object v)
    {
        switch (v)
        {
            case null or DBNull: return;
            case string s: cell.Value = s.Length > 32000 ? s[..32000] : s; return;
            case bool b: cell.Value = b; return;
            case DateTime dt:
                cell.Value = dt;
                cell.Style.DateFormat.Format = dt.TimeOfDay == TimeSpan.Zero ? "yyyy-mm-dd" : "yyyy-mm-dd hh:mm:ss";
                return;
            case DateTimeOffset dto:
                cell.Value = dto.DateTime;
                cell.Style.DateFormat.Format = "yyyy-mm-dd hh:mm:ss";
                return;
            case TimeSpan ts: cell.Value = ts.ToString(); return;
            case byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
                cell.Value = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (v is decimal or double or float) cell.Style.NumberFormat.Format = "#,##0.00";
                return;
            default: cell.Value = Format(v); return;
        }
    }

    private static string SheetName(string raw, HashSet<string> used)
    {
        var invalid = new[] { ':', '\\', '/', '?', '*', '[', ']' };
        var clean = new string(raw.Where(ch => !invalid.Contains(ch)).ToArray()).Trim();
        if (clean.Length == 0) clean = "Sheet";
        if (clean.Length > 28) clean = clean[..28];
        var name = clean;
        var i = 2;
        while (!used.Add(name)) name = $"{clean} {i++}";
        return name;
    }

    // ------------------------------------------------------------------ helpers
    public static string Format(object? v) => v switch
    {
        null or DBNull => "",
        DateTime dt => dt.TimeOfDay == TimeSpan.Zero ? dt.ToString("yyyy-MM-dd") : dt.ToString("yyyy-MM-dd HH:mm:ss"),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss zzz"),
        decimal d => d.ToString("#,##0.##", CultureInfo.InvariantCulture),
        double d => d.ToString("#,##0.##", CultureInfo.InvariantCulture),
        float f => f.ToString("#,##0.##", CultureInfo.InvariantCulture),
        bool b => b ? "Yes" : "No",
        byte[] bytes => $"(binary, {bytes.Length:N0} bytes)",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };

    private static bool IsNumeric(Type t) =>
        t == typeof(byte) || t == typeof(short) || t == typeof(int) || t == typeof(long) ||
        t == typeof(float) || t == typeof(double) || t == typeof(decimal);

    private static string Enc(string s) => WebUtility.HtmlEncode(s);

    private static string Csv(string s) =>
        s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
}
