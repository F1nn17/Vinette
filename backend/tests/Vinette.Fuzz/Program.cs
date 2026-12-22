// The fuzz harness (VIN-339). Three commands:
//   (none)                        run by libfuzzer-dotnet; the target is named by VINETTE_FUZZ_TARGET (mime | html). Needs instrumented assemblies.
//   replay <target> <file|dir>... run the inputs once each, to reproduce a finding. Needs assemblies that are NOT instrumented.
//   corpus <fixtures> <out>       make the starting corpus (<out>/mime, <out>/html) from the fixtures of the tests.
using SharpFuzz;
using Vinette.Fuzz;

switch (args)
{
    case ["replay", var target, .. var paths]:
        var run = FuzzTargets.Get(target);
        foreach (var file in paths.SelectMany<string, string>(p => Directory.Exists(p) ? Directory.EnumerateFiles(p).Order(StringComparer.Ordinal) : new[] { p }))
        {
            Console.WriteLine(file);
            run(File.ReadAllBytes(file));
        }

        return 0;

    case ["corpus", var fixtures, var output]:
        Corpus.Write(fixtures, output);
        return 0;

    default:
        // Nothing of an instrumented assembly may run before LibFuzzer.Run has mapped the shared memory the instrumentation writes to: such a call
        // dies with an access violation before the first input. That is why the targets create their objects lazily.
        var name = Environment.GetEnvironmentVariable("VINETTE_FUZZ_TARGET") ?? string.Empty;
        var fuzz = FuzzTargets.Get(name);
        Fuzzer.LibFuzzer.Run(span => fuzz(span.ToArray()));
        return 0;
}
