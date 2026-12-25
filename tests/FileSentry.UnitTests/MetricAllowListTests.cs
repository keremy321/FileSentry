using System.Text.RegularExpressions;
using FileSentry.Api.Infrastructure.Telemetry;

namespace FileSentry.UnitTests;

public sealed partial class MetricAllowListTests
{
    [Fact]
    public void EachAllowedMetricIsDocumentedWithItsAttributes()
    {
        Dictionary<string, string[]> documented = DocumentedMetrics()
            .ToDictionary(metric => metric.Name, metric => metric.Attributes);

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

    // Prometheus never complains about a metric that does not exist. The alert would just stay silent.
    [Fact]
    public void AlertRulesUseOnlyDocumentedMetricsAttributesAndValues()
    {
        string rules = Template().Replace(
            File.ReadAllText(RepositoryFile("deploy", "prometheus", "alerts.yml")), string.Empty);
        Dictionary<string, string[]> metrics = DocumentedMetrics().ToDictionary(
            metric => PrometheusName(metric.Name, metric.TypeAndUnit),
            metric => metric.Attributes.Select(attribute => attribute.Replace('.', '_')).ToArray());
        string[] attributes = [.. metrics.Values.SelectMany(names => names).Distinct()];
        string[] values = [.. CodeSpan().Matches(File.ReadAllText(RepositoryFile("docs", "metrics.md")))
            .Select(match => match.Groups[1].Value)];

        string[] names = [.. RuleName().Matches(rules).Select(match => match.Value).Distinct()];
        Assert.NotEmpty(names);
        Assert.All(names, name => Assert.True(metrics.ContainsKey(name) || attributes.Contains(name), name));

        MatchCollection selectors = RuleSelector().Matches(rules);
        Assert.Equal(rules.Count(character => character == '{'), selectors.Count);
        Assert.All(selectors, selector =>
        {
            Assert.Contains(selector.Groups[2].Value, metrics[selector.Groups[1].Value]);
            Assert.All(selector.Groups[3].Value.Split('|'), value => Assert.Contains(value, values));
        });
    }

    // The first cell of a table row is the metric, the second its type and unit, and the third one
    // names its attributes.
    private static IEnumerable<(string Name, string TypeAndUnit, string[] Attributes)> DocumentedMetrics() =>
        File.ReadLines(RepositoryFile("docs", "metrics.md"))
            .Select(line => line.Split('|'))
            .Where(cells => cells.Length > 4 && CodeSpan().IsMatch(cells[1]))
            .Select(cells => (
                CodeSpan().Match(cells[1]).Groups[1].Value,
                cells[2],
                CodeSpan().Matches(cells[3]).Select(match => match.Groups[1].Value).ToArray()));

    // How Prometheus names a metric that it receives. scripts/test-monitoring.sh checks the real names.
    private static string PrometheusName(string name, string typeAndUnit) =>
        name.Replace('.', '_')
        + (typeAndUnit.Contains("`s`") ? "_seconds" : typeAndUnit.Contains("`By`") ? "_bytes" : "")
        + (typeAndUnit.Contains(" Counter") ? "_total" : "");

    private static string RepositoryFile(params string[] names)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
            directory is not null;
            directory = directory.Parent)
        {
            string path = Path.Combine([directory.FullName, .. names]);
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException($"{Path.Combine(names)} was not found.");
    }

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"\{\{.*?\}\}")]
    private static partial Regex Template();

    [GeneratedRegex(@"\bfilesentry_\w+")]
    private static partial Regex RuleName();

    [GeneratedRegex("""(\w+)\{(\w+)[=!~]+"([^"]*)"\}""")]
    private static partial Regex RuleSelector();
}
