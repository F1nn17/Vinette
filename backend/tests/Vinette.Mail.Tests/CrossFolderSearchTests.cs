using MailKit.Search;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>The search commands built for a search across folders (VIN-217) and for full-text search (VIN-222), without a server.</summary>
public sealed class CrossFolderSearchTests
{
    private static MessageSearchRequest Request(
        IReadOnlyList<string>? terms = null,
        MessageSearchScope scope = MessageSearchScope.All,
        string? from = null,
        DateOnly? since = null,
        DateOnly? before = null,
        long? min = null,
        long? max = null,
        bool unread = false,
        bool flagged = false) =>
        new(null, terms, scope, from, since, before, min, max, false, unread, flagged, 50);

    private static List<SearchQuery> Parts(SearchQuery query)
    {
        var all = new List<SearchQuery> { query };
        switch (query)
        {
            case BinarySearchQuery binary:
                all.AddRange(Parts(binary.Left));
                all.AddRange(Parts(binary.Right));
                break;
            case UnarySearchQuery unary:
                all.AddRange(Parts(unary.Operand));
                break;
            default:
                break;
        }

        return all;
    }

    private static SearchTerm[] Terms(SearchQuery query) => [.. Parts(query).Select(p => p.Term)];

    [Fact]
    public void Every_Condition_That_Is_Given_Is_A_Criterion()
    {
        var query = ImapMailSession.SearchFor(Request(["счёт"], from: "anna", since: new DateOnly(2026, 1, 2), before: new DateOnly(2026, 2, 3), min: 10, max: 99, unread: true, flagged: true));

        var terms = Terms(query);
        Assert.Contains(SearchTerm.NotSeen, terms);
        Assert.Contains(SearchTerm.Flagged, terms);
        Assert.Contains(SearchTerm.DeliveredAfter, terms);
        Assert.Contains(SearchTerm.DeliveredBefore, terms);
        Assert.Contains(SearchTerm.LargerThan, terms);
        Assert.Contains(SearchTerm.SmallerThan, terms);
        Assert.Contains(SearchTerm.FromContains, terms);
        Assert.Contains(SearchTerm.BodyContains, terms);
    }

    [Fact]
    public void The_Size_Range_And_The_Days_Are_Inclusive_Of_What_The_Person_Wrote()
    {
        var query = ImapMailSession.SearchFor(Request(min: 10, max: 99, since: new DateOnly(2026, 1, 2)));

        var larger = Assert.IsType<NumericSearchQuery>(Parts(query).Single(p => p.Term == SearchTerm.LargerThan));
        var smaller = Assert.IsType<NumericSearchQuery>(Parts(query).Single(p => p.Term == SearchTerm.SmallerThan));
        var since = Assert.IsType<DateSearchQuery>(Parts(query).Single(p => p.Term == SearchTerm.DeliveredAfter));
        Assert.Equal(9UL, larger.Value); // LARGER is "more than": at least 10 is more than 9
        Assert.Equal(100UL, smaller.Value);
        Assert.Equal(new DateTime(2026, 1, 2), since.Date);
    }

    [Fact]
    public void Nothing_Is_Fuzzy_Unless_The_Server_Has_Full_Text_Search()
    {
        Assert.DoesNotContain(SearchTerm.Fuzzy, Terms(ImapMailSession.SearchFor(Request(["report"]), fuzzy: false)));

        var query = ImapMailSession.SearchFor(Request(["report"]), fuzzy: true);

        Assert.Contains(SearchTerm.Fuzzy, Terms(query));
        Assert.Contains(SearchTerm.BodyContains, Terms(query)); // the text is searched by its index
        Assert.Contains(SearchTerm.SubjectContains, Terms(query)); // the sender and the subject are still compared as they are
    }

    [Fact]
    public void Only_The_Text_Is_Fuzzy_Never_The_Sender_Or_The_Subject()
    {
        var bySubject = ImapMailSession.SearchFor(Request(["report"], MessageSearchScope.Subject), fuzzy: true);
        var byFrom = ImapMailSession.SearchFor(Request(["report"], MessageSearchScope.From), fuzzy: true);

        Assert.DoesNotContain(SearchTerm.Fuzzy, Terms(bySubject));
        Assert.DoesNotContain(SearchTerm.Fuzzy, Terms(byFrom));
    }

    [Fact]
    public void The_List_Search_Uses_The_Same_Rule()
    {
        var query = new MessageListQuery("INBOX", null, 10, Terms: ["report"], Scope: MessageSearchScope.Body);

        Assert.Contains(SearchTerm.Fuzzy, Terms(ImapMailSession.SearchFor(query, fuzzy: true)));
        Assert.DoesNotContain(SearchTerm.Fuzzy, Terms(ImapMailSession.SearchFor(query)));
    }
}
