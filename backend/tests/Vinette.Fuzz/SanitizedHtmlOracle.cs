using AngleSharp.Html.Parser;

namespace Vinette.Fuzz;

/// <summary>
/// Reads cleaned HTML again, as a browser would, and looks for what may not be there (this also catches markup that only becomes active when it is
/// parsed a second time). The lists are written out here on purpose, not taken from the sanitizer: an oracle that asks the code under test for the rules
/// cannot find its mistakes. A tag or attribute added to the sanitizer has to be added here too.
/// </summary>
public static class SanitizedHtmlOracle
{
    private static readonly HashSet<string> IncomingTags = new(StringComparer.Ordinal)
    {
        "a", "abbr", "acronym", "address", "article", "aside", "b", "bdi", "bdo", "big", "blockquote", "br", "caption", "center", "cite", "code",
        "col", "colgroup", "dd", "del", "dfn", "div", "dl", "dt", "em", "figcaption", "figure", "font", "footer", "h1", "h2", "h3", "h4", "h5",
        "h6", "header", "hr", "i", "img", "ins", "kbd", "li", "main", "mark", "nav", "ol", "p", "pre", "q", "s", "samp", "section", "small",
        "span", "strike", "strong", "style", "sub", "sup", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "tt", "u", "ul", "var", "wbr",
    };

    private static readonly HashSet<string> IncomingAttributes = new(StringComparer.Ordinal)
    {
        "align", "alt", "bgcolor", "border", "cellpadding", "cellspacing", "class", "color", "colspan", "dir", "face", "height", "href", "hspace",
        "id", "lang", "nowrap", "rowspan", "size", "src", "start", "style", "title", "valign", "vspace", "width", "span", "type", "target", "rel",
    };

    private static readonly HashSet<string> OutgoingTags = new(StringComparer.Ordinal)
    {
        "a", "b", "blockquote", "br", "code", "div", "em", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "i", "li", "ol", "p", "pre", "s", "span",
        "strike", "strong", "sub", "sup", "u", "ul",
    };

    private static readonly HashSet<string> OutgoingAttributes = new(StringComparer.Ordinal) { "href", "rel", "start", "target" };

    private static readonly string[] ActiveCss = ["url(", "@import", "expression(", "image-set(", "-moz-binding", "javascript:", "vbscript:", "behavior:"];

    private static readonly string[] LinkPrefixes = ["#", "http://", "https://", "mailto:", "tel:"];

    public static void CheckIncoming(string html) => Check(html, IncomingTags, IncomingAttributes, LinkPrefixes);

    public static void CheckOutgoing(string html) => Check(html, OutgoingTags, OutgoingAttributes, ["http://", "https://", "mailto:"]);

    private static void Check(string html, HashSet<string> tags, HashSet<string> attributes, string[] links)
    {
        var document = new HtmlParser().ParseDocument("<!DOCTYPE html><html><body>" + html);
        foreach (var element in document.All)
        {
            var name = element.LocalName;
            if (element.NamespaceUri != "http://www.w3.org/1999/xhtml")
            {
                Fail($"an element of another namespace: {name}", html);
            }

            if (name is "html" or "head" or "body")
            {
                continue;
            }

            if (!tags.Contains(name))
            {
                Fail($"the element {name}", html);
            }

            foreach (var attribute in element.Attributes)
            {
                var value = attribute.Value.Trim();
                if (!attributes.Contains(attribute.Name))
                {
                    Fail($"the attribute {attribute.Name} of {name}", html);
                }

                if (attribute.Name == "href" && !(name == "a" && links.Any(p => value.StartsWith(p, StringComparison.OrdinalIgnoreCase))))
                {
                    Fail($"the link {value} on {name}", html);
                }

                if (attribute.Name == "src" && !(name == "img" && (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || value.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))))
                {
                    Fail($"the source {value} on {name}", html);
                }

                if (attribute.Name == "style")
                {
                    CheckCss(value, html);
                }
            }

            if (name == "style")
            {
                CheckCss(element.TextContent, html);
            }
        }
    }

    private static void CheckCss(string css, string html)
    {
        foreach (var active in ActiveCss)
        {
            if (css.Contains(active, StringComparison.OrdinalIgnoreCase))
            {
                Fail($"{active} in a style", html);
            }
        }
    }

    private static void Fail(string what, string html) =>
        throw new FuzzFindingException($"Cleaned HTML holds {what}. Output: {(html.Length > 2000 ? html[..2000] : html)}");
}
