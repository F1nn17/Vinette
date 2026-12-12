using Vinette.LoadTest;

namespace Vinette.Api.Tests;

/// <summary>The arithmetic and the arguments of the load test program (ADR-0013): a wrong percentile would make every measurement lie.</summary>
public sealed class LoadTestToolTests
{
    [Theory]
    [InlineData(0.50, 5)]
    [InlineData(0.95, 10)]
    [InlineData(0.99, 10)]
    [InlineData(0.10, 1)]
    [InlineData(1.0, 10)]
    public void A_Percentile_Is_The_Nearest_Rank(double share, double expected)
    {
        double[] sorted = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

        Assert.Equal(expected, Stats.Percentile(sorted, share));
    }

    [Fact]
    public void A_Percentile_Of_Nothing_Is_Zero_And_Of_One_Time_That_Time()
    {
        Assert.Equal(0, Stats.Percentile([], 0.95));
        Assert.Equal(42, Stats.Percentile([42], 0.5));
    }

    [Fact]
    public void The_Summary_Counts_Requests_Failures_And_The_Error_Rate_By_Action()
    {
        var stats = new Stats();
        for (var i = 1; i <= 20; i++)
        {
            stats.Record("list", i, ok: i != 7, failure: i == 7 ? "503" : null);
        }

        stats.Record("open", 5, ok: true, failure: null);
        var summary = stats.Summarize(TimeSpan.FromSeconds(10));

        Assert.Equal(21, summary.Requests);
        Assert.Equal(1, summary.Failed);
        Assert.Equal(1.0 / 21, summary.ErrorRate, 6);
        Assert.Equal(2.1, summary.RequestsPerSecond);
        var list = Assert.Single(summary.Actions, a => a.Action == "list");
        Assert.Equal(20, list.Requests);
        Assert.Equal(1, list.Failed);
        Assert.Equal(19, list.P95Ms);
        Assert.Equal(1, summary.Failures["list: 503"]);
    }

    [Fact]
    public void The_Arguments_Are_Read_And_A_Wrong_One_Is_Refused()
    {
        var options = RunOptions.Parse(["--url", "http://example.test:8080", "--users", "50", "--duration", "30", "--accounts", "a@x.test:p1,b@x.test:p:2", "--no-live", "--max-error-rate", "0.01"])!;

        Assert.Equal("http://example.test:8080/", options.Url.ToString());
        Assert.Equal(50, options.Users);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Duration);
        Assert.Equal([("a@x.test", "p1"), ("b@x.test", "p:2")], options.Accounts);
        Assert.False(options.Live);
        Assert.Equal(0.01, options.MaxErrorRate);
        Assert.Null(RunOptions.Parse(["--help"]));
        _ = Assert.Throws<ArgumentException>(() => RunOptions.Parse(["--nope", "1"]));
        _ = Assert.Throws<ArgumentException>(() => RunOptions.Parse(["--users"]));
        _ = Assert.Throws<ArgumentException>(() => RunOptions.Parse(["--users", "0"]));
    }
}
