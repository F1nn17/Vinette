using Vinette.Fuzz;

namespace Vinette.Mail.Tests;

/// <summary>
/// The harness of the coverage-guided fuzzer (VIN-339) keeps working with every change: its starting inputs pass both targets, and its check of
/// cleaned HTML does notice what may not be there.
/// </summary>
public class FuzzTargetsTests
{
    [Fact]
    public void The_Starting_Inputs_Of_The_Fuzzer_Pass_Its_Targets()
    {
        var output = Directory.CreateTempSubdirectory("vinette-fuzz-").FullName;
        try
        {
            Corpus.Write(AppContext.BaseDirectory, output);
            foreach (var target in new[] { "mime", "html" })
            {
                var files = Directory.GetFiles(Path.Combine(output, target));
                Assert.NotEmpty(files);
                foreach (var file in files)
                {
                    FuzzTargets.Get(target)(File.ReadAllBytes(file));
                }
            }
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [Theory]
    [InlineData("<script>x</script>")]
    [InlineData("<svg><a href=\"https://e.example\">x</a></svg>")]
    [InlineData("<div onclick=\"x()\">x</div>")]
    [InlineData("<a href=\"javascript:x()\">x</a>")]
    [InlineData("<img src=\"https://e.example/p.png\">")]
    [InlineData("<img href=\"data:image/png;base64,iVBORw0KGgo=\">")]
    [InlineData("<div style=\"background:url(https://e.example/p.png)\">x</div>")]
    [InlineData("<style>@import 'https://e.example/a.css';</style>")]
    public void The_Check_Of_Cleaned_Html_Notices_What_May_Not_Be_There(string html) =>
        Assert.Throws<FuzzFindingException>(() => SanitizedHtmlOracle.CheckIncoming(html));
}
