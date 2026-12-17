using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;

namespace Vinette.Api.Auth;

/// <summary>How the change of a password ended.</summary>
public enum PasswordChangeOutcome
{
    /// <summary>The password is changed.</summary>
    Changed,

    /// <summary>The service says the old password is wrong.</summary>
    WrongPassword,

    /// <summary>The service refuses the new password (too weak, used before, ...).</summary>
    Refused,

    /// <summary>The service could not be reached or failed: nothing is known to have changed.</summary>
    Unavailable,
}

/// <summary>Changes the password of a mailbox where the administrator keeps it (ADR-0022).</summary>
public interface IPasswordChanger
{
    /// <summary>Whether the feature is on and set up.</summary>
    bool Enabled { get; }

    /// <summary>Asks for the change. The passwords are never logged and never put in an error.</summary>
    Task<PasswordChangeOutcome> ChangeAsync(string mailbox, string oldPassword, string newPassword, CancellationToken cancellationToken);
}

/// <summary>The service of the administrator, called over HTTP (see <see cref="PasswordChangeOptions.Url"/>).</summary>
public sealed partial class HttpPasswordChanger(IHttpClientFactory clients, IOptions<PasswordChangeOptions> options, ILogger<HttpPasswordChanger> logger) : IPasswordChanger
{
    /// <summary>The name of the HTTP client (no redirects, no proxy).</summary>
    public const string ClientName = "password-change";

    private const int MaxAnswerBytes = 4096;

    private readonly PasswordChangeOptions settings = options.Value;

    public bool Enabled => settings.Enabled;

    public async Task<PasswordChangeOutcome> ChangeAsync(string mailbox, string oldPassword, string newPassword, CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return PasswordChangeOutcome.Unavailable;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Url)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { user = mailbox, oldPassword, newPassword }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Secret);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.Timeout);
        try
        {
            using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return PasswordChangeOutcome.Changed;
            }

            var status = (int)response.StatusCode;
            if (status is >= 400 and < 500 && status is not (401 or 403 or 404 or 405 or 408 or 429))
            {
                var code = await ReadCodeAsync(response, timeout.Token).ConfigureAwait(false);
                return code == "wrong_password" ? PasswordChangeOutcome.WrongPassword : PasswordChangeOutcome.Refused;
            }

            // 401/403: Vinette itself is turned away (the secret is wrong); 404/405: the address is wrong; 429 and 5xx: not now. None says anything about the password.
            ServiceAnswered(logger, status);
            return PasswordChangeOutcome.Unavailable;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            ServiceFailed(logger, exception.GetType().Name);
            return PasswordChangeOutcome.Unavailable;
        }
    }

    /// <summary>The <c>code</c> of a JSON answer, if there is one (a bounded read: the service is trusted with the call, not with the memory).</summary>
    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[MaxAnswerBytes];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false)) > 0)
            {
                read += n;
            }

            using var json = JsonDocument.Parse(buffer.AsMemory(0, read));
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null;
        }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The password service answered {Status}: it did not take the request (check PasswordChange:Url and PasswordChange:Secret)")]
    private static partial void ServiceAnswered(ILogger logger, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The password service could not be reached ({Reason})")]
    private static partial void ServiceFailed(ILogger logger, string reason);
}
