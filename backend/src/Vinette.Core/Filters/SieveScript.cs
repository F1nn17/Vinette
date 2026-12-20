using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vinette.Core.Filters;

/// <summary>
/// The Sieve script (RFC 5228) that Vinette keeps in a mailbox: made from the settings, and read back from the settings it carries. The first line
/// holds a hash of the rest and the second the settings themselves; a script whose rest no longer matches the hash was changed by hand and is
/// treated as foreign, so that Vinette never writes over somebody's work.
/// </summary>
public static class SieveScript
{
    /// <summary>The name of Vinette's script on the server.</summary>
    public const string Name = "vinette";

    private const string HashPrefix = "# vinette:v1:";
    private const string SettingsPrefix = "# settings:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>A string in Sieve's quoted form: <c>\</c> and <c>"</c> escaped, line breaks as CRLF.</summary>
    public static string Quote(string value)
    {
        var text = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var builder = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            _ = c switch
            {
                '\\' => builder.Append("\\\\"),
                '"' => builder.Append("\\\""),
                '\n' => builder.Append("\r\n"),
                _ => builder.Append(c),
            };
        }

        return builder.Append('"').ToString();
    }

    /// <summary>A pattern for <c>:matches</c> that matches <paramref name="value"/> literally, with <paramref name="before"/> and <paramref name="after"/> as wildcards.</summary>
    private static string Pattern(string value, bool before, bool after)
    {
        var literal = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("*", "\\*", StringComparison.Ordinal).Replace("?", "\\?", StringComparison.Ordinal);
        return Quote((before ? "*" : string.Empty) + literal + (after ? "*" : string.Empty));
    }

    private static string Test(FilterCondition condition)
    {
        var headers = condition.Field switch
        {
            FilterField.From => "\"from\"",
            FilterField.To => "[\"to\", \"cc\"]",
            FilterField.Subject => "\"subject\"",
            _ => Quote(condition.Header!),
        };
        var core = condition.Operator switch
        {
            FilterOperator.Contains or FilterOperator.NotContains => $"header :contains {headers} {Quote(condition.Value)}",
            FilterOperator.Is or FilterOperator.NotIs => $"header :is {headers} {Quote(condition.Value)}",
            FilterOperator.StartsWith => $"header :matches {headers} {Pattern(condition.Value, false, true)}",
            _ => $"header :matches {headers} {Pattern(condition.Value, true, false)}",
        };
        return condition.Operator is FilterOperator.NotContains or FilterOperator.NotIs ? "not " + core : core;
    }

    private static string Action(FilterAction action) => action.Type switch
    {
        FilterActionType.MoveTo => $"fileinto {Quote(action.Value!)};",
        FilterActionType.MarkRead => "addflag \"\\\\Seen\";",
        FilterActionType.Flag => "addflag \"\\\\Flagged\";",
        FilterActionType.ForwardCopy => $"redirect :copy {Quote(action.Value!)};",
        FilterActionType.Reject => $"reject {Quote(action.Value!)};",
        _ => "discard;",
    };

    /// <summary>Flags first (they apply to the actions that follow), then where the message goes.</summary>
    private static int Order(FilterAction action) => action.Type is FilterActionType.MarkRead or FilterActionType.Flag ? 0 : 1;

    /// <summary>The text of the script for <paramref name="settings"/>, which must have passed <see cref="FilterValidator"/>.</summary>
    /// <param name="mailbox">The address of the mailbox: an automatic answer is sent for mail that was written to it.</param>
    public static string Build(FilterSettings settings, string mailbox)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var needs = new SortedSet<string>(StringComparer.Ordinal);
        var body = new StringBuilder();

        var vacation = settings.Vacation;
        if (vacation.Enabled)
        {
            _ = needs.Add("vacation");
            var limits = new List<string>();
            if (vacation.StartsAt is { } start)
            {
                limits.Add($"currentdate :zone \"+0000\" :value \"ge\" \"iso8601\" {Quote(Instant(start))}");
            }

            if (vacation.EndsAt is { } end)
            {
                limits.Add($"currentdate :zone \"+0000\" :value \"lt\" \"iso8601\" {Quote(Instant(end))}");
            }

            var subject = vacation.Subject.Length > 0 ? $" :subject {Quote(vacation.Subject)}" : string.Empty;
            var reply = $"vacation :days {vacation.Days.ToString(CultureInfo.InvariantCulture)}{subject} :addresses [{Quote(mailbox)}] {Quote(vacation.Text)};";
            if (limits.Count == 0)
            {
                _ = body.Append(reply).Append('\n');
            }
            else
            {
                _ = needs.Add("date");
                _ = needs.Add("relational");
                _ = body.Append("if allof (").Append(string.Join(", ", limits)).Append(") {\n  ").Append(reply).Append("\n}\n");
            }
        }

        if (settings.Forwarding.Enabled)
        {
            _ = needs.Add("copy");
            _ = body.Append("redirect ").Append(settings.Forwarding.KeepCopy ? ":copy " : string.Empty).Append(Quote(settings.Forwarding.Address)).Append(";\n");
        }

        foreach (var rule in settings.Rules.Where(r => r.Enabled))
        {
            var tests = string.Join(", ", rule.Conditions.Select(Test));
            _ = body.Append("if ").Append(rule.MatchAll ? "allof" : "anyof").Append(" (").Append(tests).Append(") {\n");
            foreach (var action in rule.Actions.OrderBy(Order))
            {
                _ = body.Append("  ").Append(Action(action)).Append('\n');
                switch (action.Type)
                {
                    case FilterActionType.MoveTo:
                        _ = needs.Add("fileinto");
                        break;
                    case FilterActionType.MarkRead or FilterActionType.Flag:
                        _ = needs.Add("imap4flags");
                        break;
                    case FilterActionType.ForwardCopy:
                        _ = needs.Add("copy");
                        break;
                    case FilterActionType.Reject:
                        _ = needs.Add("reject");
                        break;
                }
            }

            if (rule.Stop)
            {
                _ = body.Append("  stop;\n");
            }

            _ = body.Append("}\n");
        }

        var rest = (needs.Count > 0 ? "require [" + string.Join(", ", needs.Select(n => '"' + n + '"')) + "];\n" : string.Empty) + body;
        var json = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(settings, Json));
        return HashPrefix + HashOf(rest) + "\n" + SettingsPrefix + json + "\n" + rest;
    }

    private static string Instant(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);

    private static string HashOf(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal))));

    /// <summary>The settings a script of Vinette carries; null if the script is not Vinette's, or was changed by hand, or carries settings that are not valid.</summary>
    public static FilterSettings? TryRead(string script)
    {
        ArgumentNullException.ThrowIfNull(script);
        var text = script.Replace("\r\n", "\n", StringComparison.Ordinal);
        var first = text.IndexOf('\n', StringComparison.Ordinal);
        if (first < 0 || !text.StartsWith(HashPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var second = text.IndexOf('\n', first + 1);
        if (second < 0 || !text.AsSpan(first + 1).StartsWith(SettingsPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var hash = text[HashPrefix.Length..first];
        var rest = text[(second + 1)..];
        if (!string.Equals(hash, HashOf(rest), StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            // A null where the validator expects text (the settings line is not covered by the hash) is just another way for the script not to be ours.
            var json = Convert.FromBase64String(text[(first + 1 + SettingsPrefix.Length)..second]);
            var settings = JsonSerializer.Deserialize<FilterSettings>(json, Json);
            return settings is { Rules: not null, Vacation: not null, Forwarding: not null } && FilterValidator.Check(settings) is null ? settings : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException or NullReferenceException)
        {
            return null;
        }
    }
}
