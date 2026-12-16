using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>
/// The estimate of nesting that turns hostile markup away (<c>TooDeep</c>) is checked against the real thing: random tag soup is parsed by the same
/// parser the cleaner uses, and whatever really is much deeper than the limit must have been refused. A construct where the estimate and the parser part
/// ways shows up here as a failure with the markup that caused it, not as a stalled server.
/// </summary>
public class HtmlDepthDifferentialTests
{
    private static readonly MessageHtmlSanitizer Sanitizer = new();

    private static readonly string[] Openers =
    [
        "<div>", "<div/>", "<p>", "<span>", "<b>", "<i>", "<a href=\"#\">", "<table>", "<tr>", "<td>", "<th>", "<tbody>", "<caption>", "<colgroup>",
        "<ul>", "<ol>", "<li>", "<dl>", "<dt>", "<dd>", "<select>", "<option>", "<optgroup>", "<template>", "<svg>", "<math>", "<foreignObject>",
        "<annotation-xml encoding=\"text/html\">", "<button>", "<nobr>", "<font>", "<center>", "<blockquote>", "<form>", "<fieldset>", "<object>",
        "<ruby>", "<rt>", "<rp>", "<h1>", "<h2>", "<pre>", "<section>", "<body>", "<html>", "<head>", "<frameset>", "<noscript>", "<u>", "<em>",
        "<strong>", "<small>", "<big>", "<s>", "<code>", "<tt>", "<details>", "<summary>", "<main>", "<menu>", "<dir>", "<address>", "<figure>",
    ];

    private static readonly string[] Closers =
    [
        "</div>", "</p>", "</span>", "</b>", "</i>", "</a>", "</table>", "</tr>", "</td>", "</li>", "</ul>", "</select>", "</template>", "</svg>",
        "</math>", "</button>", "</font>", "</br>", "</body>", "</html>", "</form>", "</u>", "</em>", "</strong>", "</nobr>", "</h1>",
    ];

    private static string Soup(int seed, int tags, int openPercent)
    {
        var random = new Random(seed);
        var text = new StringBuilder();
        for (var i = 0; i < tags; i++)
        {
            text.Append(random.Next(100) < openPercent ? Openers[random.Next(Openers.Length)] : Closers[random.Next(Closers.Length)]);
            if (random.Next(10) == 0)
            {
                text.Append('x');
            }
        }

        return text.ToString();
    }

    private static int RealDepth(string html)
    {
        IDocument document;
        try
        {
            document = new HtmlParser().ParseDocument(html);
        }
        catch (NullReferenceException)
        {
            return 0; // the parser itself fails on this one (the cleaner treats that as a refusal)
        }

        var deepest = 0;
        var pending = new Stack<(INode Node, int Depth)>();
        pending.Push((document, 0));
        while (pending.Count > 0)
        {
            var (node, depth) = pending.Pop();
            deepest = Math.Max(deepest, depth);
            foreach (var child in node.ChildNodes)
            {
                pending.Push((child, depth + 1));
            }
        }

        return deepest;
    }

    [Theory]
    [InlineData(95)]
    [InlineData(85)]
    [InlineData(70)]
    public void Whatever_The_Parser_Really_Nests_Far_Beyond_The_Limit_Is_Refused(int openPercent)
    {
        // The estimate is not the parser: on a pile of exotic elements it can be a third short. What may not happen is a markup where the gap grows with the
        // size (a parser that nests the whole input while the estimate stays low), and that is what a depth of twice the limit would show.
        const int Slack = IMessageHtmlSanitizer.MaxNesting;
        var wrong = new List<string>();
        for (var seed = 0; seed < 400; seed++)
        {
            var html = Soup(seed, 2_500, openPercent);
            var real = RealDepth(html);
            if (real > IMessageHtmlSanitizer.MaxNesting + Slack && !Sanitizer.Sanitize(html, null, MessageLimits.DefaultBodyChars).Rejected)
            {
                wrong.Add($"seed {seed}: parser depth {real}, not refused");
            }
        }

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong.Take(10)));
    }
}
