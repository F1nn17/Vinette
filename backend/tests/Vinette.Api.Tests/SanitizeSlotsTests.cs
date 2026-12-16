using Vinette.Api.Mail;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>
/// Cleaning a message is bounded in parallelism (HAI-1154 S1): a request that gives up waiting for a cleaner that keeps on working does not
/// give its slot back, so markup that takes long cannot pile up workers until nothing else can run.
/// </summary>
public sealed class SanitizeSlotsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Stuck(ManualResetEventSlim release) : IMessageHtmlSanitizer
    {
        public int Started;

        public SanitizedHtml Sanitize(string? html, Func<string, string?>? resolveContentId, int maxInputLength, Func<string, string?>? resolveExternalImage)
        {
            _ = Interlocked.Increment(ref Started);
            release.Wait(TimeSpan.FromSeconds(30));
            return new SanitizedHtml("done", 0, false, false);
        }

        public SanitizedHtml SanitizeOutgoing(string? html) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_Slot_Stays_Taken_Until_The_Cleaning_Has_Really_Ended_Even_If_The_Request_Gave_Up()
    {
        using var release = new ManualResetEventSlim();
        var stuck = new Stuck(release);
        var tight = TimeSpan.FromMilliseconds(100);
        var slots = new SemaphoreSlim(3); // its own: the real ones are shared with every other test that opens a message

        // Fill every slot with a cleaner that does not come back; each request gives up after its time and is answered as refused.
        var gaveUp = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => MessageEndpoints.SanitizeWithinTimeAsync(stuck, "<p>x</p>", null, 1000, Token, null, tight, slots)));
        Assert.All(gaveUp, result => Assert.True(result.Rejected));

        // The workers are still running, so one more request finds no slot and is told to come back, instead of starting yet another worker.
        _ = await Assert.ThrowsAsync<MailBusyException>(() => MessageEndpoints.SanitizeWithinTimeAsync(stuck, "<p>x</p>", null, 1000, Token, null, tight, slots));
        Assert.Equal(3, Volatile.Read(ref stuck.Started));

        // When the workers end, the slots come back.
        release.Set();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            try
            {
                var again = await MessageEndpoints.SanitizeWithinTimeAsync(stuck, "<p>x</p>", null, 1000, timeout.Token, null, TimeSpan.FromSeconds(5), slots);
                Assert.Equal("done", again.Html);
                return;
            }
            catch (MailBusyException)
            {
                await Task.Delay(50, timeout.Token);
            }
        }
    }
}
