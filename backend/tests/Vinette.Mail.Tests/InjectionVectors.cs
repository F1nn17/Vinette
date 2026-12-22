using System.Text.Json;

namespace Vinette.Mail.Tests;

/// <summary>The corpus of tests/fixtures/injection/vectors.json (format in its README): text that tries to break out of its place (VIN-311).</summary>
internal static class InjectionVectors
{
    internal sealed record Vector(string Id, string Text, bool Literal = false)
    {
        public override string ToString() => Id;
    }

    private sealed record Corpus(Vector[] Vectors);

    private static readonly string File = Path.Combine(AppContext.BaseDirectory, "fixtures", "injection", "vectors.json");

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<Vector> All { get; } = JsonSerializer.Deserialize<Corpus>(System.IO.File.ReadAllText(File), Options)!.Vectors;

    public static TheoryData<string> Ids()
    {
        var data = new TheoryData<string>();
        foreach (var vector in All)
        {
            data.Add(vector.Id);
        }

        return data;
    }

    public static Vector Get(string id) => All.Single(v => v.Id == id);

    /// <summary>The lines of a text in the iCalendar or vCard form after unfolding (a line that starts with a space or a tab goes on the one before).</summary>
    public static List<string> UnfoldedLines(string text)
    {
        var lines = new List<string>();
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && lines.Count > 0)
            {
                lines[^1] += line[1..];
            }
            else
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    /// <summary>The name and parameters of a content line: what is before the first colon that is not inside quotes.</summary>
    public static string NameAndParameters(string line)
    {
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                quoted = !quoted;
            }
            else if (line[i] == ':' && !quoted)
            {
                return line[..i];
            }
        }

        return line;
    }
}
