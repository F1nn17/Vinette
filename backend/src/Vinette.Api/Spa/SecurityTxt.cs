using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;

namespace Vinette.Api.Spa;

/// <summary>Answers <c>/.well-known/security.txt</c> from <c>SecurityTxt:*</c> when the organization names its own contact; otherwise the static file is served.</summary>
public static class SecurityTxt
{
    private const string Address = "/.well-known/security.txt";
    private const string ExpiresField = "Expires: ";

    /// <summary>Add before the static files.</summary>
    public static IApplicationBuilder UseSecurityTxt(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var options = app.Services.GetRequiredService<IOptions<SecurityTxtOptions>>().Value;
        if (string.IsNullOrEmpty(options.Contact))
        {
            return app;
        }

        var content = Encoding.UTF8.GetBytes(Render(options, options.Expires ?? ShippedExpiry(app.Environment) ?? app.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(180)));
        return app.Use(async (context, next) =>
        {
            var method = context.Request.Method;
            if (!context.Request.Path.Equals(Address, StringComparison.Ordinal) || !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method)))
            {
                await next(context);
                return;
            }

            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.ContentLength = content.Length;
            if (HttpMethods.IsGet(method))
            {
                await context.Response.Body.WriteAsync(content, context.RequestAborted);
            }
        });
    }

    internal static string Render(SecurityTxtOptions options, DateTimeOffset expires)
    {
        var text = new StringBuilder().Append("Contact: ").Append(options.Contact).Append('\n');
        if (!string.IsNullOrEmpty(options.Policy))
        {
            text.Append("Policy: ").Append(options.Policy).Append('\n');
        }

        text.Append(ExpiresField).Append(expires.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append('\n');
        if (!string.IsNullOrEmpty(options.PreferredLanguages))
        {
            text.Append("Preferred-Languages: ").Append(options.PreferredLanguages).Append('\n');
        }

        return text.ToString();
    }

    private static DateTimeOffset? ShippedExpiry(IWebHostEnvironment environment)
    {
        var file = environment.WebRootFileProvider.GetFileInfo(Address);
        if (!file.Exists)
        {
            return null;
        }

        using var reader = new StreamReader(file.CreateReadStream());
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith(ExpiresField, StringComparison.Ordinal)
                && DateTimeOffset.TryParse(line.AsSpan(ExpiresField.Length), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires))
            {
                return expires;
            }
        }

        return null;
    }
}
