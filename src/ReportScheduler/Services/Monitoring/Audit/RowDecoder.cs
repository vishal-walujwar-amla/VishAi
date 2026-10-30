using System.Globalization;
using System.Text;

namespace ReportScheduler.Services.Monitoring.Audit;

/// <summary>
/// One column of a table as the storage engine lays it out (from sys.system_internals_partition_columns + sys.columns).
/// <see cref="LeafOffset"/> is the absolute byte offset inside the record for fixed-length columns, or a negative ordinal (-1, -2 ...) for variable-length ones.
/// </summary>
public sealed record ColumnMeta(
    int ColumnId, string Name, int SystemTypeId, int MaxLength, int Precision, int Scale,
    int LeafOffset, int LeafBitPosition, int LeafNullBit, int CodePage);

public sealed record DecodedValue(string Name, string? Value);

/// <summary>
/// Turns the raw bytes of a deleted / inserted row (taken from the transaction log) back into column values, using the table's current column layout.
/// Handles the classic FIXED-VAR record format used by uncompressed heaps and clustered indexes. Row/page-compressed tables, sparse columns and off-row LOBs are
/// reported honestly instead of guessed.
/// </summary>
public static class RowDecoder
{
    static RowDecoder()
    {
        // Needed for code pages other than UTF-8/Latin1 (for example 1252 collations are fine, 936/932/1250 need the provider).
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { /* already registered */ }
    }

    private static readonly DateTime Dt1900 = new(1900, 1, 1);
    private static readonly DateTime Dt0001 = new(1, 1, 1);

    /// <summary>Decodes one record. <paramref name="problem"/> is set when the record could not be (fully) interpreted.</summary>
    public static List<DecodedValue> Decode(byte[] row, IReadOnlyList<ColumnMeta> columns, out string? problem)
    {
        problem = null;
        var result = new List<DecodedValue>(columns.Count);
        if (row is null || row.Length < 6) { problem = "The log record is too short to be a table row."; return result; }

        var status = row[0];
        if (((status >> 1) & 0x7) != 0) { problem = "Not a primary data record (forwarded / ghost / index record), so it was not decoded."; return result; }
        var hasVarColumns = (status & 0x20) != 0;
        int fixedEnd = BitConverter.ToUInt16(row, 2);
        if (fixedEnd < 4 || fixedEnd + 2 > row.Length) { problem = "Unexpected row layout (fixed-data length is out of range)."; return result; }

        int columnCount = BitConverter.ToUInt16(row, fixedEnd);
        var nullStart = fixedEnd + 2;
        var nullBytes = (columnCount + 7) / 8;
        var varCountPos = nullStart + nullBytes;

        var varEnds = Array.Empty<int>();
        var varDataStart = varCountPos;
        if (hasVarColumns && varCountPos + 2 <= row.Length)
        {
            int varCount = BitConverter.ToUInt16(row, varCountPos);
            if (varCountPos + 2 + varCount * 2 > row.Length) { problem = "Unexpected row layout (variable-length offsets are out of range)."; return result; }
            varEnds = new int[varCount];
            for (var i = 0; i < varCount; i++) varEnds[i] = BitConverter.ToUInt16(row, varCountPos + 2 + i * 2);
            varDataStart = varCountPos + 2 + varCount * 2;
        }

        foreach (var c in columns.OrderBy(x => x.ColumnId))
        {
            string? value;
            try { value = ReadColumn(row, c, columnCount, nullStart, varEnds, varDataStart); }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or FormatException)
            {
                value = "(could not decode)";
                problem ??= $"Column '{c.Name}' could not be decoded; the table may have been altered after the row was written.";
            }
            result.Add(new DecodedValue(c.Name, value));
        }
        return result;
    }

    private static string? ReadColumn(byte[] row, ColumnMeta c, int columnCount, int nullStart, int[] varEnds, int varDataStart)
    {
        // Null bitmap: 1-based position; a column added after this row was written is simply absent (reads as NULL).
        if (c.LeafNullBit > columnCount) return null;
        if (c.LeafNullBit >= 1 && ((row[nullStart + (c.LeafNullBit - 1) / 8] >> ((c.LeafNullBit - 1) % 8)) & 1) == 1) return null;

        if (c.LeafOffset < 0)   // variable length
        {
            var idx = -c.LeafOffset;
            if (idx > varEnds.Length) return null;
            var start = idx == 1 ? varDataStart : varEnds[idx - 2] & 0x7FFF;
            var endRaw = varEnds[idx - 1];
            var end = endRaw & 0x7FFF;
            if ((endRaw & 0x8000) != 0) return "(off-row / large value, not decoded)";
            if (end < start || end > row.Length) throw new ArgumentException("bad variable-length offsets");
            return ConvertVariable(row, start, end - start, c);
        }

        return ConvertFixed(row, c);
    }

    private static string? ConvertVariable(byte[] row, int start, int length, ColumnMeta c)
    {
        switch (c.SystemTypeId)
        {
            case 167: return GetEncoding(c.CodePage).GetString(row, start, length);            // varchar
            case 231: return Encoding.Unicode.GetString(row, start, length);                   // nvarchar / sysname
            case 165: return Hex(row, start, length);                                          // varbinary
            case 241: return "(xml)";
            case 35 or 99 or 34: return "(text / ntext / image, not decoded)";
            case 98: return "(sql_variant, not decoded)";
            default: return Hex(row, start, length);                                           // CLR types, hierarchyid, geography ...
        }
    }

    private static string? ConvertFixed(byte[] row, ColumnMeta c)
    {
        var o = c.LeafOffset;
        switch (c.SystemTypeId)
        {
            case 56: return BitConverter.ToInt32(row, o).ToString(CultureInfo.InvariantCulture);
            case 127: return BitConverter.ToInt64(row, o).ToString(CultureInfo.InvariantCulture);
            case 52: return BitConverter.ToInt16(row, o).ToString(CultureInfo.InvariantCulture);
            case 48: return row[o].ToString(CultureInfo.InvariantCulture);
            case 104: return ((row[o] >> c.LeafBitPosition) & 1) == 1 ? "1" : "0";
            case 62: return BitConverter.ToDouble(row, o).ToString("R", CultureInfo.InvariantCulture);
            case 59: return BitConverter.ToSingle(row, o).ToString("R", CultureInfo.InvariantCulture);
            case 60: return FormatScaled(BitConverter.ToInt64(row, o), 4);                         // money
            case 122: return FormatScaled(BitConverter.ToInt32(row, o), 4);                        // smallmoney
            case 106 or 108: return DecodeDecimal(row, o, c.Precision, c.Scale);
            case 61:                                                                               // datetime
            {
                var ticks = BitConverter.ToUInt32(row, o);
                var days = BitConverter.ToInt32(row, o + 4);
                var ms = (long)Math.Round(ticks * 10.0 / 3.0);
                return Dt1900.AddDays(days).AddMilliseconds(ms).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            }
            case 58:                                                                               // smalldatetime
                return Dt1900.AddDays(BitConverter.ToUInt16(row, o + 2)).AddMinutes(BitConverter.ToUInt16(row, o)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            case 40: return Dt0001.AddDays(Le(row, o, 3)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case 41: return (Dt0001 + TimeOf(row, o, c.Scale)).ToString(TimeFormat(c.Scale), CultureInfo.InvariantCulture);
            case 42:                                                                               // datetime2
            {
                var n = TimeBytes(c.Scale);
                var time = TimeOf(row, o, c.Scale);
                var date = Dt0001.AddDays(Le(row, o + n, 3));
                return (date + time).ToString("yyyy-MM-dd " + TimeFormat(c.Scale), CultureInfo.InvariantCulture);
            }
            case 43:                                                                               // datetimeoffset (stored as UTC + offset minutes)
            {
                var n = TimeBytes(c.Scale);
                var utc = Dt0001.AddDays(Le(row, o + n, 3)) + TimeOf(row, o, c.Scale);
                var offset = TimeSpan.FromMinutes(BitConverter.ToInt16(row, o + n + 3));
                var local = new DateTimeOffset(DateTime.SpecifyKind(utc + offset, DateTimeKind.Unspecified), offset);
                return local.ToString("yyyy-MM-dd " + TimeFormat(c.Scale) + " zzz", CultureInfo.InvariantCulture);
            }
            case 36: return new Guid(row.AsSpan(o, 16)).ToString().ToUpperInvariant();
            case 175: return GetEncoding(c.CodePage).GetString(row, o, c.MaxLength).TrimEnd(' ');  // char
            case 239: return Encoding.Unicode.GetString(row, o, c.MaxLength).TrimEnd(' ');         // nchar
            case 173: return Hex(row, o, c.MaxLength);                                             // binary
            case 189: return Hex(row, o, 8);                                                       // timestamp / rowversion
            default: return Hex(row, o, Math.Max(0, Math.Min(c.MaxLength, row.Length - o)));
        }
    }

    private static string DecodeDecimal(byte[] row, int o, int precision, int scale)
    {
        var size = precision <= 9 ? 5 : precision <= 19 ? 9 : precision <= 28 ? 13 : 17;
        var positive = row[o] == 1;
        System.Numerics.BigInteger value = new(row.AsSpan(o + 1, size - 1), isUnsigned: true);
        if (!positive) value = -value;
        return FormatBig(value, scale);
    }

    private static string FormatBig(System.Numerics.BigInteger value, int scale)
    {
        var neg = value.Sign < 0;
        var digits = System.Numerics.BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture);
        if (scale > 0)
        {
            digits = digits.PadLeft(scale + 1, '0');
            digits = digits[..^scale] + "." + digits[^scale..];
        }
        return (neg ? "-" : "") + digits;
    }

    private static string FormatScaled(long value, int scale) => FormatBig(value, scale);

    private static int TimeBytes(int scale) => scale <= 2 ? 3 : scale <= 4 ? 4 : 5;

    private static TimeSpan TimeOf(byte[] row, int o, int scale)
    {
        var units = Le(row, o, TimeBytes(scale));                       // units of 10^-scale seconds
        var ticks = units;
        for (var i = scale; i < 7; i++) ticks *= 10;                    // to 100 ns ticks
        for (var i = 7; i < scale; i++) ticks /= 10;
        return new TimeSpan(ticks);
    }

    private static string TimeFormat(int scale) => scale <= 0 ? "HH:mm:ss" : "HH:mm:ss." + new string('f', Math.Min(scale, 7));

    private static long Le(byte[] b, int o, int n)
    {
        long v = 0;
        for (var i = n - 1; i >= 0; i--) v = (v << 8) | b[o + i];
        return v;
    }

    private static string Hex(byte[] b, int o, int n)
    {
        if (n <= 0) return "0x";
        var shown = Math.Min(n, 64);
        return "0x" + Convert.ToHexString(b, o, shown) + (n > shown ? $"… ({n} bytes)" : "");
    }

    private static Encoding GetEncoding(int codePage)
    {
        try { return Encoding.GetEncoding(codePage > 0 ? codePage : 1252); }
        catch (ArgumentException) { return Encoding.Latin1; }
    }
}
