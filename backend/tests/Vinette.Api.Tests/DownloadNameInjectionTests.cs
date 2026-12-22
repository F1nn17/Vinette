using System.Text.Json;
using Vinette.Api.Mail;

namespace Vinette.Api.Tests;

/// <summary>A file name with a line break or a quote in it must stay one header value (VIN-311, ASVS 5.0 1.3.x); the corpus is the one of the mail tests.</summary>
public sealed class DownloadNameInjectionTests
{
    private sealed record Vector(string Id, string Text);

    private sealed record Corpus(Vector[] Vectors);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static TheoryData<string> Ids()
    {
        var corpus = JsonSerializer.Deserialize<Corpus>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "injection", "vectors.json")), Options)!;
        var data = new TheoryData<string>();
        foreach (var vector in corpus.Vectors)
        {
            data.Add(vector.Id);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void A_Download_Name_Cannot_Start_A_Header_Or_End_The_Value(string id)
    {
        var corpus = JsonSerializer.Deserialize<Corpus>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "injection", "vectors.json")), Options)!;
        var text = corpus.Vectors.Single(v => v.Id == id).Text;

        string header;
        try
        {
            header = TransferNames.Attachment(text);
        }
        catch (FormatException)
        {
            return; // refused
        }

        Assert.DoesNotContain('\r', header);
        Assert.DoesNotContain('\n', header);
        Assert.All(header, c => Assert.True(c >= ' ' || c == '\t', "a control character in the header"));
        Assert.StartsWith("attachment;", header, StringComparison.Ordinal);
        Assert.DoesNotContain("filename=\"x\"", header.Replace("\\\"", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal); // a quote that is not escaped would end the value
    }
}
