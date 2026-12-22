using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vinette.Api.Storage;

namespace Vinette.Api.Tests;

/// <summary>VIN-294: the version number of the stored documents, the steps from an older shape to a newer one, and the refusal of a document that is too new.</summary>
public sealed class VersionedJsonTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static byte[] Utf8(string json) => Encoding.UTF8.GetBytes(json);

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    // Version 1 kept a single "name"; version 2 keeps "first" and "last".
    private sealed record Person(string First, string Last);

    private sealed record OldPerson(string Name);

    private static readonly Func<JsonObject, JsonObject> SplitName = document =>
    {
        var name = (string)document["name"]!;
        _ = document.Remove("name");
        var space = name.IndexOf(' ', StringComparison.Ordinal);
        document["first"] = space < 0 ? name : name[..space];
        document["last"] = space < 0 ? string.Empty : name[(space + 1)..];
        return document;
    };

    [Fact]
    public void A_Document_Is_Written_With_Its_Version_First()
    {
        var format = new VersionedJson<OldPerson>(Web);

        var text = Text(format.Serialize(new OldPerson("Ada Lovelace")));

        Assert.Equal(1, format.CurrentVersion);
        Assert.StartsWith("{\n  \"schemaVersion\": 1,", text.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Equal(new OldPerson("Ada Lovelace"), format.Deserialize(Utf8(text)));
    }

    [Fact]
    public void A_Document_Written_Before_The_Number_Existed_Is_Version_One_And_Reads_As_It_Did()
    {
        var format = new VersionedJson<OldPerson>(Web);

        Assert.Equal(new OldPerson("Ada"), format.Deserialize(Utf8("""{"name":"Ada"}""")));
    }

    [Fact]
    public void The_Property_Is_Plain_Json_So_An_Earlier_Reader_Of_The_Same_Shape_Ignores_It()
    {
        var bytes = new VersionedJson<OldPerson>(Web).Serialize(new OldPerson("Ada"));

        Assert.Equal(new OldPerson("Ada"), JsonSerializer.Deserialize<OldPerson>(bytes, Web)); // what the version before this one does
    }

    [Fact]
    public void An_Older_Document_Goes_Through_The_Steps_And_Is_Written_In_The_New_Version()
    {
        var format = new VersionedJson<Person>(Web, [SplitName]);

        var person = format.Deserialize(Utf8("""{"schemaVersion":1,"name":"Ada Lovelace"}"""));
        var again = format.Deserialize(Utf8("""{"name":"Grace Hopper"}""")); // before the number existed

        Assert.Equal(2, format.CurrentVersion);
        Assert.Equal(new Person("Ada", "Lovelace"), person);
        Assert.Equal(new Person("Grace", "Hopper"), again);
        Assert.Contains("\"schemaVersion\": 2", Text(format.Serialize(person!)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Document_Already_In_The_Current_Version_Is_Not_Migrated()
    {
        var format = new VersionedJson<Person>(Web, [_ => throw new InvalidOperationException("must not run")]);

        Assert.Equal(new Person("Ada", "Lovelace"), format.Deserialize(Utf8("""{"schemaVersion":2,"first":"Ada","last":"Lovelace"}""")));
    }

    [Fact]
    public void Several_Steps_Run_In_Order()
    {
        var format = new VersionedJson<Person>(
            Web,
            [
                SplitName,
                document =>
                {
                    document["last"] = ((string)document["last"]!).ToUpperInvariant(); // version 3 keeps the family name in capitals
                    return document;
                },
            ]);

        Assert.Equal(3, format.CurrentVersion);
        Assert.Equal(new Person("Ada", "LOVELACE"), format.Deserialize(Utf8("""{"name":"Ada Lovelace"}""")));
        Assert.Equal(new Person("Ada", "LOVELACE"), format.Deserialize(Utf8("""{"schemaVersion":2,"first":"Ada","last":"Lovelace"}""")));
    }

    [Fact]
    public void A_Document_Of_A_Newer_Version_Is_Refused_With_Both_Numbers_And_Is_Not_Read_As_Damaged()
    {
        var format = new VersionedJson<OldPerson>(Web);

        var refused = Assert.Throws<UnsupportedDocumentVersionException>(() => format.Deserialize(Utf8("""{"schemaVersion":2,"name":"Ada"}""")));

        Assert.Equal(2, refused.Found);
        Assert.Equal(1, refused.Supported);
        _ = Assert.IsAssignableFrom<InvalidOperationException>(refused); // not a JsonException: damaged and too new are different things
    }

    [Theory]
    [InlineData("""{"schemaVersion":0,"name":"Ada"}""")]
    [InlineData("""{"schemaVersion":-3,"name":"Ada"}""")]
    [InlineData("""{"schemaVersion":"1","name":"Ada"}""")]
    [InlineData("""{"schemaVersion":1.5,"name":"Ada"}""")]
    [InlineData("""{"schemaVersion":true,"name":"Ada"}""")]
    [InlineData("""["name"]""")]
    [InlineData("""12""")]
    [InlineData("""{"name":""")]
    [InlineData("")]
    public void A_Number_That_Is_Not_A_Version_Or_A_Document_That_Is_Not_An_Object_Is_Damaged(string json)
    {
        var format = new VersionedJson<OldPerson>(Web);

        _ = Assert.ThrowsAny<JsonException>(() => format.Deserialize(Utf8(json)));
        Assert.False(format.IsReadable(Utf8(json)));
    }

    [Fact]
    public void A_Document_That_Does_Not_Fit_The_Type_Is_Damaged_And_Null_Is_Nothing()
    {
        var format = new VersionedJson<OldPerson>(Web);

        _ = Assert.ThrowsAny<JsonException>(() => format.Deserialize(Utf8("""{"name":["not","a","string"]}""")));
        Assert.Null(format.Deserialize(Utf8("null")));
        Assert.False(format.IsReadable(Utf8("null")));
    }

    [Fact]
    public void Being_Readable_Does_Not_Hide_A_Document_That_Is_Too_New()
    {
        var format = new VersionedJson<OldPerson>(Web);

        // A move of files into Redis must stop on such a document (a rollback), not call it damaged and carry on.
        _ = Assert.Throws<UnsupportedDocumentVersionException>(() => format.IsReadable(Utf8("""{"schemaVersion":9,"name":"Ada"}""")));
    }

    [Fact]
    public async Task A_Stream_Reads_The_Same_Way()
    {
        var format = new VersionedJson<Person>(Web, [SplitName]);
        await using var stream = new MemoryStream(Utf8("""{"name":"Ada Lovelace"}"""));

        Assert.Equal(new Person("Ada", "Lovelace"), await format.DeserializeAsync(stream, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Characters_Outside_Ascii_Are_Written_As_The_Options_Say()
    {
        var relaxed = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var format = new VersionedJson<OldPerson>(relaxed);

        var text = Text(format.Serialize(new OldPerson("Анна <&>")));

        Assert.Contains("Анна <&>", text, StringComparison.Ordinal);
        Assert.Equal(new OldPerson("Анна <&>"), format.Deserialize(Utf8(text)));
    }
}
