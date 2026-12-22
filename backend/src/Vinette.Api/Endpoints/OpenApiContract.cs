using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Vinette.Api.Contacts;
using Vinette.Core.Mail;

namespace Vinette.Api.Endpoints;

/// <summary>
/// What the OpenAPI document says about the input the server accepts (VIN-298). The generator reads the types of the parameters, not the rules the
/// handlers check, so the document called "any string" what is a message id, "any number" what is a page size from 1 to 100, and it did not list the
/// parameters of the search at all. A client generated from it (and a fuzzer such as Schemathesis) then sends input the server rightly refuses with 400.
/// The rules below are the ones the handlers already enforce, written once from the same constants.
/// </summary>
public static class OpenApiContract
{
    /// <summary>The text of a message id: a folder name in base64url, the folder's <c>UIDVALIDITY</c> and the UID, no leading zeros ("MessageId.TryParse").</summary>
    public const string MessageIdPattern = @"^[A-Za-z0-9_-]+\.[1-9][0-9]{0,9}\.[1-9][0-9]{0,9}$";

    /// <summary>The address of a part of a message (<c>1.2.1</c>); the same expression as the one the download checks.</summary>
    public const string PartIdPattern = @"^[0-9]{1,4}(\.[0-9]{1,4}){0,31}$";

    private static readonly (string Path, string Name, int Min, int Max)[] PageSizes =
    [
        ("/api/v1/folders/{folder}/messages", "limit", 1, MessageListQuery.MaxLimit),
        ("/api/v1/labels/{name}/messages", "limit", 1, MessageListQuery.MaxLimit),
        ("/api/v1/recipients/suggestions", "limit", 1, SuggestionLimits.MaxCount),
        ("/api/v1/contacts", "limit", 1, ContactsEndpoints.MaxLimit),
        ("/api/v1/contacts", "offset", 0, int.MaxValue),
    ];

    /// <summary>The routes whose <c>{id}</c> is bound to a <c>MessageId</c> (a draft is a message in the drafts folder).</summary>
    private static readonly string[] MessageIdPrefixes = ["/api/v1/messages/{id}", "/api/v1/drafts/{id}"];

    /// <summary>The transformer registered with <c>AddOpenApi</c>.</summary>
    public static Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        Apply(document);
        return Task.CompletedTask;
    }

    /// <summary>Applies the rules to the document; public so that a test can run it on a small document.</summary>
    public static void Apply(OpenApiDocument document)
    {
        if (document.Paths is null)
        {
            return;
        }

        foreach (var (path, name, min, max) in PageSizes)
        {
            Constrain(document, path, name, _ => Integer(min, max == int.MaxValue ? null : max));
        }

        foreach (var path in document.Paths.Keys.Where(p => MessageIdPrefixes.Any(prefix => p.StartsWith(prefix, StringComparison.Ordinal))).ToList())
        {
            Constrain(document, path, "id", _ => new OpenApiSchema { Type = JsonSchemaType.String, Pattern = MessageIdPattern, MaxLength = 1100 });
        }

        Constrain(document, "/api/v1/messages/{id}/attachments/{partId}", "partId", _ => new OpenApiSchema { Type = JsonSchemaType.String, Pattern = PartIdPattern, MaxLength = 100 });
        foreach (var path in new[] { "/api/v1/folders/{folder}/messages", "/api/v1/labels/{name}/messages" })
        {
            Constrain(document, path, "order", _ => OneOf("newest", "oldest"));
            Constrain(document, path, "filter", _ => OneOf("all", "unread", "flagged"));
            Constrain(document, path, "in", _ => OneOf("all", "from", "subject", "body"));
        }

        Constrain(document, "/api/v1/contacts", "q", _ => new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 200 });
        Constrain(document, "/api/v1/contacts", "group", _ => new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 200 });
        Constrain(document, "/api/v1/folders/{folder}/export", "format", _ => OneOf("mbox", "zip"));

        DescribeSearch(document);
        DocumentBadRequest(document);
    }

    private static OpenApiSchema OneOf(params string[] values) => new() { Type = JsonSchemaType.String, Enum = [.. values.Select(v => (JsonNode)JsonValue.Create(v)!)] };

    private static OpenApiSchema Integer(int min, int? max) => new()
    {
        Type = JsonSchemaType.Integer,
        Format = "int32",
        Minimum = min.ToString(CultureInfo.InvariantCulture),
        Maximum = max?.ToString(CultureInfo.InvariantCulture),
    };

    private static void Constrain(OpenApiDocument document, string path, string name, Func<IOpenApiSchema?, OpenApiSchema> schema)
    {
        if (!document.Paths.TryGetValue(path, out var item) || item.Operations is null)
        {
            return;
        }

        foreach (var operation in item.Operations.Values)
        {
            foreach (var parameter in (operation.Parameters ?? []).OfType<OpenApiParameter>().Where(p => p.Name == name))
            {
                parameter.Schema = schema(parameter.Schema);
            }
        }
    }

    /// <summary>The search reads its query by hand (the same text is what a saved search keeps), so the generator saw no parameters at all.</summary>
    private static void DescribeSearch(OpenApiDocument document)
    {
        if (!document.Paths.TryGetValue("/api/v1/search", out var item) || item.Operations is null
            || !item.Operations.TryGetValue(HttpMethod.Get, out var operation) || operation.Parameters is { Count: > 0 })
        {
            return;
        }

        static OpenApiParameter Query(string name, OpenApiSchema schema, string description) =>
            new() { Name = name, In = ParameterLocation.Query, Required = false, Schema = schema, Description = description };

        var day = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date", Pattern = @"^\d{4}-\d{2}-\d{2}$" };
        var size = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64", Minimum = "0" };
        var flag = new OpenApiSchema { Type = JsonSchemaType.Boolean };

        operation.Parameters =
        [
            Query("q", new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = MessageSearch.MaxLength }, "Words separated by spaces; every one has to be found."),
            Query("in", OneOf("all", "from", "subject", "body"), "Where q is looked for (default all)."),
            Query("folder", new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = 500 }, MaxItems = MessageSearchRequest.MaxFolders }, "Folders to look in; repeat the parameter. Absent: all folders."),
            Query("from", new OpenApiSchema { Type = JsonSchemaType.String, MaxLength = MessageSearchRequest.MaxFromLength }, "Part of the sender's name or address."),
            Query("since", day, "From this day on (yyyy-MM-dd)."),
            Query("before", day, "Before this day (yyyy-MM-dd)."),
            Query("minSize", size, "Smallest size in bytes."),
            Query("maxSize", size, "Largest size in bytes; not below minSize."),
            Query("attachment", flag, "true: only messages with attachments."),
            Query("unread", flag, "true: only unread messages."),
            Query("flagged", flag, "true: only flagged messages."),
            Query("limit", Integer(1, MessageSearchRequest.MaxLimit), "How many messages to return."),
        ];
        operation.Description = string.IsNullOrEmpty(operation.Description)
            ? "At least one condition is needed (q, from, since, before, minSize, maxSize, attachment, unread or flagged); without one the answer is 400."
            : operation.Description;
    }

    /// <summary>
    /// Every operation that takes a path or query parameter can answer 400 for a value the server does not accept, and some documented only
    /// 200/401/404; the client generated from the document then did not know of the problem body.
    /// </summary>
    private static void DocumentBadRequest(OpenApiDocument document)
    {
        var operations = Operations(document).ToList();
        var known = operations.Select(o => o.Responses?.GetValueOrDefault("400")).FirstOrDefault(r => r is not null);
        if (known is null)
        {
            return;
        }

        foreach (var operation in operations)
        {
            var hasInput = (operation.Parameters ?? []).OfType<OpenApiParameter>().Any(p => p.In is ParameterLocation.Path or ParameterLocation.Query);
            if (hasInput && operation.Responses is not null && !operation.Responses.ContainsKey("400"))
            {
                operation.Responses["400"] = known;
            }
        }
    }

    private static IEnumerable<OpenApiOperation> Operations(OpenApiDocument document) =>
        document.Paths.Values.Where(item => item.Operations is not null).SelectMany(item => item.Operations!.Values);
}
