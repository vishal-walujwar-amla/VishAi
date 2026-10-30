using ReportScheduler.Services.Monitoring.Audit;

namespace ReportScheduler.Tests;

/// <summary>
/// The fixtures are REAL log records: two rows deleted from a table with 29 columns of every common type, captured with sys.fn_dblog on SQL Server 2019
/// together with the column layout from sys.system_internals_partition_columns. No database is needed to run these.
/// </summary>
public class RowDecoderTests
{
    // dbo.AllTypes row Id = 1: every column filled.
    private const string Row1 =
        "300098000100000001C8D4FE001A7118020000000115CD5B07007B0000000000000001D20A3F4EEEE073C3F60FE98E01000000FFFFFFFFFFFFFF7F00000080112D4454FB210940000020409905EF002AB1000067032AB185460B53BD1C03078CA3927953BD1C0385460B28763185460B4A0199BCEEA00B9CF84EBB6D6BB9BD380A11616220202020780079007A002000DEADBEEF4D0000001D00040000000400B300CF00D100EF0068656C6C6F20776F726C6455006E00690063006F00640065002000E20053011C202000C300B100010269006E002D0072006F00770020006D006100780020007400650078007400";
    // dbo.AllTypes row Id = 2: only Id and Flag set, everything else NULL.
    private const string Row2 =
        "10009800020000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000460B53BD1C03078CA3927953BD1C0385C0C338461C020000FEFFFFFFFFFFFFFF60C1FD441C020000C02A24451C02000000000000000000000000BEEF000000001D00FCFFFF1F";

    // (id, name, system_type_id, max_length, precision, scale, leaf_offset, leaf_bit_position, leaf_null_bit)
    private static readonly ColumnMeta[] AllTypes =
    {
        M(1, "Id", 56, 4, 10, 0, 4, 0, 1), M(2, "Flag", 104, 1, 1, 0, 8, 0, 2), M(3, "Flag2", 104, 1, 1, 0, 8, 1, 3), M(4, "Tiny", 48, 1, 3, 0, 9, 0, 4),
        M(5, "Small", 52, 2, 5, 0, 10, 0, 5), M(6, "Big", 127, 8, 19, 0, 12, 0, 6), M(7, "Dec92", 106, 5, 9, 2, 20, 0, 7), M(8, "Dec185", 106, 9, 18, 5, 25, 0, 8),
        M(9, "Dec3810", 108, 17, 38, 10, 34, 0, 9), M(10, "Mon", 60, 8, 19, 4, 51, 0, 10), M(11, "SMon", 122, 4, 10, 4, 59, 0, 11), M(12, "Fl", 62, 8, 53, 0, 63, 0, 12),
        M(13, "Re", 59, 4, 24, 0, 71, 0, 13), M(14, "Dt", 61, 8, 23, 3, 75, 0, 14), M(15, "SDt", 58, 4, 16, 0, 83, 0, 15), M(16, "D", 40, 3, 10, 0, 87, 0, 16),
        M(17, "T3", 41, 4, 12, 3, 90, 0, 17), M(18, "T7", 41, 5, 16, 7, 94, 0, 18), M(19, "Dt2", 42, 7, 23, 3, 99, 0, 19), M(20, "Dto", 43, 8, 29, 2, 106, 0, 20),
        M(21, "Gid", 36, 16, 0, 0, 114, 0, 21), M(22, "Ch", 175, 6, 0, 0, 130, 0, 22), M(23, "NCh", 239, 8, 0, 0, 136, 0, 23), M(24, "VCh", 167, 30, 0, 0, -1, 0, 24),
        M(25, "NVCh", 231, 80, 0, 0, -2, 0, 25), M(26, "Bin", 173, 4, 0, 0, 144, 0, 26), M(27, "VBin", 165, 20, 0, 0, -3, 0, 27), M(28, "VMax", 231, -1, 0, 0, -4, 0, 28),
        M(29, "Tail", 56, 4, 10, 0, 148, 0, 29),
    };

    private static ColumnMeta M(int id, string name, int type, int len, int prec, int scale, int off, int bit, int nul) => new(id, name, type, len, prec, scale, off, bit, nul, 1252);

    private static Dictionary<string, string?> Decode(string hex, out string? problem) =>
        RowDecoder.Decode(Convert.FromHexString(hex), AllTypes, out problem).ToDictionary(v => v.Name, v => v.Value);

    [Fact]
    public void Every_common_type_decodes_to_the_value_that_was_inserted()
    {
        var v = Decode(Row1, out var problem);
        Assert.Null(problem);
        Assert.Equal("1", v["Id"]); Assert.Equal("1", v["Flag"]); Assert.Null(v["Flag2"]);
        Assert.Equal("200", v["Tiny"]); Assert.Equal("-300", v["Small"]); Assert.Equal("9000000000", v["Big"]); Assert.Equal("77", v["Tail"]);
        Assert.Equal("1234567.89", v["Dec92"]); Assert.Equal("-0.00123", v["Dec185"]); Assert.Equal("12345678901234567890.1234567890", v["Dec3810"]);
        Assert.Equal("922337203685477.5807", v["Mon"]); Assert.Equal("-214748.3648", v["SMon"]);
        Assert.Equal("3.14159265358979", v["Fl"]); Assert.Equal("2.5", v["Re"]);
        Assert.Equal("2024-03-05 14:30:15.123", v["Dt"]); Assert.Equal("2024-03-05 14:31", v["SDt"]); Assert.Equal("2024-03-05", v["D"]);
        Assert.Equal("14:30:15.123", v["T3"]); Assert.Equal("14:30:15.1234567", v["T7"]);
        Assert.Equal("2024-03-05 14:30:15.123", v["Dt2"]); Assert.Equal("2024-03-05 14:30:15.12 +05:30", v["Dto"]);
        Assert.Equal("A0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11", v["Gid"]);
        Assert.Equal("ab", v["Ch"]); Assert.Equal("xyz", v["NCh"]); Assert.Equal("hello world", v["VCh"]); 
        // The fixture was inserted from a script that sqlcmd read as ANSI, so these are the UTF-16 code units really stored in the row (â œ “ space Ã ±).
        Assert.Equal("Unicode âœ“ Ã±", v["NVCh"]);
        Assert.Equal("0xDEADBEEF", v["Bin"]); Assert.Equal("0x0102", v["VBin"]); Assert.Equal("in-row max text", v["VMax"]);
    }

    [Fact]
    public void Null_columns_are_null_even_though_fixed_space_holds_leftover_bytes()
    {
        var v = Decode(Row2, out var problem);
        Assert.Null(problem);
        Assert.Equal("2", v["Id"]); Assert.Equal("0", v["Flag"]);
        foreach (var (name, value) in v.Where(kv => kv.Key is not ("Id" or "Flag"))) Assert.True(value is null, $"{name} should be NULL but was '{value}'");
    }

    [Fact]
    public void A_column_added_after_the_row_was_written_reads_as_null()
    {
        // The row records 29 columns; a 30th column that came later has a null-bit beyond the stored count.
        var cols = AllTypes.Append(M(30, "Added", 56, 4, 10, 0, 152, 0, 30)).ToArray();
        var v = RowDecoder.Decode(Convert.FromHexString(Row1), cols, out var problem).ToDictionary(x => x.Name, x => x.Value);
        Assert.Null(problem); Assert.Null(v["Added"]); Assert.Equal("77", v["Tail"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("3000")]
    [InlineData("300098000100")]                                     // fixed-data length points past the end
    [InlineData("3000FFFF0100000000000000")]                         // absurd fixed length
    public void Broken_or_truncated_records_are_reported_not_thrown(string hex)
    {
        var values = RowDecoder.Decode(Convert.FromHexString(hex), AllTypes, out var problem);
        Assert.NotNull(problem);
        Assert.Empty(values);
    }

    [Fact]
    public void Index_and_forwarded_records_are_not_misread_as_rows()
    {
        var bytes = Convert.FromHexString(Row1);
        bytes[0] = (byte)(bytes[0] | 0x06);                          // record type bits: not a primary record
        RowDecoder.Decode(bytes, AllTypes, out var problem);
        Assert.Contains("Not a primary", problem);
    }

    [Fact]
    public void Corrupt_variable_offsets_do_not_throw()
    {
        var bytes = Convert.FromHexString(Row1);
        var varCountPos = bytes.Length - 1;                          // make the offsets nonsense by truncating the record
        var truncated = bytes[..(varCountPos - 60)];
        var values = RowDecoder.Decode(truncated, AllTypes, out var problem);
        Assert.True(problem is not null || values.Count == AllTypes.Length);
    }

    [Fact]
    public void Off_row_large_values_are_flagged_instead_of_guessed()
    {
        var bytes = Convert.FromHexString(Row1);
        // Set the high bit of the VMax end offset (the 4th variable column): the engine's marker for a complex / off-row column.
        var nullStart = 0x98 + 2; var varCountPos = nullStart + 4;
        var endPos = varCountPos + 2 + 3 * 2;
        bytes[endPos + 1] |= 0x80;
        var v = RowDecoder.Decode(bytes, AllTypes, out _).ToDictionary(x => x.Name, x => x.Value);
        Assert.Contains("off-row", v["VMax"]);
        Assert.Equal("hello world", v["VCh"]);                       // neighbours are unaffected
    }
}
