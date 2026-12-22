using Microsoft.Extensions.Primitives;
using Vinette.Api.Mail;

namespace Vinette.Api.Tests;

/// <summary>The message of each refusal of the parameters of a search and the order they are looked at in, pinned before the reader was split (VIN-336).</summary>
public sealed class SearchParameterMessagesTests
{
    private static readonly (string Key, string Value, string Error)[] InOrder =
    [
        ("nope", "1", "nope is not a search parameter."),
        ("q", "w w w w w w w w w w w w w w w w w w w w w w w w w", "q must have at most {words} words."),
        ("in", "everywhere", "in must be all, from, subject or body."),
        ("folder", "a\nb", "folder must name at most {folders} folders."),
        ("from", "a\nb", "from must be at most {from} characters."),
        ("since", "x", "since and before must be days as yyyy-MM-dd."),
        ("minSize", "x", "minSize and maxSize must be sizes in bytes, the first not more than the second."),
        ("unread", "x", "attachment, unread and flagged must be true or false."),
        ("limit", "x", "limit must be between 1 and {limit}."),
    ];

    private static string Filled(string text) => text
        .Replace("{words}", Core.Mail.MessageSearch.MaxTerms.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{folders}", Core.Mail.MessageSearchRequest.MaxFolders.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{from}", Core.Mail.MessageSearchRequest.MaxFromLength.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
        .Replace("{limit}", Core.Mail.MessageSearchRequest.MaxLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    [Fact]
    public void The_First_Unusable_Parameter_Is_The_One_Reported()
    {
        for (var first = 0; first < InOrder.Length; first++)
        {
            var query = InOrder[first..].ToDictionary(p => p.Key, p => new StringValues(p.Value), StringComparer.Ordinal);

            Assert.False(SearchEndpoints.TryParse(query, out var request, out var error));
            Assert.Null(request);
            Assert.Equal(Filled(InOrder[first].Error), error);
        }
    }

    [Fact]
    public void Too_Long_Words_Are_Reported_Before_Their_Number_And_No_Condition_Last()
    {
        var long_ = new Dictionary<string, StringValues> { ["q"] = new string('x', Core.Mail.MessageSearch.MaxLength + 1), ["in"] = "nowhere" };

        Assert.False(SearchEndpoints.TryParse(long_, out _, out var error));
        Assert.Equal($"q must be at most {Core.Mail.MessageSearch.MaxLength} characters.", error);

        Assert.False(SearchEndpoints.TryParse(new Dictionary<string, StringValues> { ["limit"] = "3" }, out _, out error));
        Assert.Equal("A search needs at least one condition.", error);
    }

    [Fact]
    public void An_Empty_Value_Means_The_Parameter_Was_Not_Given()
    {
        var query = "from since before minSize maxSize attachment unread flagged".Split(' ')
            .ToDictionary(k => k, _ => new StringValues(string.Empty), StringComparer.Ordinal);
                query["q"] = "a";
        query["folder"] = string.Empty;

        Assert.True(SearchEndpoints.TryParse(query, out var request, out var error), error);
        Assert.Null(request.Folders);
        Assert.Null(request.From);
        Assert.Null(request.Since);
        Assert.Null(request.MinSize);
        Assert.False(request.WithAttachment);
    }
}
