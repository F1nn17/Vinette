namespace Vinette.Core.Calendar;

/// <summary>
/// The steps the expansion of repeating events may take in all for one request. A series takes at most 200 000 steps and a file holds up to 500 events,
/// so without a shared budget a handful of hostile events could keep the server busy for minutes. When the budget is spent, <see cref="ICalCodec.Expand"/>
/// stops opening series; what has been found so far is returned and <see cref="Exhausted"/> is set.
/// </summary>
public sealed class ExpansionBudget(long steps)
{
    /// <summary>The default budget of one calendar request.</summary>
    public const long DefaultSteps = 2_000_000;

    private long remaining = steps;

    /// <summary>Whether a series was cut short because the budget ran out.</summary>
    public bool Exhausted { get; private set; }

    /// <summary>The steps still left.</summary>
    public long Remaining => remaining;

    /// <summary>Takes one step; false when there are none left.</summary>
    public bool Spend()
    {
        if (remaining <= 0)
        {
            Exhausted = true;
            return false;
        }

        remaining--;
        return true;
    }
}
