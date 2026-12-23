using System.Diagnostics;
using Vinette.Api.Configuration;
using Vinette.Api.Mail;
using Xunit.Sdk;

namespace Vinette.Api.Tests;

/// <summary>
/// The memory an import may hold (VIN-277, docs/performance.md): a zip of twenty mails of about 20 MB each (they compress to almost nothing, so the file is small and the
/// unpacked size is large), three mailboxes importing at once, and a cancellation halfway. The peak is read while the imports run: the live managed memory (after a collection, every 50 ms) and the working set of the process (which also holds garbage the collector has not taken yet).
/// The mail server is a stand-in that takes the bytes and drops them, so what is measured is the import's own memory.
/// The heap and the working set are those of the whole test process, so these tests run alone (VIN-348): what a neighbour allocates meanwhile would be counted as the import's.
/// </summary>
[Collection(MeasuresProcessMemory.Name)]
public sealed class ImportMemoryBudgetTests(ITestOutputHelper output)
{
    private const int MailCount = 20;
    private const int MailBodyBytes = 20 * 1024 * 1024;
    private const int Mailboxes = 3;

    // What a naive import holds for one mailbox: twenty-five mails of 20 MB in the batch (500 MB), several times over for three mailboxes. The budget is far below that and
    // is what the batching by bytes keeps: per import the mail being read, the same mail waiting in its own batch and the copy the mail server's client makes.
    private const long ManagedBudgetBytes = 160L * 1024 * 1024;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static TransferOptions Limits => new() { MaxMessageBytes = 25L * 1024 * 1024, MaxImportBytes = 128L * 1024 * 1024, MaxUnpackedBytes = 1024L * 1024 * 1024 };

    private sealed class Sampler : IDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;

        public Sampler(long baselineManaged, long baselineWorkingSet)
        {
            BaselineManaged = baselineManaged;
            BaselineWorkingSet = baselineWorkingSet;
            loop = Task.Run(async () =>
            {
                using var process = Process.GetCurrentProcess();
                while (!stop.IsCancellationRequested)
                {
                    // What is alive, not what is garbage that has not been collected yet: the collector gives that back when the memory is needed (and at once under a container limit).
                    PeakManaged = Math.Max(PeakManaged, GC.GetTotalMemory(forceFullCollection: true));
                    process.Refresh();
                    PeakWorkingSet = Math.Max(PeakWorkingSet, process.WorkingSet64);
                    await Task.Delay(50);
                }
            });
        }

        public long BaselineManaged { get; }

        public long BaselineWorkingSet { get; }

        public long PeakManaged { get; private set; }

        public long PeakWorkingSet { get; private set; }

        public long ManagedGrowth => Math.Max(0, PeakManaged - BaselineManaged);

        public long WorkingSetGrowth => Math.Max(0, PeakWorkingSet - BaselineWorkingSet);

        public void Dispose()
        {
            stop.Cancel();
            loop.GetAwaiter().GetResult();
            stop.Dispose();
        }
    }

    private static Sampler Start()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        return new Sampler(GC.GetTotalMemory(forceFullCollection: true), process.WorkingSet64);
    }

    private static async Task<ImportProgress> ImportAsync(FileStream zip, CancellationToken cancel, Action? afterTenthBatch = null)
    {
        var progress = new ImportProgress();
        var batches = 0;
        await ImportEngine.RunAsync(
            zip,
            ImportKind.Zip,
            Limits,
            new HeaderOnlyParser(),
            existing: null,
            async (batch, token) =>
            {
                // The mail server's client holds the mail while it sends it: one more copy of what is in the batch, then it is let go.
                var copy = batch.Sum(i => i.Content.Length);
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (++batches == 10)
                {
                    afterTenthBatch?.Invoke();
                }

                return (batch.Count, 0);
            },
            progress,
            CancellationToken.None,
            cancel);
        return progress;
    }

    [Fact]
    public async Task Twenty_Big_Mails_In_One_Zip_Imported_By_Three_Mailboxes_Stay_Inside_The_Memory_Budget()
    {
        var zips = Enumerable.Range(0, Mailboxes).Select(i => ImportFiles.Zip(MailCount, MailBodyBytes, $"box{i}-")).ToArray();
        try
        {
            output.WriteLine($"zip file: {zips[0].Length / 1024.0:F0} kB for {MailCount} mails of {MailBodyBytes / 1024 / 1024} MB unpacked");
            using var sampler = Start();

            var results = await Task.WhenAll(zips.Select(z => Task.Run(() => ImportAsync(z, Token), Token)));

            Assert.All(results, r =>
            {
                Assert.Equal(MailCount, r.Imported);
                Assert.Null(r.Stopped);
            });
            output.WriteLine($"managed peak growth {sampler.ManagedGrowth / 1024 / 1024} MB, working set peak growth {sampler.WorkingSetGrowth / 1024 / 1024} MB; unpacked in total {Mailboxes * MailCount * MailBodyBytes / 1024 / 1024} MB");
            Assert.True(sampler.ManagedGrowth < ManagedBudgetBytes, $"the managed memory grew by {sampler.ManagedGrowth / 1024 / 1024} MB");
        }
        finally
        {
            foreach (var zip in zips)
            {
                await zip.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_Cancellation_Halfway_Lets_Go_Of_The_Memory()
    {
        var zips = Enumerable.Range(0, Mailboxes).Select(i => ImportFiles.Zip(MailCount, MailBodyBytes, $"box{i}-")).ToArray();
        try
        {
            using var sampler = Start();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

            var tasks = zips.Select(z => Task.Run(() => ImportAsync(z, cancel.Token, cancel.Cancel), Token)).ToArray();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(tasks));

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var left = GC.GetTotalMemory(forceFullCollection: true) - sampler.BaselineManaged;
            output.WriteLine($"after the cancellation: {left / 1024 / 1024} MB above the start; peak growth {sampler.ManagedGrowth / 1024 / 1024} MB");
            Assert.True(left < 50L * 1024 * 1024, $"{left / 1024 / 1024} MB are still held after the cancellation");
            Assert.True(sampler.ManagedGrowth < ManagedBudgetBytes);
        }
        finally
        {
            foreach (var zip in zips)
            {
                await zip.DisposeAsync();
            }
        }
    }
}

/// <summary>Tests that measure the memory of the process: no other test runs while they do.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MeasuresProcessMemory
{
    public const string Name = "process memory";
}
