namespace Vinette.Api.Mail;

/// <summary>
/// The folder in the address of an endpoint (<c>/folders/{folder}/messages</c>) is the full name the mail server has. Kestrel leaves an encoded slash
/// (<c>%2F</c>) in the path as it is, so a folder of a server whose separator is a slash ("Work/Reports", "shared/owner@example.org/Team") would arrive as
/// "Work%2FReports" and never be found. The slash is put back before the endpoint reads it.
/// </summary>
internal static class FolderRouteValues
{
    public static IApplicationBuilder UseVinetteFolderRoute(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (context.Request.RouteValues.TryGetValue("folder", out var value) && value is string folder)
            {
                context.Request.RouteValues["folder"] = Decode(folder);
            }

            await next(context).ConfigureAwait(false);
        });
    }

    internal static string Decode(string folder) =>
        folder.Contains("%2", StringComparison.Ordinal)
            ? folder.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase)
            : folder;
}
