using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetArchTest.Rules;
using Vinette.Core.Mail;
using Vinette.Mail;

namespace Vinette.Api.Tests;

/// <summary>
/// The rules of ADR-0034 as tests: who may depend on whom between the three projects, where the mail protocol
/// libraries may appear, no blocking on tasks, and that every options class is validated at start-up.
/// An exception is a line in a list below with its reason; a new one needs the owner's agreement.
/// </summary>
public sealed class ModuleBoundariesTests
{
    private static readonly Assembly Core = typeof(IMailSession).Assembly;
    private static readonly Assembly Mail = typeof(MailMetrics).Assembly;
    private static readonly Assembly Api = typeof(Program).Assembly;

    // Libraries that belong to one layer only. Core has none of them; Mail has the mail ones and the sanitizer; Api has the web ones.
    private static readonly string[] WebStack = ["Microsoft.AspNetCore", "Fido2", "StackExchange.Redis", "OpenTelemetry"];
    private static readonly string[] MailStack = ["MailKit", "MimeKit", "HtmlSanitizer"];

    [Fact]
    public void Core_Depends_On_Neither_The_Other_Projects_Nor_Any_Library_Of_Theirs()
    {
        string[] forbidden = [.. WebStack, .. MailStack, "Vinette.Mail", "Vinette.Api"];

        var result = Types.InAssembly(Core).Should().NotHaveDependencyOnAny(forbidden).GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void Core_Has_No_Project_Or_Package_References()
    {
        // The project file is the ground truth: a reference added there is a decision, not an accident.
        var references = Core.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty)
            .Where(n => !n.StartsWith("System", StringComparison.Ordinal) && n != "netstandard" && n != "mscorlib");

        Assert.Empty(references);
    }

    [Fact]
    public void Mail_Depends_Only_On_Core_And_The_Mail_Libraries()
    {
        string[] forbidden = [.. WebStack, "Vinette.Api"];

        var result = Types.InAssembly(Mail).Should().NotHaveDependencyOnAny(forbidden).GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void The_Mail_Libraries_Appear_Nowhere_But_In_Mail()
    {
        string[] forbidden = ["MailKit", "MimeKit"];

        var core = Types.InAssembly(Core).Should().NotHaveDependencyOnAny(forbidden).GetResult();
        var api = Types.InAssembly(Api).Should().NotHaveDependencyOnAny(forbidden).GetResult();

        Assert.True(core.IsSuccessful, Describe(core));
        Assert.True(api.IsSuccessful, Describe(api));
    }

    // Api composes Mail (registration, metrics, the connection manager); everything that serves a request goes through the
    // Vinette.Core interfaces. These are the places that touch Vinette.Mail types, each for the reason on its line. (MetricsEndpoint and
    // TracingSetup read only the constant names of the meter and the activity source; the compiler copies them, so no type is touched.)
    private static readonly Dictionary<string, string> ApiTypesThatTouchMail = new(StringComparer.Ordinal)
    {
        ["Vinette.Api.Mail.MailServices"] = "registers the IMAP/SMTP implementations",
        ["Vinette.Api.Mail.MailConnectionCleanupService"] = "closes idle connections of Vinette.Mail.MailConnectionManager",
        ["Vinette.Api.SharedState.SharedStateServices"] = "swaps the connection-permit store for the Redis one",
        ["Vinette.Api.SharedState.RedisConnectionPermits"] = "implements Vinette.Mail.IConnectionPermits over Redis",
        ["Vinette.Api.Accounts.AccountEndpoints"] = "reads Vinette.Mail connection settings to check a second mailbox before saving it",
    };

    [Fact]
    public void Only_The_Composition_Code_In_Api_Touches_Vinette_Mail()
    {
        var found = Types.InAssembly(Api).That().HaveDependencyOn("Vinette.Mail").GetTypes()
            .Where(t => !IsCompilerGenerated(t))
            .Select(Owner)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var unexpected = found.Where(n => !ApiTypesThatTouchMail.ContainsKey(n)).ToList();
        var stale = ApiTypesThatTouchMail.Keys.Where(n => !found.Contains(n)).ToList();

        Assert.True(unexpected.Count == 0, "These Vinette.Api types depend on Vinette.Mail but are not in the list: " + string.Join(", ", unexpected));
        Assert.True(stale.Count == 0, "These entries no longer touch Vinette.Mail, remove them: " + string.Join(", ", stale));
    }

    // Redis is shared state (ADR-0011, ADR-0032): the code that talks to it lives in SharedState, plus the few stores that keep their data
    // in Redis next to their file version (a `Redis*` class beside the `File*` one) and the start-up checks. Everything else asks an interface.
    private static readonly Dictionary<string, string> ApiTypesThatTouchRedis = new(StringComparer.Ordinal)
    {
        ["Vinette.Api.Endpoints.RedisReadinessCheck"] = "the readiness probe pings Redis",
        ["Vinette.Api.Scheduling.RedisScheduledMailClaims"] = "claims of the scheduled queue (ADR-0032)",
        ["Vinette.Api.Scheduling.RedisScheduledMailStore"] = "the scheduled queue in Redis (ADR-0032)",
        ["Vinette.Api.Sessions.RedisSessionStore"] = "sessions in Redis (ADR-0011)",
        ["Vinette.Api.Sessions.SessionServices"] = "picks the session store",
    };

    [Fact]
    public void Redis_Is_Touched_Only_By_Shared_State_And_The_Listed_Redis_Stores()
    {
        var found = Types.InAssembly(Api).That().HaveDependencyOn("StackExchange.Redis").GetTypes()
            .Where(t => !IsCompilerGenerated(t))
            .Select(Owner)
            .Where(n => !n.StartsWith("Vinette.Api.SharedState.", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var unexpected = found.Where(n => !ApiTypesThatTouchRedis.ContainsKey(n)).ToList();
        var stale = ApiTypesThatTouchRedis.Keys.Where(n => !found.Contains(n)).ToList();

        Assert.True(unexpected.Count == 0, "These Vinette.Api types depend on StackExchange.Redis but are not in the list: " + string.Join(", ", unexpected));
        Assert.True(stale.Count == 0, "These entries no longer touch Redis, remove them: " + string.Join(", ", stale));
    }

    [Fact]
    public void Api_Does_Not_Depend_On_The_Test_Or_Tool_Projects()
    {
        var result = Types.InAssembly(Api).Should().NotHaveDependencyOnAny("Vinette.TestSupport", "Vinette.LoadTest", "Xunit").GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    // A `.Result`, `.Wait()` or `GetAwaiter().GetResult()` on a task blocks a thread of the pool and can deadlock (AGENTS.md §8).
    // A line below is a `.Result` that is not a task (name of the property it reads).
    private static readonly Dictionary<string, string> NotATaskResult = new(StringComparer.Ordinal)
    {
        ["Vinette.Core/Mail/SenderVerifier.cs"] = "`result.Result` is the verdict of a DKIM/SPF check, a plain string",
    };

    private static readonly Regex Blocking = new(@"\.Wait\(|\.WaitAll\(|\.WaitAny\(|GetAwaiter\(\)\s*\.GetResult\(\)|\.Result\b", RegexOptions.Compiled);

    [Fact]
    public void Nothing_In_The_Backend_Blocks_On_A_Task()
    {
        var offenders = new List<string>();
        foreach (var file in SourceFiles())
        {
            var relative = Relative(file);
            if (NotATaskResult.ContainsKey(relative))
            {
                continue;
            }

            var number = 0;
            foreach (var raw in File.ReadLines(file))
            {
                number++;
                var line = raw.TrimStart();
                if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith('*') || line.StartsWith("///", StringComparison.Ordinal))
                {
                    continue;
                }

                if (Blocking.IsMatch(line))
                {
                    offenders.Add($"{relative}:{number}");
                }
            }
        }

        Assert.True(offenders.Count == 0, "Blocking on a task (use await): " + string.Join(", ", offenders));
    }

    [Fact]
    public void Every_Entry_Of_The_Not_A_Task_List_Still_Exists()
    {
        foreach (var relative in NotATaskResult.Keys)
        {
            Assert.True(File.Exists(Path.Combine(SourceRoot(), relative.Replace('/', Path.DirectorySeparatorChar))), $"{relative} is gone, remove it from the list.");
        }
    }

    // Options with no rule to check (only free-form text or switches) and so no validator. A new options class with a limit,
    // a path or a duration needs a validator (or data annotations): a bad value must stop the start, not break a request.
    private static readonly Dictionary<string, string> OptionsWithoutValidator = new(StringComparer.Ordinal);

    [Fact]
    public void Every_Options_Class_Is_Validated_At_Start()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting("ENVIRONMENT", "Development"));
        var services = factory.Services;

        var options = Api.GetTypes().Concat(Mail.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false, IsPublic: true } && t.Name.EndsWith("Options", StringComparison.Ordinal))
            .Where(t => services.GetService(typeof(IOptions<>).MakeGenericType(t)) is not null)
            .ToList();

        Assert.NotEmpty(options);

        // An options class that is a property of another one (Auth:Oidc inside Auth) is checked by its owner.
        var nested = options.SelectMany(t => t.GetProperties()).Select(p => p.PropertyType).ToHashSet();
        options = options.Where(t => !nested.Contains(t)).ToList();

        var unvalidated = new List<string>();
        foreach (var type in options)
        {
            var validators = (System.Collections.IEnumerable)services.GetServices(typeof(IValidateOptions<>).MakeGenericType(type));
            if (!validators.Cast<object>().Any() && !OptionsWithoutValidator.ContainsKey(type.FullName ?? type.Name))
            {
                unvalidated.Add(type.FullName ?? type.Name);
            }
        }

        Assert.True(unvalidated.Count == 0, "Options without a validator: " + string.Join(", ", unvalidated));
    }

    private static bool IsCompilerGenerated(Type type) => type.Name.StartsWith('<') || type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false);

    // A nested or compiler-generated type counts for the type that holds it.
    private static string Owner(Type type)
    {
        var current = type;
        while (current.DeclaringType is not null)
        {
            current = current.DeclaringType;
        }

        return current.FullName ?? current.Name;
    }

    private static string Describe(NetArchTest.Rules.TestResult result) =>
        result.IsSuccessful ? string.Empty : "Forbidden dependencies in: " + string.Join(", ", (result.FailingTypeNames ?? []).Order(StringComparer.Ordinal));

    private static IEnumerable<string> SourceFiles() =>
        Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static string Relative(string file) => Path.GetRelativePath(SourceRoot(), file).Replace(Path.DirectorySeparatorChar, '/');

    private static string SourceRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src");
            if (Directory.Exists(Path.Combine(candidate, "Vinette.Api")))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("backend/src was not found above the test output directory.");
    }
}
