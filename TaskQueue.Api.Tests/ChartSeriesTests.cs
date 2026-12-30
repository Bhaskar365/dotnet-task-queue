using TaskQueue.Api.Charts;
using TaskQueue.Api.Data;

namespace TaskQueue.Api.Tests;

/// <summary>
/// The rule that turns an untyped data set into something plottable.
///
/// Worth testing directly rather than only through a generated deck: these are the
/// decisions that silently produce a chart of the wrong column, which is harder to
/// notice than no chart at all.
/// </summary>
public sealed class ChartSeriesTests
{
    private static ReportDataSet Data(string[] columns, params object?[][] rows)
        => new(columns, rows.Select(r => (IReadOnlyList<object?>)r).ToList());

    [Fact]
    public void Uses_the_first_numeric_column_for_values_and_the_first_text_column_for_categories()
    {
        var series = ChartSeries.FromDataSet(
            Data(["Region", "Units", "Revenue"],
                ["North", 10, 100.5],
                ["South", 20, 200.5]),
            maxPoints: 10);

        Assert.NotNull(series);
        Assert.Equal("Region", series!.CategoryColumn);
        Assert.Equal("Units", series.ValueColumn);
        Assert.Equal(["North", "South"], series.Categories);
        Assert.Equal([10d, 20d], series.Values);
    }

    [Fact]
    public void Returns_null_when_nothing_can_be_plotted()
    {
        var series = ChartSeries.FromDataSet(
            Data(["Region", "Owner"],
                ["North", "Ana"],
                ["South", "Ravi"]),
            maxPoints: 10);

        Assert.Null(series);
    }

    /// <summary>
    /// An entirely empty column would parse as numeric by default and plot as a row
    /// of zeroes, which reads as a measurement of nothing rather than the absence of
    /// a measurement.
    /// </summary>
    [Fact]
    public void An_empty_column_does_not_count_as_numeric()
    {
        var series = ChartSeries.FromDataSet(
            Data(["Region", "Pending"],
                ["North", null],
                ["South", null]),
            maxPoints: 10);

        Assert.Null(series);
    }

    [Fact]
    public void A_column_of_numeric_strings_counts_as_numeric()
    {
        var series = ChartSeries.FromDataSet(
            Data(["Region", "Revenue"],
                ["North", "100.5"],
                ["South", "200.5"]),
            maxPoints: 10);

        Assert.NotNull(series);
        Assert.Equal([100.5d, 200.5d], series!.Values);
    }

    [Fact]
    public void A_column_with_one_non_numeric_value_is_not_numeric()
    {
        var series = ChartSeries.FromDataSet(
            Data(["Region", "Revenue"],
                ["North", 100.5],
                ["South", "n/a"]),
            maxPoints: 10);

        Assert.Null(series);
    }

    [Fact]
    public void Gaps_in_an_otherwise_numeric_column_are_tolerated_and_plotted_as_zero()
    {
        var series = ChartSeries.FromDataSet(
            Data(["Region", "Revenue"],
                ["North", 100.5],
                ["South", null]),
            maxPoints: 10);

        Assert.NotNull(series);
        Assert.Equal([100.5d, 0d], series!.Values);
    }

    [Fact]
    public void Numbers_fall_back_to_ordinal_categories_when_no_text_column_exists()
    {
        var series = ChartSeries.FromDataSet(
            Data(["Units", "Revenue"],
                [10, 100.5],
                [20, 200.5]),
            maxPoints: 10);

        Assert.NotNull(series);
        Assert.Equal("Item", series!.CategoryColumn);
        Assert.Equal(["1", "2"], series.Categories);
        Assert.Equal("Units", series.ValueColumn);
    }

    [Fact]
    public void Caps_the_number_of_points()
    {
        var rows = Enumerable.Range(1, 50)
            .Select(i => new object?[] { $"R{i}", i })
            .ToArray();

        var series = ChartSeries.FromDataSet(Data(["Region", "Units"], rows), maxPoints: 8);

        Assert.NotNull(series);
        Assert.Equal(8, series!.Values.Count);
        Assert.Equal(8, series.Categories.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Rejects_a_nonsensical_cap(int maxPoints)
    {
        var series = ChartSeries.FromDataSet(
            Data(["Region", "Units"], ["North", 10]),
            maxPoints);

        Assert.Null(series);
    }

    [Fact]
    public void An_empty_data_set_produces_no_series()
    {
        Assert.Null(ChartSeries.FromDataSet(new ReportDataSet([], []), maxPoints: 10));
        Assert.Null(ChartSeries.FromDataSet(Data(["Region", "Units"]), maxPoints: 10));
    }

    /// <summary>
    /// Categories and values are read from the same rows, so they cannot end up
    /// different lengths - which would misalign every bar from its label.
    /// </summary>
    [Fact]
    public void Categories_and_values_always_have_the_same_length()
    {
        var series = ChartSeries.FromDataSet(
            Data(["Region", "Units"],
                ["North", 10],
                ["South", null],
                ["East", 30]),
            maxPoints: 10);

        Assert.NotNull(series);
        Assert.Equal(series!.Categories.Count, series.Values.Count);
    }
}
