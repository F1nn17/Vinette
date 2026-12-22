using System.Text.Json;

namespace Vinette.Fuzz;

/// <summary>The starting inputs: the messages of the tests (fixtures and corpus) and the HTML of the XSS vectors.</summary>
public static class Corpus
{
    /// <param name="tests">The directory backend/tests.</param>
    /// <param name="output">Where mime/ and html/ are written.</param>
    public static void Write(string tests, string output)
    {
        var mime = Directory.CreateDirectory(Path.Combine(output, "mime")).FullName;
        var html = Directory.CreateDirectory(Path.Combine(output, "html")).FullName;
        foreach (var folder in new[] { "fixtures", "corpus" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(tests, folder), "*.eml"))
            {
                File.Copy(file, Path.Combine(mime, folder + "-" + Path.GetFileName(file)), overwrite: true);
            }
        }

        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(tests, "fixtures", "xss", "vectors.json")));
        foreach (var vector in vectors.RootElement.GetProperty("vectors").EnumerateArray())
        {
            File.WriteAllText(Path.Combine(html, vector.GetProperty("id").GetString()!), vector.GetProperty("html").GetString());
        }
    }
}
