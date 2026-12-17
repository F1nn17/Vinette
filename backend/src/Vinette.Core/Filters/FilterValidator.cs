using System.Text.RegularExpressions;

namespace Vinette.Core.Filters;

/// <summary>What Vinette accepts as filter settings, so that nothing that could break out of a Sieve string or a header ever reaches the script.</summary>
public static partial class FilterValidator
{
    public const int MaxRules = 50;
    public const int MaxConditions = 10;
    public const int MaxActions = 10;
    public const int MaxNameLength = 100;
    public const int MaxValueLength = 500;
    public const int MaxFolderLength = 200;
    public const int MaxVacationTextLength = 5000;
    public const int MaxVacationSubjectLength = 200;

    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")]
    private static partial Regex HeaderNamePattern();

    [GeneratedRegex(@"^[^\s@<>"",;:\\()\[\]]{1,64}@[^\s@<>"",;:\\()\[\]]{1,255}$")]
    private static partial Regex AddressPattern();

    /// <summary>Whether <paramref name="address"/> is a plain address (name@domain), the only form a rule or the forwarding sends to.</summary>
    public static bool IsAddress(string? address) => address is { Length: <= 254 } && AddressPattern().IsMatch(address) && address.IndexOf('@', StringComparison.Ordinal) == address.LastIndexOf('@');

    private static bool HasControl(string value, bool allowLineBreaks = false) =>
        value.Any(c => char.IsControl(c) && !(allowLineBreaks && c is '\r' or '\n' or '\t'));

    /// <summary>The first thing wrong with the settings, in words for a log or a developer; null when they are fine.</summary>
    public static string? Check(FilterSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return CheckRules(settings.Rules) ?? CheckVacation(settings.Vacation) ?? CheckForwarding(settings.Forwarding);
    }

    public static string? CheckRules(IReadOnlyList<FilterRule> rules)
    {
        if (rules.Count > MaxRules)
        {
            return $"There can be at most {MaxRules} rules.";
        }

        foreach (var rule in rules)
        {
            if (rule.Name is not { Length: > 0 and <= MaxNameLength } name || name.Trim().Length == 0 || HasControl(name))
            {
                return "Every rule needs a name of 1 to 100 characters.";
            }

            if (rule.Conditions.Count is 0 or > MaxConditions)
            {
                return $"A rule needs 1 to {MaxConditions} conditions.";
            }

            if (rule.Actions.Count is 0 or > MaxActions)
            {
                return $"A rule needs 1 to {MaxActions} actions.";
            }

            foreach (var condition in rule.Conditions)
            {
                if (condition.Value is not { Length: > 0 and <= MaxValueLength } || HasControl(condition.Value))
                {
                    return "The text of a condition must be 1 to 500 characters on one line.";
                }

                if (!Enum.IsDefined(condition.Field) || !Enum.IsDefined(condition.Operator))
                {
                    return "Unknown condition.";
                }

                if (condition.Field == FilterField.Header ? condition.Header is null || !HeaderNamePattern().IsMatch(condition.Header) : condition.Header is not null)
                {
                    return "A header name is 1 to 64 letters, digits and hyphens, and is given for a header condition only.";
                }
            }

            foreach (var action in rule.Actions)
            {
                var problem = CheckAction(action);
                if (problem is not null)
                {
                    return problem;
                }
            }
        }

        return null;
    }

    private static string? CheckAction(FilterAction action)
    {
        switch (action.Type)
        {
            case FilterActionType.MoveTo:
                return action.Value is { Length: > 0 and <= MaxFolderLength } folder && !HasControl(folder) ? null : "A folder name is needed.";
            case FilterActionType.ForwardCopy:
                return IsAddress(action.Value) ? null : "An address to send to is needed.";
            case FilterActionType.Reject:
                return action.Value is { Length: > 0 and <= MaxValueLength } reason && !HasControl(reason) ? null : "A reason of 1 to 500 characters on one line is needed.";
            case FilterActionType.MarkRead:
            case FilterActionType.Flag:
            case FilterActionType.Discard:
                return action.Value is null ? null : "This action takes no text.";
            default:
                return "Unknown action.";
        }
    }

    public static string? CheckVacation(Vacation vacation)
    {
        if (vacation.Subject.Length > MaxVacationSubjectLength || HasControl(vacation.Subject))
        {
            return "The subject of the answer can have at most 200 characters on one line.";
        }

        if (vacation.Text.Length > MaxVacationTextLength || HasControl(vacation.Text, allowLineBreaks: true))
        {
            return "The text of the answer can have at most 5000 characters.";
        }

        if (vacation.Enabled && vacation.Text.Trim().Length == 0)
        {
            return "The answer needs a text.";
        }

        if (vacation.Days is < 1 or > 30)
        {
            return "An answer goes to one sender once in 1 to 30 days.";
        }

        if (vacation.StartsAt is { } start && vacation.EndsAt is { } end && end <= start)
        {
            return "The end must be after the start.";
        }

        return null;
    }

    public static string? CheckForwarding(Forwarding forwarding) =>
        forwarding.Enabled || forwarding.Address.Length > 0
            ? IsAddress(forwarding.Address) ? null : "An address to send to is needed."
            : null;
}
