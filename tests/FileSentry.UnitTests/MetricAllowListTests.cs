using System.Text.RegularExpressions;
using FileSentry.Api.Infrastructure.Telemetry;

namespace FileSentry.UnitTests;

public sealed partial class MetricAllowListTests
{
    // The first cell of a table row is the metric, and the third one names its attributes.
    [Fact]
    public void EachAllowedMetricIsDocumentedWithItsAttributes()
    {
        Dictionary<string, string[]> documented = File.ReadLines(DocumentPath())
            .Select(line => line.Split('|'))
            .Where(cells => cells.Length > 4 && CodeSpan().IsMatch(cells[1]))
            .ToDictionary(
                cells => CodeSpan().Match(cells[1]).Groups[1].Value,
                cells => CodeSpan().Matches(cells[3]).Select(match => match.Groups[1].Value).ToArray());

        Assert.All(MetricAllowList.Metrics, metric =>
        {
            Assert.True(documented.TryGetValue(metric.Name, out string[]? attributes), metric.Name);
            Assert.Equal(attributes, metric.Attributes);
        });
    }

    [Fact]
    public void EachMetricIsListedOnce()
    {
        Assert.Equal(
            MetricAllowList.Metrics.Count,
            MetricAllowList.Metrics.DistinctBy(metric => (metric.Meter, metric.Name)).Count());
    }

    private static string DocumentPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
            directory is not null;
            directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "docs", "metrics.md");
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("docs/metrics.md was not found.");
    }

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex CodeSpan();
}
