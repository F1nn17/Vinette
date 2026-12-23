using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.Api.Tokens;
using Vinette.Api.TwoFactor;
using Vinette.Core.Sessions;
using Vinette.Core.Tokens;
using Vinette.Core.TwoFactor;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// VIN-276 (ADR-0032), against a real Redis and two independent "instances" (each with its own connection and its own store objects, sharing nothing but Redis): the four races of N-01 that
/// were written down in <see cref="AppTokenHardeningTests"/>, a revoked token that gets 401 on both instances, the second factor of N-06 (a code is not accepted twice, a stale write after
/// a rotation or a removal is refused, a pause longer than any lease changes nothing), and the move of the files into Redis and back.
/// </summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class RedisCasStoresTests(RedisFixture redis) : IAsyncLifetime
{
    private const string Alice = "alice@vinette.test";

    private static readonly DateTimeOffset Start = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly string prefix = $"cas-{Guid.NewGuid():N}:";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-cas-test-" + Guid.NewGuid().ToString("N"));
    private readonly List<ConnectionMultiplexer> connections = [];
    private readonly EphemeralDataProtectionProvider protection = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in connections)
        {
            await connection.DisposeAsync();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task A_Trusted_Browser_Is_Counted_And_Withdrawn_The_Same_For_Every_Instance()
    {
        var one = new Vinette.Api.Auth.RedisTrustedDeviceStore(await NewDocumentsAsync());
        var two = new Vinette.Api.Auth.RedisTrustedDeviceStore(await NewDocumentsAsync());
        var device = new Vinette.Api.Auth.TrustedDevice("hash", Start, Start.AddDays(180), 0);
        await one.UpdateAsync(Alice, _ => [device], Token);

        // Twenty failures counted on both at once: none is lost.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => (i % 2 == 0 ? one : two).UpdateAsync(Alice, current => [.. current.Select(d => d with { Failures = d.Failures + 1 })], Token)));

        Assert.Equal(20, Assert.Single(await two.GetAsync(Alice, Token)).Failures);
        await two.UpdateAsync(Alice, _ => [], Token);
        Assert.Empty(await one.GetAsync(Alice, Token));
    }

    private async Task<RedisCasDocuments> NewDocumentsAsync()
    {
        var connection = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString);
        connections.Add(connection);
        return new RedisCasDocuments(connection, Options.Create(new RedisOptions { KeyPrefix = prefix }));
    }

    private async Task<RedisAppTokenStore> NewTokensAsync() => new(await NewDocumentsAsync());

    private async Task<RedisTwoFactorStore> NewFactorsAsync() => new(await NewDocumentsAsync());

    private static AppTokenRecord Record(string id, DateTimeOffset expires, string address = Alice, byte password = 1, AppTokenWebhook? webhook = null, byte[]? hash = null) =>
        new(id, "script " + id, AppTokenScope.Read, address, [password], hash ?? [7], Start, expires, null, webhook);

    /// <summary>Instance A reads the document and waits; instance B does its change and finishes; then A goes on with what it read.</summary>
    private static async Task StaleAsync(Action<Func<Task>?> setPause, Func<Task> meanwhile, Func<Task> staleChange, TimeSpan? pause = null)
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        setPause(async () =>
        {
            read.TrySetResult();
            await go.Task;
        });
        var stale = Task.Run(staleChange, Token);
        await read.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        setPause(null);
        await meanwhile();
        if (pause is { } wait)
        {
            await Task.Delay(wait, Token); // longer than any lease: nothing depends on how long a step takes
        }

        go.SetResult();
        await stale;
    }

    // ---- VIN-308: the mailbox is tied to one person, however many instances sign them in at once ----

    [Fact]
    public async Task Sixteen_First_Sign_Ins_Through_Two_Instances_Tie_The_Mailbox_To_Exactly_One_Person()
    {
        var a = new Vinette.Api.Oidc.RedisOidcSubjectBindings(await NewDocumentsAsync());
        var b = new Vinette.Api.Oidc.RedisOidcSubjectBindings(await NewDocumentsAsync());

        var checks = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(
            () => (i % 2 == 0 ? a : b).CheckOrBindAsync(Alice, "https://sso.example.org", i < 8 ? "person-a" : "person-b", Start, Token), Token)));

        Assert.Equal(1, checks.Count(c => c == Vinette.Api.Oidc.SubjectCheck.Bound));
        Assert.Equal(7, checks.Count(c => c == Vinette.Api.Oidc.SubjectCheck.Matches));
        Assert.Equal(8, checks.Count(c => c == Vinette.Api.Oidc.SubjectCheck.Mismatch));
    }

    [Fact]
    public async Task A_Binding_Written_By_One_Instance_Is_Seen_By_The_Other_And_A_Reset_Frees_The_Mailbox()
    {
        var documents = await NewDocumentsAsync();
        var a = new Vinette.Api.Oidc.RedisOidcSubjectBindings(documents);
        var b = new Vinette.Api.Oidc.RedisOidcSubjectBindings(await NewDocumentsAsync());
        Assert.Equal(Vinette.Api.Oidc.SubjectCheck.Bound, await a.CheckOrBindAsync(Alice, "https://sso.example.org", "person-a", Start, Token));

        Assert.Equal(Vinette.Api.Oidc.SubjectCheck.Matches, await b.CheckOrBindAsync(Alice, "https://sso.example.org", "person-a", Start, Token));
        Assert.Equal(Vinette.Api.Oidc.SubjectCheck.Mismatch, await b.CheckOrBindAsync(Alice, "https://sso.example.org", "person-b", Start, Token));

        // the administrator's reset (docs/admin-guide.md): an empty document, as the sweeps leave it
        var id = Vinette.Api.Oidc.OidcSubjectDocument.IdOf(Alice);
        var stored = await documents.ReadAsync(Vinette.Api.Oidc.OidcSubjectDocument.Kind, id, Token);
        Assert.True(await documents.TryWriteAsync(Vinette.Api.Oidc.OidcSubjectDocument.Kind, id, stored.Version, [], Token));
        Assert.Equal(Vinette.Api.Oidc.SubjectCheck.Bound, await b.CheckOrBindAsync(Alice, "https://sso.example.org", "person-b", Start, Token));
    }

    // ---- N-01: the four races of the token files, refused ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Revoked_Token_Stays_Revoked_When_Another_Instance_Records_Its_Use()
    {
        var a = await NewTokensAsync();
        var b = await NewTokensAsync();
        _ = await a.AddAsync(Record("11111111", Start.AddDays(1)), 10, Start, Token);

        await StaleAsync(p => a.AfterRead = p, () => b.RemoveAsync(Alice, "11111111", Token), () => a.UpdateAsync(Alice, "11111111", t => t with { LastUsedAt = Start }, Token), TimeSpan.FromSeconds(2));

        Assert.Null(await (await NewTokensAsync()).FindAsync(a.MailboxPart(Alice), "11111111", Token));
        Assert.Empty(await a.ListAsync(Alice, Token));
    }

    [Fact]
    public async Task Two_Instances_Cannot_Both_Make_The_Last_Token_Of_A_Mailbox()
    {
        var a = await NewTokensAsync();
        var b = await NewTokensAsync();
        AddTokenResult fromA = default, fromB = default;

        await StaleAsync(
            p => a.AfterRead = p,
            async () => fromB = await b.AddAsync(Record("22222222", Start.AddDays(1)), 1, Start, Token),
            async () => fromA = await a.AddAsync(Record("11111111", Start.AddDays(1)), 1, Start, Token));

        _ = Assert.Single(await a.ListAsync(Alice, Token));
        Assert.Equal(AddTokenResult.Added, fromB);
        Assert.Equal(AddTokenResult.TooMany, fromA);
    }

    [Fact]
    public async Task A_New_Password_Given_By_One_Instance_Is_Not_Overwritten_By_Another_Instances_Late_Write()
    {
        var a = await NewTokensAsync();
        var b = await NewTokensAsync();
        _ = await a.AddAsync(Record("11111111", Start.AddDays(1), password: 1), 10, Start, Token);

        await StaleAsync(
            p => a.AfterRead = p,
            () => b.UpdateAsync(Alice, "11111111", t => t with { ProtectedPassword = [2] }, Token),
            () => a.UpdateAsync(Alice, "11111111", t => t with { LastUsedAt = Start }, Token));

        var kept = (await a.ListAsync(Alice, Token)).Single();
        Assert.Equal([2], kept.ProtectedPassword);
        Assert.Equal(Start, kept.LastUsedAt); // the late write was redone on the new document: both changes are there
    }

    [Fact]
    public async Task A_Webhook_Changed_By_The_User_Is_Not_Replaced_By_The_Switch_Off_Of_The_Old_One_Made_On_Another_Instance()
    {
        var a = await NewTokensAsync();
        var b = await NewTokensAsync();
        var old = new AppTokenWebhook("https://old.example/hook", [1], false, false, Start);
        var fresh = new AppTokenWebhook("https://new.example/hook", [2], false, false, Start.AddMinutes(1));
        _ = await a.AddAsync(Record("11111111", Start.AddDays(1), webhook: old), 10, Start, Token);

        await StaleAsync(
            p => a.AfterRead = p,
            () => b.UpdateAsync(Alice, "11111111", t => t with { Webhook = fresh }, Token),
            () => a.UpdateAsync(Alice, "11111111", t => WebhookRunner.SwitchOff(t, old.CreatedAt, Start), Token));

        // The switch-off was redone on the new document, found another webhook there (the old one failed, not this one) and left it alone.
        var kept = (await a.ListAsync(Alice, Token)).Single().Webhook;
        Assert.Equal("https://new.example/hook", kept?.Url);
        Assert.Equal([2], kept?.ProtectedSecret);
        Assert.Null(kept?.DisabledAt);
    }

    [Fact]
    public async Task Other_Tokens_Of_The_Mailbox_Are_Kept_When_One_Is_Revoked_Under_A_Stale_Write()
    {
        var a = await NewTokensAsync();
        var b = await NewTokensAsync();
        _ = await a.AddAsync(Record("11111111", Start.AddDays(1)), 10, Start, Token);
        _ = await a.AddAsync(Record("22222222", Start.AddDays(1)), 10, Start, Token);

        await StaleAsync(p => a.AfterRead = p, () => b.RemoveAsync(Alice, "11111111", Token), () => a.UpdateAsync(Alice, "22222222", t => t with { LastUsedAt = Start }, Token));

        Assert.Equal(["22222222"], (await a.ListAsync(Alice, Token)).Select(t => t.Id));
    }

    [Fact]
    public async Task Many_Instances_Making_Tokens_At_Once_Never_Pass_The_Cap()
    {
        var stores = new[] { await NewTokensAsync(), await NewTokensAsync(), await NewTokensAsync() };
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => stores[i % 3].AddAsync(Record(i.ToString("x8", System.Globalization.CultureInfo.InvariantCulture), Start.AddDays(1)), 5, Start, Token), Token)));

        Assert.Equal(5, results.Count(r => r == AddTokenResult.Added));
        Assert.Equal(5, (await stores[0].ListAsync(Alice, Token)).Count);
    }

    [Fact]
    public async Task A_Revoked_Token_Gets_No_Answer_On_Either_Instance_And_Other_Tokens_Go_On_Working()
    {
        var a = await NewTokensAsync();
        var b = await NewTokensAsync();
        var serviceA = NewService(a);
        var serviceB = NewService(b);
        var (revoked, revokedText) = Issue(a, "aaaaaaaa");
        var (kept, keptText) = Issue(a, "bbbbbbbb");
        _ = await a.AddAsync(revoked, 10, Start, Token);
        _ = await a.AddAsync(kept, 10, Start, Token);
        Assert.NotNull(await serviceA.AuthenticateAsync(revokedText, null, Token));
        Assert.NotNull(await serviceB.AuthenticateAsync(revokedText, null, Token));

        Assert.True(await serviceA.RevokeAsync(Alice, "aaaaaaaa", Token)); // the answer of the revoke is the moment

        Assert.Null(await serviceA.AuthenticateAsync(revokedText, null, Token));
        Assert.Null(await serviceB.AuthenticateAsync(revokedText, null, Token));
        Assert.NotNull(await serviceA.AuthenticateAsync(keptText, null, Token));
        Assert.NotNull(await serviceB.AuthenticateAsync(keptText, null, Token));
    }

    [Fact]
    public async Task A_Sweep_On_One_Instance_Does_Not_Bring_Back_What_Another_Removed_And_Is_Safe_To_Repeat()
    {
        var a = await NewTokensAsync();
        var b = await NewTokensAsync();
        _ = await a.AddAsync(Record("11111111", Start.AddHours(1)), 10, Start, Token);
        _ = await a.AddAsync(Record("22222222", Start.AddHours(48)), 10, Start, Token);
        _ = await a.AddAsync(Record("33333333", Start.AddHours(1), "bob@vinette.test", webhook: new AppTokenWebhook("https://h.example/x", [1], false, false, Start)), 10, Start, Token);

        var both = await Task.WhenAll(a.RemoveExpiredAsync(Start.AddHours(2), Token), b.RemoveExpiredAsync(Start.AddHours(2), Token));

        Assert.Equal(2, both.Sum(removed => removed.Count)); // each ended token was removed (and reported) by exactly one of them
        Assert.Equal(["22222222"], (await a.ListAsync(Alice, Token)).Select(t => t.Id));
        Assert.Empty(await a.ListWithWebhooksAsync(Token));
        Assert.Empty(await b.RemoveExpiredAsync(Start.AddHours(2), Token));
    }

    // ---- N-06: the second factor -------------------------------------------------------------------------------------------------------------------------

    private async Task<(TwoFactorService Service, RedisTwoFactorStore Store)> NewFactorServiceAsync()
    {
        var store = await NewFactorsAsync();
        var service = new TwoFactorService(
            store,
            protection,
            new TwoFactorTickets(protection, TimeProvider.System),
            Options.Create(new TwoFactorOptions()),
            Options.Create(new BrandingOptions()),
            TimeProvider.System,
            new RecoveryCodeHasher(1_000));
        return (service, store);
    }

    /// <summary>A mailbox with a passkey (a second factor that needs no secret to be opened) and its recovery codes, in clear text.</summary>
    private static async Task<IReadOnlyList<string>> SeedAsync(TwoFactorService service, RedisTwoFactorStore store)
    {
        _ = await store.UpdateAsync(Alice, r => r with { UserHandle = "handle", Passkeys = [new StoredPasskey("credential-1", "Phone", "key", 0, Start, null)] }, Token);
        return await service.RegenerateRecoveryCodesAsync(Alice, Token) ?? throw new InvalidOperationException("no codes");
    }

    [Fact]
    public async Task A_Recovery_Code_Is_Not_Accepted_Twice_Even_When_Two_Instances_Get_It_At_The_Same_Moment()
    {
        var (a, storeA) = await NewFactorServiceAsync();
        var (b, _) = await NewFactorServiceAsync();
        var codes = await SeedAsync(a, storeA);
        var other = codes[1];

        var passed = new List<SecondFactorKind>();
        await StaleAsync(
            p => storeA.AfterRead = p,
            async () => passed.Add(await b.VerifyCodeAsync(Alice, codes[0], Token)),
            async () => passed.Add(await a.VerifyCodeAsync(Alice, codes[0], Token)),
            TimeSpan.FromSeconds(2));

        Assert.Equal(1, passed.Count(k => k == SecondFactorKind.RecoveryCode));
        Assert.Equal(1, passed.Count(k => k == SecondFactorKind.None));
        Assert.Equal(SecondFactorKind.RecoveryCode, await b.VerifyCodeAsync(Alice, other, Token)); // the other codes are untouched
        Assert.Equal(SecondFactorKind.None, await a.VerifyCodeAsync(Alice, codes[0], Token));
        Assert.Equal(TwoFactorService.RecoveryCodesLeft(await a.GetAsync(Alice, Token)), codes.Count - 2);
    }

    [Fact]
    public async Task Parallel_Tries_Of_One_Recovery_Code_On_Two_Instances_Pass_Exactly_Once()
    {
        var (a, storeA) = await NewFactorServiceAsync();
        var (b, _) = await NewFactorServiceAsync();
        var codes = await SeedAsync(a, storeA);

        var kinds = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => (i % 2 == 0 ? a : b).VerifyCodeAsync(Alice, codes[0], Token), Token)));

        Assert.Equal(1, kinds.Count(k => k == SecondFactorKind.RecoveryCode));
    }

    [Fact]
    public async Task A_Code_Checked_Before_The_Codes_Were_Made_Again_Is_Refused_After_It()
    {
        var (a, storeA) = await NewFactorServiceAsync();
        var (b, _) = await NewFactorServiceAsync();
        var codes = await SeedAsync(a, storeA);
        IReadOnlyList<string>? fresh = null;
        var kind = SecondFactorKind.RecoveryCode;

        await StaleAsync(
            p => storeA.AfterRead = p,
            async () => fresh = await b.RegenerateRecoveryCodesAsync(Alice, Token),
            async () => kind = await a.VerifyCodeAsync(Alice, codes[0], Token));

        Assert.Equal(SecondFactorKind.None, kind); // the old set was replaced before the commit of this one
        Assert.Equal(SecondFactorKind.RecoveryCode, await a.VerifyCodeAsync(Alice, fresh![0], Token));
    }

    [Fact]
    public async Task A_Stale_Use_Of_A_Code_Cannot_Bring_Back_A_Factor_That_Was_Removed()
    {
        var (a, storeA) = await NewFactorServiceAsync();
        var (_, storeB) = await NewFactorServiceAsync();
        var codes = await SeedAsync(a, storeA);
        var kind = SecondFactorKind.RecoveryCode;

        await StaleAsync(
            p => storeA.AfterRead = p,
            () => storeB.UpdateAsync(Alice, r => TwoFactorService.WithoutRecoveryIfLast(r with { Passkeys = [] }), Token), // the last factor goes, and the codes with it
            async () => kind = await a.VerifyCodeAsync(Alice, codes[0], Token));

        var record = await a.GetAsync(Alice, Token);
        Assert.Equal(SecondFactorKind.None, kind);
        Assert.False(record.HasSecondFactor);
        Assert.Empty(record.ProtectedRecoveryCodes);
        Assert.Empty(record.RecoveryCodeHashes);
    }

    [Fact]
    public async Task A_Passkey_Counter_Written_Late_Does_Not_Overwrite_A_Credential_That_Was_Added()
    {
        var (a, storeA) = await NewFactorServiceAsync();
        var (_, storeB) = await NewFactorServiceAsync();
        _ = await SeedAsync(a, storeA);
        var added = new StoredPasskey("credential-2", "Laptop", "key", 0, Start, null);

        await StaleAsync(
            p => storeA.AfterRead = p,
            () => storeB.UpdateAsync(Alice, r => r with { Passkeys = [.. r.Passkeys, added] }, Token),
            () => storeA.UpdateAsync(Alice, r => r with { Passkeys = [.. r.Passkeys.Select(p => p.Id == "credential-1" ? p with { SignCount = 5 } : p)] }, Token));

        var record = await storeA.GetAsync(Alice, Token);
        Assert.Equal(["credential-1", "credential-2"], record.Passkeys.Select(p => p.Id));
        Assert.Equal(5u, record.Passkeys[0].SignCount);
    }

    [Fact]
    public async Task A_Mailbox_Without_A_Document_Has_No_Second_Factor_And_Redis_Away_Is_An_Error_Not_An_Empty_Document()
    {
        var (_, store) = await NewFactorServiceAsync();
        Assert.False((await store.GetAsync("nobody@vinette.test", Token)).HasSecondFactor);

        var configuration = ConfigurationOptions.Parse("127.0.0.1:1");
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 300;
        configuration.SyncTimeout = 300;
        configuration.AsyncTimeout = 300;
        var away = await ConnectionMultiplexer.ConnectAsync(configuration);
        connections.Add(away);
        var lost = new RedisTwoFactorStore(new RedisCasDocuments(away, Options.Create(new RedisOptions { KeyPrefix = prefix })));

        _ = await Assert.ThrowsAsync<TwoFactorUnavailableException>(() => lost.GetAsync(Alice, Token));
        _ = await Assert.ThrowsAsync<TwoFactorUnavailableException>(() => lost.UpdateAsync(Alice, r => r with { TotpLastStep = 1 }, Token));
    }

    // ---- the move of the files into Redis and back --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Token_Files_Move_Into_Redis_As_They_Are_And_Back_Without_Leaving_A_Copy_In_Redis()
    {
        var settings = Options.Create(new SettingsOptions { Path = directory });
        using var files = new FileAppTokenStore(settings);
        _ = await files.AddAsync(Record("11111111", Start.AddDays(1), password: 3), 10, Start, Token);
        _ = await files.AddAsync(Record("22222222", Start.AddDays(2), "bob@vinette.test"), 10, Start, Token);
        var tokenDirectory = Path.Combine(directory, "app-tokens");
        var documents = await NewDocumentsAsync();
        var store = new RedisAppTokenStore(documents);
        var migration = new RedisDocumentMigration(RedisAppTokenStore.Kind, tokenDirectory, RedisAppTokenStore.IsDocument, 32, documents, NullLogger<RedisDocumentMigration>.Instance);

        Assert.Equal(2, await migration.ImportAsync(Token));

        Assert.Equal([3], (await store.ListAsync(Alice, Token)).Single().ProtectedPassword);
        Assert.Empty(Directory.GetFiles(tokenDirectory, "*.json"));
        Assert.Equal(2, Directory.GetFiles(tokenDirectory, "*.json.migrated").Length);
        Assert.Equal(0, await migration.ImportAsync(Token)); // nothing to do the second time

        // Revoked in Redis, then the way back: the revoked token is not in the files, and Redis holds nothing afterwards.
        Assert.True(await store.RemoveAsync(Alice, "11111111", Token));
        Assert.Equal(1, await migration.ExportAsync(Token));
        using var back = new FileAppTokenStore(settings);
        Assert.Empty(await back.ListAsync(Alice, Token));
        Assert.Equal(["22222222"], (await back.ListAsync("bob@vinette.test", Token)).Select(t => t.Id));
        Assert.Empty(await store.ListAsync("bob@vinette.test", Token));
        Assert.Empty(await documents.IdsAsync(RedisAppTokenStore.Kind, Token));
    }

    [Fact]
    public async Task A_Damaged_File_Stops_The_Move_Instead_Of_Being_Skipped()
    {
        var factorDirectory = Path.Combine(directory, "two-factor");
        _ = Directory.CreateDirectory(factorDirectory);
        var id = RedisTwoFactorStore.IdOf(Alice);
        await File.WriteAllTextAsync(Path.Combine(factorDirectory, id + ".json"), "{ broken", Token);
        var documents = await NewDocumentsAsync();
        var migration = new RedisDocumentMigration(RedisTwoFactorStore.Kind, factorDirectory, RedisTwoFactorStore.IsDocument, 64, documents, NullLogger<RedisDocumentMigration>.Instance);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => migration.ImportAsync(Token));

        Assert.True(File.Exists(Path.Combine(factorDirectory, id + ".json"))); // left where it was
        Assert.Empty(await documents.IdsAsync(RedisTwoFactorStore.Kind, Token));
    }

    [Fact]
    public async Task A_Second_Factor_File_Moves_Into_Redis_And_Keeps_Its_Used_Recovery_Codes_Used()
    {
        var settings = Options.Create(new SettingsOptions { Path = directory });
        using var files = new FileTwoFactorStore(settings);
        _ = await files.UpdateAsync(Alice, r => r with { UserHandle = "handle", TotpLastStep = 42, ProtectedRecoveryCodes = ["one"] }, Token);
        var documents = await NewDocumentsAsync();
        var migration = new RedisDocumentMigration(RedisTwoFactorStore.Kind, Path.Combine(directory, "two-factor"), RedisTwoFactorStore.IsDocument, 64, documents, NullLogger<RedisDocumentMigration>.Instance);

        Assert.Equal(1, await migration.ImportAsync(Token));

        var record = await new RedisTwoFactorStore(documents).GetAsync(Alice, Token);
        Assert.Equal(42, record.TotpLastStep);
        Assert.Equal(["one"], record.ProtectedRecoveryCodes);
    }

    [Fact]
    public async Task A_Redis_Document_With_Encrypted_Recovery_Codes_Takes_A_Code_And_Keeps_The_Rest_As_Hashes()
    {
        var (service, store) = await NewFactorServiceAsync();
        var protector = protection.CreateProtector("Vinette.TwoFactor.Secrets.v1");
        var codes = RecoveryCodes.Generate();
        _ = await store.UpdateAsync(Alice, r => r with
        {
            UserHandle = "handle",
            Passkeys = [new StoredPasskey("credential-1", "Phone", "key", 0, Start, null)],
            ProtectedRecoveryCodes = [.. codes.Select(c => Convert.ToBase64String(protector.Protect(System.Text.Encoding.UTF8.GetBytes(RecoveryCodes.Normalize(c)!))))],
        }, Token);

        Assert.Equal(SecondFactorKind.RecoveryCode, await service.VerifyCodeAsync(Alice, codes[2], Token));

        var record = await service.GetAsync(Alice, Token);
        Assert.Empty(record.ProtectedRecoveryCodes);
        Assert.Equal(codes.Count - 1, record.RecoveryCodeHashes.Count);
        Assert.Equal(SecondFactorKind.None, await service.VerifyCodeAsync(Alice, codes[2], Token));
        Assert.Equal(SecondFactorKind.RecoveryCode, await service.VerifyCodeAsync(Alice, codes[7], Token));
    }

    [Fact]
    public async Task A_Document_Of_The_New_Version_Moves_Between_Files_And_Redis_With_Its_Hashes()
    {
        var settings = Options.Create(new SettingsOptions { Path = directory });
        using var files = new FileTwoFactorStore(settings);
        var hash = new RecoveryCodeHasher(1_000).Hash("K7QF29XMPD");
        _ = await files.UpdateAsync(Alice, r => r with { UserHandle = "handle", RecoveryCodeHashes = [hash] }, Token);
        var documents = await NewDocumentsAsync();
        var migration = new RedisDocumentMigration(RedisTwoFactorStore.Kind, Path.Combine(directory, "two-factor"), RedisTwoFactorStore.IsDocument, 64, documents, NullLogger<RedisDocumentMigration>.Instance);

        Assert.Equal(1, await migration.ImportAsync(Token));
        Assert.Equal([hash], (await new RedisTwoFactorStore(documents).GetAsync(Alice, Token)).RecoveryCodeHashes);

        Assert.Equal(1, await migration.ExportAsync(Token)); // the way back keeps them too (an older version of Vinette cannot read them: docs/upgrade.md)
        using var again = new FileTwoFactorStore(settings);
        Assert.Equal([hash], (await again.GetAsync(Alice, Token)).RecoveryCodeHashes);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------------------------------------

    private static AppTokenService NewService(RedisAppTokenStore store) =>
        new(
            store,
            new PlainProtector(),
            Options.Create(new AppTokensOptions { Enabled = true }),
            new InMemoryAppTokenLimiter(TimeProvider.System),
            new NoAudit(),
            new FixedTime(Start));

    /// <summary>A token record and its text: the secret is made here, so no key-like value is written in the source.</summary>
    private static (AppTokenRecord Record, string Text) Issue(RedisAppTokenStore store, string id)
    {
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var record = Record(id, Start.AddDays(1), hash: SHA256.HashData(Encoding.ASCII.GetBytes(secret)));
        return (record, "vnt_" + store.MailboxPart(Alice) + "_" + id + "_" + secret);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class PlainProtector : ICredentialProtector
    {
        public ReadOnlyMemory<byte> Protect(string password) => Encoding.UTF8.GetBytes(password);

        public string Unprotect(ReadOnlyMemory<byte> protectedPassword) => Encoding.UTF8.GetString(protectedPassword.Span);
    }

    private sealed class NoAudit : IAuditLog
    {
        public void Record(AuditEvent audit)
        {
        }
    }
}
