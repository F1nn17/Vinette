using Microsoft.Extensions.Primitives;
using Vinette.Api.Mail;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>The parameters of a search across folders (VIN-217): what is accepted, what is refused, and how it is read.</summary>
public sealed class SearchParametersTests
{
    private static Dictionary<string, StringValues> Query(params (string Key, string Value)[] pairs) =>
        pairs.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => new StringValues([.. g.Select(p => p.Value)]), StringComparer.Ordinal);

    [Fact]
    public void Every_Parameter_Is_Read()
    {
        var ok = SearchEndpoints.TryParse(
            Query(("q", "счёт  за март"), ("in", "subject"), ("folder", "INBOX"), ("folder", "Work/Sub"), ("from", " anna "), ("since", "2026-01-02"), ("before", "2026-02-03"), ("minSize", "10"), ("maxSize", "99"), ("attachment", "true"), ("unread", "true"), ("flagged", "false"), ("limit", "20")),
            out var request,
            out _);

        Assert.True(ok);
        Assert.Equal(["счёт", "за", "март"], request.Terms);
        Assert.Equal(MessageSearchScope.Subject, request.Scope);
        Assert.Equal(["INBOX", "Work/Sub"], request.Folders);
        Assert.Equal("anna", request.From);
        Assert.Equal(new DateOnly(2026, 1, 2), request.Since);
        Assert.Equal(new DateOnly(2026, 2, 3), request.Before);
        Assert.Equal((10L, 99L), (request.MinSize, request.MaxSize));
        Assert.True(request.WithAttachment);
        Assert.True(request.UnreadOnly);
        Assert.False(request.FlaggedOnly);
        Assert.Equal(20, request.Limit);
    }

    [Fact]
    public void No_Folder_Means_Every_Folder_And_The_Default_Limit_Applies()
    {
        Assert.True(SearchEndpoints.TryParse(Query(("q", "a")), out var request, out _));

        Assert.Null(request.Folders);
        Assert.Equal(MessageSearchRequest.DefaultLimit, request.Limit);
    }

    [Theory]
    [InlineData("")]
    [InlineData("in=all")]
    [InlineData("limit=5")]
    [InlineData("folder=INBOX")]
    public void A_Search_Without_A_Condition_Is_Refused(string text)
    {
        var pairs = text.Length == 0 ? [] : text.Split('=').Chunk(2).Select(p => (p[0], p[1])).ToArray();

        Assert.False(SearchEndpoints.TryParse(Query(pairs), out _, out var error));
        Assert.Contains("condition", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("since", "02.01.2026")]
    [InlineData("before", "2026-13-01")]
    [InlineData("minSize", "-1")]
    [InlineData("minSize", "ten")]
    [InlineData("maxSize", "99999999999999")]
    [InlineData("attachment", "yes")]
    [InlineData("limit", "0")]
    [InlineData("limit", "201")]
    [InlineData("in", "everywhere")]
    [InlineData("nope", "1")]
    public void A_Parameter_That_Is_Not_Usable_Is_Refused(string key, string value)
    {
        Assert.False(SearchEndpoints.TryParse(Query(("q", "a"), (key, value)), out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void The_Words_Folders_And_Sender_Are_Bounded()
    {
        Assert.False(SearchEndpoints.TryParse(Query(("q", string.Join(' ', Enumerable.Repeat("w", MessageSearch.MaxTerms + 1)))), out _, out _));
        Assert.False(SearchEndpoints.TryParse(Query(("q", new string('x', MessageSearch.MaxLength + 1))), out _, out _));
        Assert.False(SearchEndpoints.TryParse(Query(("from", new string('x', MessageSearchRequest.MaxFromLength + 1))), out _, out _));
        Assert.False(SearchEndpoints.TryParse(Query([.. Enumerable.Range(0, MessageSearchRequest.MaxFolders + 1).Select(i => ("folder", "f" + i))]), out _, out _));
        Assert.False(SearchEndpoints.TryParse(Query(("q", "a"), ("folder", "a\nb")), out _, out _));
    }

    [Fact]
    public void The_Size_Range_Must_Be_The_Right_Way_Round()
    {
        Assert.False(SearchEndpoints.TryParse(Query(("minSize", "10"), ("maxSize", "5")), out _, out _));
        Assert.True(SearchEndpoints.TryParse(Query(("minSize", "5"), ("maxSize", "5")), out _, out _));
    }
}
