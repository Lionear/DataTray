using DataTray.Core.Export;
using DataTray.Sdk.Query;

namespace DataTray.Core.Tests.Export;

public class CellValueFormatterTests
{
    [Fact]
    public void Binary_is_shown_as_hex_like_ssms()
    {
        var sid = new byte[] { 0x01, 0x05, 0x00, 0xAB, 0xFF };

        Assert.Equal("0x010500ABFF", CellValueFormatter.Format(sid));
    }

    [Fact]
    public void Empty_binary_is_0x()
    {
        Assert.Equal("0x", CellValueFormatter.Format(Array.Empty<byte>()));
    }

    [Fact]
    public void Null_and_DBNull_are_empty()
    {
        Assert.Equal("", CellValueFormatter.Format(null));
        Assert.Equal("", CellValueFormatter.Format(DBNull.Value));
    }

    [Fact]
    public void Large_binary_is_cut_for_the_grid_but_full_otherwise()
    {
        var big = new byte[1000];
        Array.Fill(big, (byte)0xAB);

        var grid = CellValueFormatter.Format(big, CellValueFormatter.GridMaxBytes);
        var full = CellValueFormatter.Format(big);

        Assert.Equal("0x" + new string('A', 2 * CellValueFormatter.GridMaxBytes).Replace("AA", "AB") + "…", grid);
        Assert.Equal(2 + 2000, full.Length);
        Assert.DoesNotContain("…", full);
    }

    [Fact]
    public void Binary_at_the_limit_is_not_cut()
    {
        var exact = new byte[CellValueFormatter.GridMaxBytes];

        Assert.DoesNotContain("…", CellValueFormatter.Format(exact, CellValueFormatter.GridMaxBytes));
    }

    [Fact]
    public void Other_arrays_are_listed_instead_of_showing_the_type_name()
    {
        Assert.Equal("[1, 2, 3]", CellValueFormatter.Format(new[] { 1, 2, 3 }));
        Assert.Equal("[a, b]", CellValueFormatter.Format(new[] { "a", "b" }));
        Assert.Equal("[0x01, 0xFF]", CellValueFormatter.Format(new[] { new byte[] { 1 }, new byte[] { 0xFF } }));
    }

    [Fact]
    public void Scalars_use_the_invariant_culture()
    {
        Assert.Equal("1.5", CellValueFormatter.Format(1.5m));
        Assert.Equal("text", CellValueFormatter.Format("text"));
        Assert.False(CellValueFormatter.NeedsFormatting("text"));
        Assert.True(CellValueFormatter.NeedsFormatting(new byte[1]));
    }

    [Fact]
    public void Exports_and_copy_use_the_hex_text()
    {
        var columns = new[] { new ResultColumn("name", typeof(string)), new ResultColumn("sid", typeof(byte[])) };
        var rows = new[] { new object?[] { "dbo", new byte[] { 0x01, 0x05 } }, new object?[] { "x", null } };

        Assert.Contains("dbo,0x0105", ResultExporter.ToCsv(columns, rows));
        Assert.Contains("dbo\t0x0105", ResultExporter.ToTsv(columns, rows, includeHeaders: false));
        Assert.Contains("\"sid\": \"0x0105\"", ResultExporter.ToJson(columns, rows));
        Assert.Contains("0x0105", ResultExporter.ToMarkdown(columns, rows));
        Assert.Contains(">0x0105</td>", ResultExporter.ToHtml(columns, rows));
    }

    [Theory]
    [InlineData("sqlserver", "0x0105")]
    [InlineData("postgres", "'\\x0105'")]
    [InlineData("mysql", "X'0105'")]
    public void Sql_literal_for_binary_is_a_real_binary_literal(string provider, string expected)
    {
        Assert.Equal(expected, SqlLiteralFormatter.Format(new byte[] { 0x01, 0x05 }, provider));
    }
}
