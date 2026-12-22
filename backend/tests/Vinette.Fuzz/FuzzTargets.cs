using Vinette.Core.Mail;
using Vinette.Mail;

namespace Vinette.Fuzz;

/// <summary>What is fuzzed. A target takes one input and throws when the input is a finding.</summary>
public static class FuzzTargets
{
    // Lazy on purpose: see Program.cs.
    private static readonly Lazy<MimeMessageParser> Parser = new(() => new MimeMessageParser());
    private static readonly Lazy<MessageHtmlSanitizer> Sanitizer = new(() => new MessageHtmlSanitizer());

    private const string Picture = "data:image/png;base64,iVBORw0KGgo=";

    public static Action<byte[]> Get(string name) => name switch
    {
        "mime" => Mime,
        "html" => Html,
        _ => throw new ArgumentException($"Unknown fuzz target '{name}': mime or html (VINETTE_FUZZ_TARGET).", nameof(name)),
    };

    /// <summary>A whole message: read, its headers listed, its first attachments taken out, its HTML cleaned.</summary>
    public static void Mime(byte[] data)
    {
        // Every call is synchronous work on a memory stream: nothing here waits for anything outside.
        var parsed = Run(Parser.Value.ParseAsync(new MemoryStream(data, writable: false), CancellationToken.None));
        _ = Run(Parser.Value.ReadHeadersAsync(new MemoryStream(data, writable: false), CancellationToken.None));
        foreach (var attachment in parsed.Attachments.Take(3))
        {
            var content = Run(Parser.Value.ExtractAttachmentAsync(new MemoryStream(data, writable: false), attachment.PartId, CancellationToken.None));
            if (content is null)
            {
                throw new FuzzFindingException($"the listed attachment {attachment.PartId} cannot be taken out");
            }
        }

        Clean(parsed.Html);
    }

    /// <summary>HTML as it would stand in a message, and as the editor would send it.</summary>
    public static void Html(byte[] data)
    {
        var html = System.Text.Encoding.UTF8.GetString(data);
        Clean(html);
        SanitizedHtmlOracle.CheckOutgoing(Sanitizer.Value.SanitizeOutgoing(html).Html);
    }

    private static void Clean(string? html)
    {
        SanitizedHtmlOracle.CheckIncoming(Sanitizer.Value.Sanitize(html, null, MessageLimits.DefaultBodyChars).Html);
        // The other way through: inline pictures and pictures from the web are handed back as data by the caller.
        SanitizedHtmlOracle.CheckIncoming(Sanitizer.Value.Sanitize(html, _ => Picture, MessageLimits.DefaultBodyChars, _ => Picture).Html);
    }

    private static T Run<T>(Task<T> task) => task.GetAwaiter().GetResult();
}

/// <summary>An input made the code do what it must never do.</summary>
public sealed class FuzzFindingException(string message) : Exception(message);
