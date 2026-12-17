namespace Vinette.Core.Filters;

/// <summary>What a condition looks at.</summary>
public enum FilterField
{
    /// <summary>The From header.</summary>
    From,

    /// <summary>The To and Cc headers.</summary>
    To,

    /// <summary>The Subject header.</summary>
    Subject,

    /// <summary>Another header, named by <see cref="FilterCondition.Header"/>.</summary>
    Header,
}

/// <summary>How the text of a condition is compared with the header (without regard to case).</summary>
public enum FilterOperator
{
    Contains,
    NotContains,
    Is,
    NotIs,
    StartsWith,
    EndsWith,
}

/// <summary>What a rule does with a message.</summary>
public enum FilterActionType
{
    /// <summary>Puts the message into the folder <see cref="FilterAction.Value"/> (a path as the mail server names it).</summary>
    MoveTo,

    /// <summary>Marks the message as read.</summary>
    MarkRead,

    /// <summary>Flags the message.</summary>
    Flag,

    /// <summary>Sends a copy to the address <see cref="FilterAction.Value"/>.</summary>
    ForwardCopy,

    /// <summary>Refuses the message with the reason <see cref="FilterAction.Value"/> (the sender is told).</summary>
    Reject,

    /// <summary>Throws the message away.</summary>
    Discard,
}

/// <summary>One test of a rule.</summary>
/// <param name="Field">What is looked at.</param>
/// <param name="Header">The header name, for <see cref="FilterField.Header"/> only.</param>
/// <param name="Operator">How it is compared.</param>
/// <param name="Value">The text to compare with.</param>
public sealed record FilterCondition(FilterField Field, string? Header, FilterOperator Operator, string Value);

/// <summary>One thing a rule does.</summary>
/// <param name="Type">What it does.</param>
/// <param name="Value">The folder, the address or the reason, where the type needs one.</param>
public sealed record FilterAction(FilterActionType Type, string? Value);

/// <summary>A rule: when the conditions hold, the actions are done.</summary>
/// <param name="Name">What the user calls it.</param>
/// <param name="Enabled">A rule that is off stays in the list and is not run.</param>
/// <param name="MatchAll">All conditions must hold (and), or any one (or).</param>
/// <param name="Conditions">The tests (at least one).</param>
/// <param name="Actions">The actions (at least one).</param>
/// <param name="Stop">No later rule is run for a message this rule took.</param>
public sealed record FilterRule(string Name, bool Enabled, bool MatchAll, IReadOnlyList<FilterCondition> Conditions, IReadOnlyList<FilterAction> Actions, bool Stop);

/// <summary>An automatic answer to the people who write while the user is away.</summary>
/// <param name="Enabled">Whether it is on.</param>
/// <param name="Subject">The subject of the answer; empty keeps "Auto: " and the subject of the message.</param>
/// <param name="Text">The text of the answer.</param>
/// <param name="Days">An answer goes to one sender at most once in so many days (1-30).</param>
/// <param name="StartsAt">From when it answers (an instant); absent means from now on.</param>
/// <param name="EndsAt">Until when it answers (an instant); absent means until it is turned off.</param>
public sealed record Vacation(bool Enabled, string Subject, string Text, int Days, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt);

/// <summary>Sending every incoming message on to another address.</summary>
/// <param name="Enabled">Whether it is on.</param>
/// <param name="Address">Where the mail goes.</param>
/// <param name="KeepCopy">Whether the message also stays in this mailbox.</param>
public sealed record Forwarding(bool Enabled, string Address, bool KeepCopy);

/// <summary>Everything Vinette keeps in the mailbox's script: rules, the automatic answer and the forwarding.</summary>
public sealed record FilterSettings(IReadOnlyList<FilterRule> Rules, Vacation Vacation, Forwarding Forwarding)
{
    public static FilterSettings Empty { get; } = new([], new Vacation(false, string.Empty, string.Empty, 7, null, null), new Forwarding(false, string.Empty, true));
}

/// <summary>What the mailbox has on the server.</summary>
/// <param name="Foreign">When the server has a script that Vinette did not write (or that was changed by hand): its name and text. It is shown and left alone.</param>
/// <param name="Settings">What Vinette manages; <see cref="FilterSettings.Empty"/> when there is nothing, and when the script is foreign.</param>
public sealed record FiltersState(FilterSettings Settings, ForeignScript? Foreign);

/// <summary>A script on the server that is not Vinette's.</summary>
/// <param name="Name">The script's name on the server.</param>
/// <param name="Text">Its text (cut at <see cref="MaxShownLength"/>).</param>
public sealed record ForeignScript(string Name, string Text)
{
    public const int MaxShownLength = 64 * 1024;
}
