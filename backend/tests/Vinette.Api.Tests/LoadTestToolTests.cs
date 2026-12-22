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

    [Fact]
    public void Every_Profile_Adds_Up_To_A_Hundred_And_Names_Only_Actions_The_User_Knows()
    {
        string[] known = ["list", "open", "search", "folders", "quota", "send", "schedule", "import"];

        Assert.Equal(["mixed", "reader", "transfer", "writer"], RunOptions.Profiles.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, weights) in RunOptions.Profiles)
        {
            Assert.True(weights.Sum(w => w.Weight) == 100, $"The profile {name} does not add up to 100.");
            Assert.All(weights, w => Assert.Contains(w.Action, known));
        }
    }

    [Fact]
    public void A_Profile_And_Limits_Of_Any_Action_Are_Read_And_A_Wrong_One_Is_Refused()
    {
        var options = RunOptions.Parse(["--profile", "writer", "--max-p95", "list=500, open=800.5,live-event=2000"])!;

        Assert.Equal("writer", options.Profile);
        Assert.Equal(500, options.MaxP95Ms["list"]);
        Assert.Equal(800.5, options.MaxP95Ms["open"]);
        Assert.Equal(2000, options.MaxP95Ms["live-event"]);
        Assert.Equal("mixed", RunOptions.Parse([])!.Profile);
        _ = Assert.Throws<ArgumentException>(() => RunOptions.Parse(["--profile", "heavy"]));
        _ = Assert.Throws<ArgumentException>(() => RunOptions.Parse(["--max-p95", "list"]));
    }

    [Fact]
    public void The_Rows_That_Are_Not_Requests_Stay_Out_Of_The_Totals()
    {
        var stats = new Stats();
        stats.Record("list", 10, ok: true, failure: null);
        stats.Record("live-event", 300, ok: true, failure: null);
        stats.Record("import-busy", 0, ok: true, failure: null);

        var summary = stats.Summarize(TimeSpan.FromSeconds(1));

        Assert.Equal(1, summary.Requests);
        Assert.Contains(summary.Actions, a => a.Action == "live-event" && a.P95Ms == 300);
        Assert.Contains(summary.Actions, a => a.Action == "import-busy" && a.Requests == 1);
    }
}
