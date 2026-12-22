using Vinette.Api.Audit;

namespace Vinette.Api.SharedState;

/// <summary><c>dotnet Vinette.Api.dll admin &lt;command&gt;</c>: a decision that only the administrator takes. The application is not started for it.</summary>
internal static class AdminCommand
{
    public const string Name = "admin";
    public const string AcceptReset = "accept-shared-state-reset";

    /// <summary>The exit code: 0 done (or nothing to do), 1 it could not be done, 2 an unknown command.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, IReadOnlyList<string> arguments, TextWriter output, CancellationToken cancellationToken)
    {
        if (arguments.Count < 2 || arguments[1] != AcceptReset)
        {
            await output.WriteLineAsync($"Usage: admin {AcceptReset}".AsMemory(), cancellationToken).ConfigureAwait(false);
            return 2;
        }

        var epoch = services.GetRequiredService<SharedStateEpoch>();
        if (!epoch.Active)
        {
            await output.WriteLineAsync("No security state is kept in Redis with this configuration: there is nothing to accept. Run the command with the same settings as the application.".AsMemory(), cancellationToken).ConfigureAwait(false);
            return 1;
        }

        try
        {
            if (!await epoch.AcceptAsync(cancellationToken).ConfigureAwait(false))
            {
                await output.WriteLineAsync("The marker matches: the shared state was not reset, nothing was changed.".AsMemory(), cancellationToken).ConfigureAwait(false);
                return 0;
            }

            var documents = await epoch.SecondStepDocumentsAsync(cancellationToken).ConfigureAwait(false);
            services.GetRequiredService<IAuditLog>().Record(new AuditEvent(
                "shared_state.reset_accepted",
                "succeeded",
                Details: documents is null ? null : new Dictionary<string, string> { ["secondStepDocuments"] = documents.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
            await output.WriteLineAsync("Accepted: a new marker is written and signing in is open again. What was lost stays lost (docs/disaster-recovery.md).".AsMemory(), cancellationToken).ConfigureAwait(false);
            return 0;
        }
        catch (SharedStateUnavailableException exception)
        {
            await output.WriteLineAsync("Not done: " + exception.Message.AsMemory(), cancellationToken).ConfigureAwait(false);
            return 1;
        }
    }
}
