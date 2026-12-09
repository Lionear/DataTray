using System.Globalization;
using System.Text;

namespace DataTray.Core.Export;

/// <summary>
/// The one place a result-set cell becomes text for copy, export and the cell detail window. Anything
/// that used to go through <c>ToString()</c> and fell back to a type name (<c>System.Byte[]</c>) lands
/// here instead: binary values render as SSMS does (<c>0x…</c>), other arrays as a bracketed list.
/// </summary>
public static class CellValueFormatter
{
    /// <summary>Bytes shown in the grid before a binary value is cut off with an ellipsis.</summary>
    public const int GridMaxBytes = 64;

    /// <summary>Full text for a value; null and <see cref="DBNull"/> give an empty string.</summary>
    public static string Format(object? value) => Format(value, maxBytes: null);

    /// <summary>
    /// Like <see cref="Format(object?)"/>, but a binary value longer than <paramref name="maxBytes"/> is cut
    /// to that many bytes plus <c>…</c> — for the grid, where a megabyte of hex would stall layout.
    /// </summary>
    public static string Format(object? value, int? maxBytes)
    {
        switch (value)
        {
            case null or DBNull:
                return string.Empty;
            case byte[] bytes:
                return FormatBinary(bytes, maxBytes);
            case Array array:
                var sb = new StringBuilder("[");
                var first = true;
                foreach (var item in array)
                {
                    sb.Append(first ? "" : ", ").Append(Format(item, maxBytes));
                    first = false;
                }

                return sb.Append(']').ToString();
            default:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }

    /// <summary>True when the default <c>ToString()</c> would print a type name rather than the value.</summary>
    public static bool NeedsFormatting(object? value) => value is Array;

    private static string FormatBinary(byte[] bytes, int? maxBytes)
    {
        if (maxBytes is { } max && bytes.Length > max)
        {
            return "0x" + Convert.ToHexString(bytes, 0, max) + "…";
        }

        return "0x" + Convert.ToHexString(bytes);
    }
}
