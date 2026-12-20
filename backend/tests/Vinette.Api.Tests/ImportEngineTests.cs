using System.Text;
using Vinette.Api.Configuration;
using Vinette.Api.Mail;

namespace Vinette.Api.Tests;

/// <summary>The import's reading and batching (VIN-277), without a mail server: batches are bounded by bytes, a zip is counted by what it really unpacks to, a repeat adds nothing.</summary>
public sealed class ImportEngineTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Recorder
    {
        public List<int> BatchCounts { get; } = [];

        public List<long> BatchBytes { get; } = [];

        public HashSet<string> Ids { get; } = [];

        public Task<(int Done, int Failed)> AppendAsync(IReadOnlyList<ImportItem> batch, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            BatchCounts.Add(batch.Count);
            BatchBytes.Add(batch.Sum(i => (long)i.Content.Length));
            foreach (var item in batch)
            {
                var text = Encoding.ASCII.GetString(item.Content, 0, Math.Min(item.Content.Length, 300));
                _ = Ids.Add(text.Split("Message-ID: <")[1].Split('>')[0]);
            }

            return Task.FromResult((batch.Count, 0));
        }
    }

    private static Task<ImportProgress> RunAsync(Stream file, TransferOptions limits, Recorder recorder, IReadOnlySet<string>? existing = null)
    {
        var progress = new ImportProgress();
        return Run();

        async Task<ImportProgress> Run()
        {
            await ImportEngine.RunAsync(file, ImportEngine.Detect(file), limits, new HeaderOnlyParser(), existing, recorder.AppendAsync, progress, CancellationToken.None, Token);
            return progress;
        }
    }

    [Fact]
    public async Task Batches_Are_Bounded_By_Bytes_Not_Only_By_Count()
    {
        using var zip = ImportFiles.Zip(count: 12, bodyBytes: 300_000);
        var recorder = new Recorder();

        var progress = await RunAsync(zip, new TransferOptions { BatchBytes = 1_000_000 }, recorder);

        Assert.Equal(12, progress.Imported);
        Assert.All(recorder.BatchBytes, b => Assert.True(b <= 1_000_000, $"a batch of {b} bytes"));
        Assert.Equal(12, recorder.BatchCounts.Sum());
        Assert.True(recorder.BatchCounts.Count >= 4, "12 mails of 300 kB do not fit three to a batch of 1 MB without crossing it");
    }

    [Fact]
    public async Task A_Mail_Bigger_Than_A_Batch_Goes_Alone_And_Small_Mails_Are_Still_Cut_At_Twenty_Five()
    {
        using var big = ImportFiles.Zip(count: 3, bodyBytes: 2_000_000);
        var bigRecorder = new Recorder();
        _ = await RunAsync(big, new TransferOptions { BatchBytes = 1_000_000 }, bigRecorder);
        using var small = ImportFiles.Zip(count: 60, bodyBytes: 100);
        var smallRecorder = new Recorder();
        _ = await RunAsync(small, new TransferOptions(), smallRecorder);

        Assert.Equal([1, 1, 1], bigRecorder.BatchCounts);
        Assert.Equal([25, 25, 10], smallRecorder.BatchCounts);
    }

    [Fact]
    public async Task The_Unpacked_Budget_Counts_What_Is_Really_Read_And_Ends_The_Import_With_What_Was_Done()
    {
        using var zip = ImportFiles.Zip(count: 10, bodyBytes: 400_000);
        var recorder = new Recorder();

        var progress = await RunAsync(zip, new TransferOptions { MaxUnpackedBytes = 1_300_000 }, recorder);

        Assert.Equal(ImportStops.UnpackedLimit, progress.Stopped);
        Assert.Equal(3, progress.Imported); // three whole mails fit in 1.3 MB; the fourth crosses it and is not put in
        Assert.Equal(3, recorder.Ids.Count);
    }

    [Fact]
    public async Task Putting_The_Same_File_In_Again_Adds_Nothing()
    {
        var recorder = new Recorder();
        using (var first = ImportFiles.Zip(count: 5, bodyBytes: 500))
        {
            var progress = await RunAsync(first, new TransferOptions(), recorder);
            Assert.Equal(5, progress.Imported);
        }

        using var again = ImportFiles.Zip(count: 5, bodyBytes: 500);
        var second = await RunAsync(again, new TransferOptions(), new Recorder(), existing: recorder.Ids);

        Assert.Equal(0, second.Imported);
        Assert.Equal(5, second.Skipped);
        Assert.Equal(5, second.Duplicates);
        Assert.Null(second.Stopped);
    }

    [Fact]
    public async Task A_File_That_Is_Half_Put_In_Is_Finished_By_Putting_It_In_Again()
    {
        var recorder = new Recorder();
        using (var partial = ImportFiles.Zip(count: 10, bodyBytes: 400_000))
        {
            var stopped = await RunAsync(partial, new TransferOptions { MaxUnpackedBytes = 1_300_000 }, recorder);
            Assert.Equal(ImportStops.UnpackedLimit, stopped.Stopped);
        }

        var second = new Recorder();
        using var whole = ImportFiles.Zip(count: 10, bodyBytes: 400_000);
        var progress = await RunAsync(whole, new TransferOptions(), second, existing: recorder.Ids);

        Assert.Equal(3, progress.Duplicates);
        Assert.Equal(7, progress.Imported);
        Assert.Null(progress.Stopped);
        Assert.Empty(second.Ids.Intersect(recorder.Ids));
    }

    [Fact]
    public async Task The_Time_Limit_Ends_The_Import_With_A_Partial_Result_Not_An_Error()
    {
        using var zip = ImportFiles.Zip(count: 10, bodyBytes: 1000);
        using var stop = new CancellationTokenSource();
        var recorder = new Recorder();
        var progress = new ImportProgress();

        await ImportEngine.RunAsync(
            zip,
            ImportKind.Zip,
            new TransferOptions { BatchBytes = 1024 },
            new HeaderOnlyParser(),
            null,
            async (batch, token) =>
            {
                var outcome = await recorder.AppendAsync(batch, token);
                if (recorder.Ids.Count >= 4)
                {
                    await stop.CancelAsync();
                }

                return outcome;
            },
            progress,
            stop.Token,
            Token);

        Assert.Equal(ImportStops.Timeout, progress.Stopped);
        Assert.InRange(progress.Imported, 4, 5);
        Assert.Equal(progress.Imported, recorder.Ids.Count);
    }

    [Fact]
    public async Task A_Client_That_Goes_Away_Ends_The_Import_With_A_Cancellation()
    {
        using var zip = ImportFiles.Zip(count: 10, bodyBytes: 1000);
        using var cancel = new CancellationTokenSource();
        var recorder = new Recorder();
        var progress = new ImportProgress();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImportEngine.RunAsync(
            zip,
            ImportKind.Zip,
            new TransferOptions { BatchBytes = 1024 },
            new HeaderOnlyParser(),
            null,
            async (batch, token) =>
            {
                var outcome = await recorder.AppendAsync(batch, token);
                await cancel.CancelAsync();
                return outcome;
            },
            progress,
            CancellationToken.None,
            cancel.Token));

        Assert.Null(progress.Stopped);
        Assert.Equal(1, progress.Imported);
    }

    [Fact]
    public async Task Mail_Over_The_Limit_Of_One_Import_Is_Counted_As_Skipped()
    {
        using var zip = ImportFiles.Zip(count: 8, bodyBytes: 100);
        var recorder = new Recorder();

        var progress = await RunAsync(zip, new TransferOptions { MaxImportMessages = 3 }, recorder);

        Assert.Equal(3, progress.Imported);
        Assert.Equal(5, progress.Skipped);
    }

    [Theory]
    [InlineData("<a@b>", "a@b")]
    [InlineData("  <a@b> ", "a@b")]
    [InlineData("a@b", "a@b")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_Message_Id_Is_Compared_Without_Brackets(string? raw, string? expected) => Assert.Equal(expected, ImportEngine.NormalizeId(raw));
}
