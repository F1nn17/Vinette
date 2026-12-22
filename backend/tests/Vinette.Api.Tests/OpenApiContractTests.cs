using System.Text.RegularExpressions;
using Microsoft.OpenApi;
using Vinette.Api.Endpoints;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>
/// What the OpenAPI document says about the input (VIN-298): the page sizes, the message id and the search parameters are the rules the handlers check,
/// and a client or a fuzzer made from the document must not send what the server refuses. The checked-in document is compared with the code in CI
/// (<c>make check-openapi</c>); here the rules are tested on a small document, and the patterns against the code they describe.
/// </summary>
public sealed class OpenApiContractTests
{
    [Theory]
    [InlineData("INBOX", 1u, 1u)]
    [InlineData("Отправленные", 4000000000u, 7u)]
    [InlineData("Archive/2026", 3u, 4294967295u)]
    public void The_Message_Id_Pattern_Accepts_What_A_Message_Id_Writes(string folder, uint uidValidity, uint uid)
    {
        var text = new MessageId(folder, uidValidity, uid).ToString();

        Assert.Matches(OpenApiContract.MessageIdPattern, text);
        Assert.True(MessageId.TryParse(text, out _));
    }

    [Theory]
    [InlineData("SU5CT1g.01.1")]
    [InlineData("SU5CT1g.1.0")]
    [InlineData("SU5CT1g.1")]
    [InlineData("SU5CT1g.1.1.1")]
    [InlineData("SU5CT1g.+1.1")]
    [InlineData("a b.1.1")]
    [InlineData(".1.1")]
    public void The_Message_Id_Pattern_Refuses_What_Is_Not_A_Spelling_Of_An_Id(string text)
    {
        Assert.DoesNotMatch(OpenApiContract.MessageIdPattern, text);
        Assert.False(MessageId.TryParse(text, out _));
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("1.2.1", true)]
    [InlineData("1.2.", false)]
    [InlineData("a", false)]
    [InlineData("12345", false)]
    public void The_Part_Pattern_Is_The_One_The_Download_Checks(string text, bool fits) =>
        Assert.Equal(fits, Regex.IsMatch(text, OpenApiContract.PartIdPattern));

    [Fact]
    public void The_Rules_Are_Written_Into_The_Document()
    {
        var document = Document(
            ("/api/v1/folders/{folder}/messages", Operation(Parameter("folder", ParameterLocation.Path), Parameter("limit", ParameterLocation.Query))),
            ("/api/v1/messages/{id}/headers", Operation(Parameter("id", ParameterLocation.Path))),
            ("/api/v1/drafts/{id}", Operation(Parameter("id", ParameterLocation.Path))),
            ("/api/v1/search", Operation()),
            ("/api/v1/me", Operation()));
        document.Paths["/api/v1/messages/{id}/headers"].Operations![HttpMethod.Get].Responses!["400"] = new OpenApiResponse { Description = "Bad Request" };

        OpenApiContract.Apply(document);

        var limit = Parameter(document, "/api/v1/folders/{folder}/messages", "limit");
        Assert.Equal(JsonSchemaType.Integer, limit.Schema!.Type);
        Assert.Equal("1", limit.Schema.Minimum);
        Assert.Equal("100", limit.Schema.Maximum);
        Assert.Equal(OpenApiContract.MessageIdPattern, Parameter(document, "/api/v1/messages/{id}/headers", "id").Schema!.Pattern);
        Assert.Equal(OpenApiContract.MessageIdPattern, Parameter(document, "/api/v1/drafts/{id}", "id").Schema!.Pattern);

        // Where there is something to refuse, 400 is documented (copied from the one the document already knows); where there is nothing, it is not.
        Assert.True(document.Paths["/api/v1/folders/{folder}/messages"].Operations![HttpMethod.Get].Responses!.ContainsKey("400"));
        Assert.True(document.Paths["/api/v1/drafts/{id}"].Operations![HttpMethod.Get].Responses!.ContainsKey("400"));
        Assert.False(document.Paths["/api/v1/me"].Operations![HttpMethod.Get].Responses!.ContainsKey("400"));

        var search = document.Paths["/api/v1/search"].Operations![HttpMethod.Get].Parameters!.OfType<OpenApiParameter>().ToDictionary(p => p.Name!, p => p);
        Assert.Equal(["q", "in", "folder", "from", "since", "before", "minSize", "maxSize", "attachment", "unread", "flagged", "limit"], search.Keys);
        Assert.Equal("200", search["limit"].Schema!.Maximum);
    }

    [Fact]
    public void A_Search_That_Has_Parameters_Is_Left_As_It_Is()
    {
        var document = Document(("/api/v1/search", Operation(Parameter("q", ParameterLocation.Query))));

        OpenApiContract.Apply(document);

        Assert.Single(document.Paths["/api/v1/search"].Operations![HttpMethod.Get].Parameters!);
    }

    private static OpenApiDocument Document(params (string Path, OpenApiOperation Operation)[] paths)
    {
        var document = new OpenApiDocument { Paths = [] };
        foreach (var (path, operation) in paths)
        {
            document.Paths[path] = new OpenApiPathItem { Operations = new Dictionary<HttpMethod, OpenApiOperation> { [HttpMethod.Get] = operation } };
        }

        return document;
    }

    private static OpenApiOperation Operation(params OpenApiParameter[] parameters) => new()
    {
        Parameters = [.. parameters],
        Responses = new OpenApiResponses { ["200"] = new OpenApiResponse { Description = "OK" } },
    };

    private static OpenApiParameter Parameter(string name, ParameterLocation place) =>
        new() { Name = name, In = place, Required = place == ParameterLocation.Path, Schema = new OpenApiSchema { Type = JsonSchemaType.String } };

    private static OpenApiParameter Parameter(OpenApiDocument document, string path, string name) =>
        document.Paths[path].Operations![HttpMethod.Get].Parameters!.OfType<OpenApiParameter>().Single(p => p.Name == name);
}
