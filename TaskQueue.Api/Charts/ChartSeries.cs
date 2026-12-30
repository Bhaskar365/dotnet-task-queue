using System.Globalization;
using TaskQueue.Api.Data;

namespace TaskQueue.Api.Charts;

/// <summary>
/// One category/value series, resolved from an untyped <see cref="ReportDataSet"/>.
///
/// This type exists so that the cached values written into the chart XML and the
/// rows written into the chart's embedded workbook are built from the same object.
/// They are two representations of the same numbers, in two places in the package,
/// and nothing in the file format keeps them in step - see <c>BarChartBuilder</c>.
/// Deriving both from one instance is what makes agreement structural rather than
/// something a future change has to remember.
/// </summary>
public sealed record ChartSeries(
    string CategoryColumn,
    string ValueColumn,
    IReadOnlyList<string> Categories,
    IReadOnlyList<double> Values)
{
    /// <summary>
    /// Pick a series out of a data set: the first column that holds numbers becomes
    /// the series, and the first column that does not becomes the categories.
    ///
    /// The rule is deliberately crude, because the generator does not know what the
    /// columns mean - that is the same reason <see cref="ReportDataSet"/> is untyped.
    /// A system that needs a per-report choice of axis should carry that choice in
    /// the request or the template, not grow a method per report variant.
    ///
    /// Returns null when the data cannot support a chart, which the caller must
    /// surface rather than swallow: a slide with a silently missing chart looks
    /// finished.
    /// </summary>
    public static ChartSeries? FromDataSet(ReportDataSet data, int maxPoints)
    {
        if (data.Columns.Count == 0 || data.Rows.Count == 0 || maxPoints <= 0)
        {
            return null;
        }

        var valueIndex = -1;
        var categoryIndex = -1;

        for (var c = 0; c < data.Columns.Count; c++)
        {
            var numeric = IsNumericColumn(data, c);

            if (numeric && valueIndex < 0)
            {
                valueIndex = c;
            }
            else if (!numeric && categoryIndex < 0)
            {
                categoryIndex = c;
            }
        }

        if (valueIndex < 0)
        {
            return null;
        }

        var rows = data.Rows.Take(maxPoints).ToList();

        // With no text column, the categories become 1..n. A chart with meaningful
        // bars and unlabelled axes is more useful than no chart at all.
        var categories = categoryIndex < 0
            ? rows.Select((_, i) => (i + 1).ToString(CultureInfo.InvariantCulture)).ToList()
            : rows.Select(r => Text(Value(r, categoryIndex))).ToList();

        var values = rows.Select(r => Number(Value(r, valueIndex)) ?? 0d).ToList();

        return new ChartSeries(
            CategoryColumn: categoryIndex < 0 ? "Item" : data.Columns[categoryIndex],
            ValueColumn: data.Columns[valueIndex],
            Categories: categories,
            Values: values);
    }

    /// <summary>
    /// A column counts as numeric when every value that is present parses as a
    /// number. An all-empty column is not numeric: it would plot as a flat zero
    /// series and look like real data rather than missing data.
    /// </summary>
    private static bool IsNumericColumn(ReportDataSet data, int column)
    {
        var sawValue = false;

        foreach (var row in data.Rows)
        {
            var cell = Value(row, column);

            if (cell is null or "")
            {
                continue;
            }

            if (Number(cell) is null)
            {
                return false;
            }

            sawValue = true;
        }

        return sawValue;
    }

    private static object? Value(IReadOnlyList<object?> row, int column)
        => column < row.Count ? row[column] : null;

    private static double? Number(object? value) => value switch
    {
        null => null,
        double d => d,
        decimal m => (double)m,
        float f => f,
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        string s when double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    private static string Text(object? value) => value switch
    {
        null => string.Empty,
        DateTime dt => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };
}
