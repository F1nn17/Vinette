namespace Vinette.Core.Sessions;

/// <summary>
/// What a session was opened from, for the list of one's own sessions (VIN-331): the name of the browser and of the operating system,
/// each from a short fixed list. The User-Agent line itself is not kept.
/// </summary>
/// <param name="Browser">"Firefox", "Chrome" and so on; null when not recognised.</param>
/// <param name="System">"Windows", "Android" and so on; null when not recognised.</param>
public sealed record SessionDevice(string? Browser, string? System)
{
    // The order matters: browsers name the ones they are built on too (Edge says Chrome and Safari, Chrome says Safari).
    private static readonly (string Mark, string Name)[] Browsers =
    [
        ("Edg/", "Edge"), ("EdgA/", "Edge"), ("EdgiOS/", "Edge"), ("OPR/", "Opera"), ("YaBrowser/", "Yandex"), ("SamsungBrowser/", "Samsung Internet"),
        ("Firefox/", "Firefox"), ("FxiOS/", "Firefox"), ("CriOS/", "Chrome"), ("Chrome/", "Chrome"), ("Safari/", "Safari"),
    ];

    // Android says Linux, and iPhone and iPad say "like Mac OS X".
    private static readonly (string Mark, string Name)[] Systems =
    [
        ("Windows", "Windows"), ("Android", "Android"), ("iPhone", "iOS"), ("iPad", "iOS"), ("CrOS", "ChromeOS"), ("Mac OS X", "macOS"), ("Linux", "Linux"),
    ];

    public static SessionDevice FromUserAgent(string? userAgent)
    {
        var text = userAgent ?? string.Empty;
        return new SessionDevice(Find(Browsers, text), Find(Systems, text));
    }

    private static string? Find((string Mark, string Name)[] known, string text) =>
        known.FirstOrDefault(k => text.Contains(k.Mark, StringComparison.Ordinal)).Name;
}
