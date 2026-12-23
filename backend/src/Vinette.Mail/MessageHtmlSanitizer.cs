using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Ganss.Xss;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>
/// Cleans the HTML of a mail with a white list: only the tags, attributes, URL schemes and CSS properties below survive.
/// This is the first of three layers; the next ones are the sandboxed frame without scripts and the frame's own CSP.
/// The rules are described in docs/architecture.md; the vectors the rules must hold against are in the tests.
/// </summary>
public sealed partial class MessageHtmlSanitizer : IMessageHtmlSanitizer
{
    private static readonly string[] Tags =
    [
        "a", "abbr", "acronym", "address", "article", "aside", "b", "bdi", "bdo", "big", "blockquote", "br", "caption", "center",
        "cite", "code", "col", "colgroup", "dd", "del", "dfn", "div", "dl", "dt", "em", "figcaption", "figure", "font",
        "footer", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "i", "img", "ins", "kbd", "li", "main", "mark", "nav",
        "ol", "p", "pre", "q", "s", "samp", "section", "small", "span", "strike", "strong", "style", "sub", "sup", "table",
        "tbody", "td", "tfoot", "th", "thead", "tr", "tt", "u", "ul", "var", "wbr",
    ];

    // What the editor can make, and a little of what a person may paste: nothing else leaves in a message (VIN-108).
    private static readonly string[] OutgoingTags =
    [
        "a", "b", "blockquote", "br", "code", "div", "em", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "i", "li", "ol", "p", "pre", "s",
        "span", "strike", "strong", "sub", "sup", "u", "ul",
    ];

    private static readonly string[] OutgoingAttributes = ["href", "rel", "start", "target"];

    private static readonly string[] Attributes =
    [
        "align", "alt", "bgcolor", "border", "cellpadding", "cellspacing", "class", "color", "colspan", "dir", "face", "height",
        "href", "hspace", "id", "lang", "nowrap", "rowspan", "size", "src", "start", "style", "title", "valign", "vspace",
        "width", "span", "type", "target", "rel",
    ];

    private static readonly string[] CssProperties =
    [
        "background", "background-color", "background-position", "background-repeat", "background-size", "border", "border-bottom",
        "border-bottom-color", "border-bottom-left-radius", "border-bottom-right-radius", "border-bottom-style", "border-bottom-width",
        "border-collapse", "border-color", "border-left", "border-left-color", "border-left-style", "border-left-width", "border-radius",
        "border-right", "border-right-color", "border-right-style", "border-right-width", "border-spacing", "border-style", "border-top",
        "border-top-color", "border-top-left-radius", "border-top-right-radius", "border-top-style", "border-top-width", "border-width",
        "box-sizing", "clear", "color", "direction", "display", "float", "font", "font-family", "font-size", "font-style",
        "font-variant", "font-weight", "height", "letter-spacing", "line-height", "list-style", "list-style-type", "margin",
        "margin-bottom", "margin-left", "margin-right", "margin-top", "max-height", "max-width", "min-height", "min-width",
        "overflow", "overflow-wrap", "padding", "padding-bottom", "padding-left", "padding-right", "padding-top", "table-layout",
        "text-align", "text-decoration", "text-indent", "text-overflow", "text-transform", "vertical-align",
        "white-space", "width", "word-break", "word-spacing", "word-wrap",
    ];

    private static readonly string[] Schemes = ["http", "https", "mailto", "tel", "cid", "data"];

    // Elements whose attributes may hold a link that is followed when the user clicks.
    private static readonly HashSet<string> LinkTags = new(StringComparer.OrdinalIgnoreCase) { "a" };

    /// <summary>Whatever in a style could load or run something: such a declaration is dropped whole.</summary>
    [GeneratedRegex(@"url\s*\(|image-set\s*\(|expression\s*\(|javascript\s*:|vbscript\s*:|behavior\s*:|-moz-binding|@import|\\", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ActiveCss();

    [GeneratedRegex(@"^data:image/(png|jpeg|gif|webp);base64,([A-Za-z0-9+/=\s]*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DataImage();

    [GeneratedRegex(@"[^;{}]*(url\s*\(|image-set\s*\(|expression\s*\(|javascript\s*:|vbscript\s*:|behavior\s*:|-moz-binding|@import|\\)[^;{}]*;?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ActiveCssDeclaration();

    public SanitizedHtml Sanitize(string? html) => Sanitize(html, null, IMessageHtmlSanitizer.MaxInputLength);

    public SanitizedHtml Sanitize(string? html, Func<string, string?>? resolveContentId) =>
        Sanitize(html, resolveContentId, IMessageHtmlSanitizer.MaxInputLength);

    public SanitizedHtml Sanitize(string? html, Func<string, string?>? resolveContentId, int maxInputLength) =>
        Sanitize(html, resolveContentId, maxInputLength, null);

    public SanitizedHtml Sanitize(string? html, Func<string, string?>? resolveContentId, int maxInputLength, Func<string, string?>? resolveExternalImage)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return SanitizedHtml.Empty;
        }

        var limit = Math.Clamp(maxInputLength, 1, IMessageHtmlSanitizer.MaxInputLength);
        var truncated = html.Length > limit;
        var input = truncated ? html[..limit] : html;
        if (TooDeep(input))
        {
            return new SanitizedHtml(string.Empty, 0, truncated, true);
        }

        var blocked = 0;
        var external = new List<string>();
        var sanitizer = Build(() => blocked++, resolveContentId, resolveExternalImage, external);
        string clean;
        try
        {
            clean = sanitizer.Sanitize(input);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The HTML library can throw on markup it cannot make sense of (an address in <link rel=import> that is no address, found by the damaged-input
            // test). A mail that makes the cleaner throw would be a mail nobody can open, and nothing of it may reach the page: it is refused, as a too deep one is.
            return new SanitizedHtml(string.Empty, 0, truncated, true);
        }

        clean = DropActiveStyleParts(clean, () => blocked++);
        return new SanitizedHtml(clean, blocked, truncated, false, external);
    }

    public SanitizedHtml SanitizeOutgoing(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return SanitizedHtml.Empty;
        }

        var truncated = html.Length > IMessageHtmlSanitizer.MaxInputLength;
        var input = truncated ? html[..IMessageHtmlSanitizer.MaxInputLength] : html;
        if (TooDeep(input))
        {
            return new SanitizedHtml(string.Empty, 0, truncated, true);
        }

        var sanitizer = new HtmlSanitizer(new HtmlSanitizerOptions
        {
            AllowedTags = new HashSet<string>(OutgoingTags, StringComparer.OrdinalIgnoreCase),
            AllowedAttributes = new HashSet<string>(OutgoingAttributes, StringComparer.OrdinalIgnoreCase),
            AllowedCssProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            AllowedSchemes = new HashSet<string>(["http", "https", "mailto"], StringComparer.OrdinalIgnoreCase),
            AllowedAtRules = new HashSet<AngleSharp.Css.Dom.CssRuleType>(),
            UriAttributes = new HashSet<string>(["href", "src", "cite", "background", "action", "formaction", "poster", "data", "srcset"], StringComparer.OrdinalIgnoreCase),
        })
        {
            KeepChildNodes = false,
            AllowDataAttributes = false,
            AllowCssCustomProperties = false,
        };
        sanitizer.FilterUrl += (_, e) =>
        {
            var url = e.OriginalUrl.Trim();
            // Only a link, and only to the web or to an address: not a place inside the message, not a telephone, not a path.
            e.SanitizedUrl = e.Tag.LocalName == "a" && (IsWebAddress(url) || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) ? url : null;
        };
        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is IElement element)
            {
                if (element.LocalName == "a" && element.HasAttribute("href"))
                {
                    element.SetAttribute("target", "_blank");
                    element.SetAttribute("rel", "noopener noreferrer");
                }
                else
                {
                    element.RemoveAttribute("target");
                    element.RemoveAttribute("rel");
                }
            }
        };
        try
        {
            return new SanitizedHtml(sanitizer.Sanitize(input), 0, truncated, false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new SanitizedHtml(string.Empty, 0, truncated, true); // as above: refused, never an error
        }
    }

    private static HtmlSanitizer Build(Action blockedExternal, Func<string, string?>? resolveContentId, Func<string, string?>? resolveExternalImage, List<string> externalImages)
    {
        var sanitizer = new HtmlSanitizer(new HtmlSanitizerOptions
        {
            AllowedTags = new HashSet<string>(Tags, StringComparer.OrdinalIgnoreCase),
            AllowedAttributes = new HashSet<string>(Attributes, StringComparer.OrdinalIgnoreCase),
            AllowedCssProperties = new HashSet<string>(CssProperties, StringComparer.OrdinalIgnoreCase),
            AllowedSchemes = new HashSet<string>(Schemes, StringComparer.OrdinalIgnoreCase),
            AllowedAtRules = new HashSet<AngleSharp.Css.Dom.CssRuleType> { AngleSharp.Css.Dom.CssRuleType.Style, AngleSharp.Css.Dom.CssRuleType.Media },
            UriAttributes = new HashSet<string>(["href", "src", "cite", "background", "action", "formaction", "poster", "data", "srcset"], StringComparer.OrdinalIgnoreCase),
        })
        {
            KeepChildNodes = false,
            AllowDataAttributes = false,
            AllowCssCustomProperties = false,
        };

        sanitizer.FilterUrl += (_, e) =>
        {
            var tag = e.Tag.LocalName;
            var url = e.OriginalUrl.Trim();
            if (LinkTags.Contains(tag))
            {
                // Links: the web, mail and phone, and places inside the mail. Anything else (javascript:, data:, a path) goes.
                e.SanitizedUrl = IsAllowedLink(url) ? url : null;
                return;
            }

            if (string.Equals(tag, "img", StringComparison.OrdinalIgnoreCase))
            {
                // Only "src" is a picture: the address of another attribute (href) is neither fetched nor embedded.
                if (e.Tag.GetAttribute("src") != e.OriginalUrl)
                {
                    e.SanitizedUrl = null;
                    return;
                }

                if (url.StartsWith("cid:", StringComparison.OrdinalIgnoreCase) && url.Length > 4)
                {
                    // An inline picture of the mail itself: the application turns it into an embedded picture, or it goes.
                    e.SanitizedUrl = resolveContentId is null ? url : resolveContentId(url[4..]);
                    return;
                }

                if (IsAllowedDataImage(url))
                {
                    e.SanitizedUrl = url;
                    return;
                }

                if (IsExternal(url))
                {
                    // A picture on the web: asked for here, and shown only if the application fetched it itself.
                    var address = url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;
                    if (IsWebAddress(address) && !externalImages.Contains(address, StringComparer.Ordinal) && externalImages.Count < IMessageHtmlSanitizer.MaxExternalImages)
                    {
                        externalImages.Add(address);
                    }

                    // What the caller hands back is not trusted either: only a picture as data, of the allowed kinds, goes in
                    // (its size was bounded by whoever fetched it, so it is not held to the smaller limit of pictures in the mail).
                    var embedded = IsWebAddress(address) ? resolveExternalImage?.Invoke(address) : null;
                    if (embedded is not null && !DataImage().IsMatch(embedded))
                    {
                        embedded = null;
                    }

                    if (embedded is null)
                    {
                        blockedExternal();
                    }

                    e.SanitizedUrl = embedded;
                    return;
                }

                e.SanitizedUrl = null;
                return;
            }

            // Backgrounds of tables and cells, quotation sources, anything else: nothing is fetched or followed.
            if (IsExternal(url))
            {
                blockedExternal();
            }

            e.SanitizedUrl = null;
        };

        // What the white list drops by itself is counted too when it would have loaded something from outside.
        sanitizer.RemovingAttribute += (_, e) =>
        {
            if (e.Attribute.Name is "background" or "srcset" or "poster" && HasExternalUrl(e.Attribute.Value))
            {
                blockedExternal();
            }
        };
        sanitizer.RemovingStyle += (_, e) =>
        {
            if (HasExternalUrl(e.Style.Value))
            {
                blockedExternal();
            }
        };
        sanitizer.RemovingAtRule += (_, e) =>
        {
            if (HasExternalUrl(e.Rule.CssText))
            {
                blockedExternal();
            }
        };

        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is IElement element)
            {
                Harden(element, blockedExternal);
            }
        };

        return sanitizer;
    }

    private static void Harden(IElement element, Action blockedExternal)
    {
        // An address stays only where the element uses it: the link of <a>, the picture of <img>.
        if (element.LocalName != "a")
        {
            element.RemoveAttribute("href");
        }

        if (element.LocalName != "img")
        {
            element.RemoveAttribute("src");
        }

        if (element.LocalName == "a" && element.HasAttribute("href"))
        {
            element.SetAttribute("target", "_blank");
            element.SetAttribute("rel", "noopener noreferrer");
        }
        else
        {
            element.RemoveAttribute("target");
            element.RemoveAttribute("rel");
        }

        if (element.GetAttribute("style") is { } style)
        {
            var kept = DropDeclarations(style, blockedExternal);
            if (kept.Length == 0)
            {
                element.RemoveAttribute("style");
            }
            else
            {
                element.SetAttribute("style", kept);
            }
        }
    }

    /// <summary>The declarations of a <c>style</c> attribute without the ones that could load or run something.</summary>
    internal static string DropDeclarations(string style, Action blockedExternal)
    {
        var kept = new List<string>();
        foreach (var declaration in style.Split(';').Select(d => d.Trim()).Where(d => d.Length > 0))
        {
            if (!declaration.Contains(':', StringComparison.Ordinal))
            {
                continue;
            }

            if (OverlayDeclaration().IsMatch(declaration))
            {
                continue;
            }

            if (ActiveCss().IsMatch(declaration))
            {
                if (HasExternalUrl(declaration))
                {
                    blockedExternal();
                }

                continue;
            }

            kept.Add(declaration);
        }

        return string.Join("; ", kept);
    }

    /// <summary>
    /// A negative margin or indent pulls a part of the mail over another one (an invisible link over the "Cancel" button, text pushed out of sight): such a
    /// declaration is dropped. (Hiding by <c>opacity</c> and <c>visibility</c>, and every kind of positioning, is not allowed at all.)
    /// </summary>
    [GeneratedRegex(@"(?<![\w-])(margin(-top|-right|-bottom|-left)?|text-indent)\s*:[^;{}]*(?<![\w.])-\s*[\d.]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OverlayDeclaration();

    [GeneratedRegex(@"(?<![\w-])(margin(-top|-right|-bottom|-left)?|text-indent)\s*:[^;{}]*(?<![\w.])-\s*[\d.][^;{}]*;?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OverlayDeclarationInSheet();

    private static bool HasExternalUrl(string? text) =>
        text is not null && ExternalUrl().IsMatch(text);

    [GeneratedRegex(@"(https?:)?//[^\s)""']+|https?:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExternalUrl();

    private static string DropActiveStyleParts(string html, Action blockedExternal)
    {
        if (!html.Contains("<style", StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        return StyleElement().Replace(html, match =>
        {
            var css = match.Groups["css"].Value;
            var cleaned = ActiveCssDeclaration().Replace(css, _ =>
            {
                blockedExternal();
                return string.Empty;
            });
            cleaned = OverlayDeclarationInSheet().Replace(cleaned, string.Empty);
            return $"{match.Groups["open"].Value}{cleaned}</style>";
        });
    }

    [GeneratedRegex(@"(?<open><style\b[^>]*>)(?<css>.*?)</style\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex StyleElement();

    private static bool IsAllowedLink(string url) =>
        url.StartsWith('#')
        || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("tel:", StringComparison.OrdinalIgnoreCase);

    private static bool IsWebAddress(string url) =>
        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static bool IsExternal(string url) =>
        url.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("//", StringComparison.Ordinal)
        || url.StartsWith("ftp:", StringComparison.OrdinalIgnoreCase);

    private static bool IsAllowedDataImage(string url)
    {
        var match = DataImage().Match(url);
        if (!match.Success)
        {
            return false;
        }

        var base64 = match.Groups[2].Value;
        var approximateBytes = (long)base64.Length * 3 / 4;
        return approximateBytes <= IMessageHtmlSanitizer.MaxDataImageBytes;
    }

    private static readonly HashSet<string> VoidElements = new(StringComparer.Ordinal)
    {
        "area", "base", "basefont", "bgsound", "br", "col", "embed", "frame", "hr", "img", "input", "keygen", "link", "meta", "param", "source", "track", "wbr",
    };

    /// <summary>
    /// A cheap estimate, made before any parser is asked, of how deep the elements will be nested, so that hostile markup is turned away before a parser or a
    /// serializer walks it (a deep tree costs time that grows faster than its size and can exhaust the stack, which cannot be caught). It follows what the HTML
    /// parser does, and errs towards "deeper": <c>/&gt;</c> closes nothing except in svg and math (a parser ignores it on <c>&lt;div/&gt;</c>); an end tag closes
    /// only an element that is open (an unpaired one does nothing, so <c>&lt;div&gt;&lt;/i&gt;</c> is one level) and everything opened inside it; and the elements whose end tag
    /// may be left out (<c>p</c>, <c>li</c>, <c>td</c> ...) close their predecessor, as in a parser.
    /// </summary>
    private static bool TooDeep(string html)
    {
        var open = new List<string>();
        var foreign = 0; // open svg/math elements: their "/>" is honoured
        for (var i = 0; i < html.Length - 1; i++)
        {
            if (html[i] != '<')
            {
                continue;
            }

            var closing = html[i + 1] == '/';
            var nameStart = closing ? i + 2 : i + 1;
            if (nameStart >= html.Length || !char.IsAsciiLetter(html[nameStart]))
            {
                continue;
            }

            var nameEnd = nameStart;
            while (nameEnd < html.Length && html[nameEnd] is not (' ' or '\t' or '\n' or '\r' or '\f' or '/' or '>'))
            {
                nameEnd++;
            }

            var name = html[nameStart..nameEnd].ToLowerInvariant();
            if (closing)
            {
                var at = open.LastIndexOf(name);
                if (at >= 0 && !IsScopeBoundary(name) && open.Skip(at + 1).Any(IsScopeBoundary))
                {
                    // The parser looks for the element only up to the nearest cell, table, caption, object, template ...: further out an end tag closes nothing.
                    at = -1;
                }

                if (at >= 0 && IsFormatting(name))
                {
                    // The parser's "adoption agency": what was opened inside a formatting element when it is closed out of order stays open
                    // (<b><div></b> keeps the div), so only the element itself is taken off the count.
                    open.RemoveAt(at);
                }
                else if (at >= 0)
                {
                    foreign -= open.Skip(at).Count(IsForeign);
                    open.RemoveRange(at, open.Count - at);
                }

                continue;
            }

            if (VoidElements.Contains(name))
            {
                continue;
            }

            if (foreign > 0 && SelfClosed(html, nameEnd))
            {
                continue;
            }

            while (open.Count > 0 && ClosesImplicitly(open[^1], name))
            {
                open.RemoveAt(open.Count - 1);
            }

            open.Add(name);
            if (IsForeign(name))
            {
                foreign++;
            }

            if (open.Count > IMessageHtmlSanitizer.MaxNesting)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFormatting(string name) => name is "a" or "b" or "big" or "code" or "em" or "font" or "i" or "nobr" or "s" or "small" or "strike" or "strong" or "tt" or "u";

    private static bool IsScopeBoundary(string name) => name is "table" or "td" or "th" or "caption" or "object" or "template" or "applet" or "marquee" or "html" or "svg" or "math" or "foreignobject";

    private static bool IsForeign(string name) => name is "svg" or "math";

    /// <summary>Whether the tag that starts before <paramref name="from"/>'s attributes ends with "/&gt;" (only svg and math honour that).</summary>
    private static bool SelfClosed(string html, int from)
    {
        var end = html.IndexOf('>', from);
        return end > 0 && html[end - 1] == '/';
    }

    /// <summary>Whether a start tag <paramref name="next"/> ends the open <paramref name="top"/> by itself (an end tag that HTML lets the author leave out).</summary>
    private static bool ClosesImplicitly(string top, string next) => top switch
    {
        "p" or "li" or "dt" or "dd" or "option" or "optgroup" or "rt" or "rp" => top == next || (top == "dt" && next == "dd") || (top == "dd" && next == "dt") || (top == "p" && next is "div" or "ul" or "ol" or "blockquote" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "pre"),
        "td" or "th" => next is "td" or "th" or "tr" or "tbody" or "thead" or "tfoot",
        "tr" => next is "tr" or "tbody" or "thead" or "tfoot",
        "thead" or "tbody" or "tfoot" => next is "tbody" or "thead" or "tfoot",
        _ => false,
    };
}
