using System.Text.Json;
using ClosedXML.Excel;
using ReportScheduler.Services.Toolkit;
using Xunit;

namespace ReportScheduler.Tests;

/// <summary>Query Toolkit: per-database runs and the Excel export of results.</summary>
public class ToolkitExportTests
{
    [Fact]
    public void Excel_sheet_names_are_valid_short_and_unique()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("ACL-417 Shop-Prod", ToolkitApi.SheetName("ACL-417 Shop/Prod", used));
        Assert.Equal("acl-417 shop-prod (2)", ToolkitApi.SheetName("acl-417 shop:prod", used));                  // same name again (Excel ignores case)
        var longName = ToolkitApi.SheetName("A very long server name with a long database name", used);
        Assert.True(longName.Length <= 31);
        Assert.Equal("Result", ToolkitApi.SheetName("  ", used));
        Assert.DoesNotContain(ToolkitApi.SheetName("x[1]*?", used), c => ":\\/?*[]".Contains(c));
    }

    [Fact]
    public void Excel_cells_keep_numbers_as_numbers_and_formulas_as_text()
    {
        JsonElement J(string json) => JsonDocument.Parse(json).RootElement;
        Assert.Equal(42.5, ToolkitApi.CellValue(J("42.5")).GetNumber());
        Assert.True(ToolkitApi.CellValue(J("true")).GetBoolean());
        Assert.True(ToolkitApi.CellValue(J("null")).IsBlank);
        var formula = ToolkitApi.CellValue(J("\"=HYPERLINK(\\\"x\\\")\""));
        Assert.True(formula.IsText); Assert.Equal("=HYPERLINK(\"x\")", formula.GetText());     // a value, never evaluated as a formula
        using var wb = new XLWorkbook(); var ws = wb.Worksheets.Add("t");
        ws.Cell(1, 1).Value = formula;
        Assert.False(ws.Cell(1, 1).HasFormula);
    }
}
