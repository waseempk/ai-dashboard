using System.Globalization;
using System.Text;
using AIDashboards.Core;

namespace AIDashboards.Web.Services;

public static class Csv
{
    // Excel runs a cell that starts with one of these, also in the wide forms of Asian keyboards.
    private const string Formula = "=+-@\t\r\n＝＋－＠";

    /// <summary>For Excel and others: UTF-8 with its mark, commas, and numbers with a point whatever the computer's language.</summary>
    public static byte[] Write(DetailRows rows)
    {
        var text = new StringBuilder();
        text.AppendJoin(',', rows.Columns.Select(c => Cell(c))).Append("\r\n");
        foreach (var row in rows.Rows) text.AppendJoin(',', row.Select(Cell)).Append("\r\n");
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text.ToString())];
    }

    private static string Cell(object? value)
    {
        // Only text can hold a formula. A negative number stays a number.
        if (value is not string text) return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (text.Length > 0 && Formula.Contains(text[0])) text = "'" + text;
        return text.AsSpan().IndexOfAny(",;\"\r\n\t'") < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";
    }

    /// <summary>A file name any system accepts, made from the title of a card.</summary>
    public static string FileName(string title, DateOnly day, bool cut)
    {
        var name = string.Join('-', new string(title.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (name.Length > 60) name = name[..60];
        return $"{(name.Length > 0 ? name : "card")}-{day:yyyy-MM-dd}{(cut ? "-cut" : "")}.csv";
    }
}
