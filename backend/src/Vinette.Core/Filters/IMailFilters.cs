using Vinette.Core.Mail;

namespace Vinette.Core.Filters;

/// <summary>The filters are not there: not set up, or the server (ManageSieve) cannot be reached or turned the sign-in away. Nothing was changed.</summary>
public sealed class FiltersUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The mailbox has a script that Vinette did not write; Vinette does not replace it.</summary>
public sealed class FiltersForeignScriptException() : Exception("The mailbox has a script of its own.");

/// <summary>The server did not accept the script (it does not know an action, the folder, and so on).</summary>
public sealed class FiltersRejectedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The rules, the automatic answer and the forwarding of a mailbox, kept as a Sieve script on the mail server through ManageSieve (ADR-0024). Vinette
/// writes one script of its own ("vinette") and never touches a script that is not its.
/// </summary>
public interface IMailFilters
{
    /// <summary>Whether this is set up on this installation.</summary>
    bool Enabled { get; }

    /// <summary>What the mailbox has now.</summary>
    Task<FiltersState> GetAsync(MailCredentials credentials, CancellationToken cancellationToken);

    /// <summary>Writes the settings as the mailbox's script and makes it the active one.</summary>
    /// <exception cref="FiltersForeignScriptException">There is a script that is not Vinette's.</exception>
    /// <exception cref="FiltersRejectedException">The server found the script wrong.</exception>
    Task SaveAsync(MailCredentials credentials, FilterSettings settings, CancellationToken cancellationToken);
}
