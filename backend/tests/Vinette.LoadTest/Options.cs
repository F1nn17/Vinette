using System.Globalization;

namespace Vinette.LoadTest;

/// <summary>What to run: the target, who signs in, for how long, and the limits that make the run fail.</summary>
internal sealed class RunOptions
{
    public Uri Url { get; private set; } = new("http://localhost:5080");

    public List<(string Address, string Password)> Accounts { get; } = [("alice@vinette.test", "alice-pass"), ("bob@vinette.test", "bob-pass")];

    public int Users { get; private set; } = 20;

    public TimeSpan Duration { get; private set; } = TimeSpan.FromSeconds(60);

    public TimeSpan Think { get; private set; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan RampUp { get; private set; } = TimeSpan.FromSeconds(10);

    public bool Live { get; private set; } = true;

    public string? Out { get; private set; }

    /// <summary>The run fails when more than this share of the requests fail (0.005 is half a percent).</summary>
    public double? MaxErrorRate { get; private set; }

    /// <summary>The run fails when the 95th percentile of listing a folder is slower than this many milliseconds.</summary>
    public double? MaxListP95Ms { get; private set; }

    public static RunOptions? Parse(string[] args)
    {
        var options = new RunOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (name is "-h" or "--help")
            {
                return null;
            }

            if (name == "--no-live")
            {
                options.Live = false;
                continue;
            }

            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"{name} needs a value.");
            }

            var value = args[++i];
            switch (name)
            {
                case "--url":
                    options.Url = new Uri(value);
                    break;
                case "--users":
                    options.Users = int.Parse(value, CultureInfo.InvariantCulture);
                    break;
                case "--duration":
                    options.Duration = TimeSpan.FromSeconds(double.Parse(value, CultureInfo.InvariantCulture));
                    break;
                case "--think-ms":
                    options.Think = TimeSpan.FromMilliseconds(double.Parse(value, CultureInfo.InvariantCulture));
                    break;
                case "--ramp-up":
                    options.RampUp = TimeSpan.FromSeconds(double.Parse(value, CultureInfo.InvariantCulture));
                    break;
                case "--accounts":
                    options.Accounts.Clear();
                    foreach (var pair in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var at = pair.IndexOf(':', StringComparison.Ordinal);
                        options.Accounts.Add((pair[..at], pair[(at + 1)..]));
                    }

                    break;
                case "--out":
                    options.Out = value;
                    break;
                case "--max-error-rate":
                    options.MaxErrorRate = double.Parse(value, CultureInfo.InvariantCulture);
                    break;
                case "--max-list-p95-ms":
                    options.MaxListP95Ms = double.Parse(value, CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new ArgumentException($"Unknown option {name}.");
            }
        }

        if (options.Users < 1 || options.Accounts.Count == 0 || options.Duration <= TimeSpan.Zero)
        {
            throw new ArgumentException("Users, accounts and duration must be positive.");
        }

        return options;
    }

    public const string Usage = """
        Load test of a running Vinette (ADR-0013).

          --url URL              the target (default http://localhost:5080)
          --users N              virtual users (default 20); each signs in with its own session
          --accounts a:p,b:q     mailboxes the users take turns in (default the dev mail: alice, bob)
          --duration SECONDS     length of the run after the ramp-up (default 60)
          --ramp-up SECONDS      the users start spread over this time (default 10)
          --think-ms MS          the pause of a user between two actions (default 500)
          --no-live              do not open the live channel (a WebSocket per user)
          --out FILE             write the summary as JSON
          --max-error-rate R     fail (exit 1) when more than this share of requests fail, e.g. 0.005
          --max-list-p95-ms MS   fail (exit 1) when listing a folder has a 95th percentile above this

        The target needs soft sign-in limits (many users share a few mailboxes): see docs/performance.md.
        """;
}
