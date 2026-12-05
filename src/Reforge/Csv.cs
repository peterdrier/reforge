using System.Globalization;

namespace Reforge;

/// <summary>
/// Cell formatting for every CSV reforge writes. Numbers go through the invariant culture: a
/// comma decimal separator would split one cell into two and shift every later column, and a
/// grouping separator would do the same to an integer. Null is an empty cell.
/// </summary>
internal static class Csv
{
    public static string Cell(int v) => v.ToString(CultureInfo.InvariantCulture);
    public static string Cell(int? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "";
    public static string Cell(double v, string format) => v.ToString(format, CultureInfo.InvariantCulture);
    public static string Cell(double? v, string format) => v?.ToString(format, CultureInfo.InvariantCulture) ?? "";
    public static string Cell(bool v) => v ? "true" : "false";

    public static string Escape(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }
}
