using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

// Deviates from RootNamespace because each model supplies its own builder, server and storage.
namespace Assimalign.Cohesion.Database.Tests;

// The login with a password. The client and the checks of the stored records follow RFC 5802 and
// use nothing of the engine's own calculation.
public sealed partial class DatabaseContractTests
{
    private const string firstPassword = "correct horse battery stäple";
    private const string secondPassword = "correct horse battery Stäple";

    private static readonly DeclaredPrincipal _deploy = new("Deploy", DatabaseRole.Owner, Password: firstPassword);

    // Deriving a key is slow on purpose, so the tests derive each one once.
    private static readonly ConcurrentDictionary<(string Password, string Salt), byte[]> _passwordKeys = new();

    [Theory(DisplayName = "Cohesion Test [Database] - A client that proves a password becomes its principal, however it writes the name")]
    [InlineData("Deploy", DatabaseRole.Owner, "n,,")]
    [InlineData("deploy", DatabaseRole.Writer, "n,,")]
    // This one knows channel binding and was not offered it.
    [InlineData("DEPLOY", DatabaseRole.Reader, "y,,")]
    public async Task Login_RightPassword_ShouldBecomeThePrincipal(string name, DatabaseRole role, string header)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, [.. _principals, _deploy with { Role = role }]))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.AcceptPasswords = true;
            }).BuildAsync(token);
        var server = engine.Servers.Single();
        await server.StartAsync(token);
        await using var client = await PasswordClient.ConnectAsync(listener, "Sales", name, token, header);

        // Act
        (await client.BeginAsync()).ShouldBeNull();
        var answer = await client.FinishAsync(client.Prove(firstPassword));

        // Assert: the session has the stored name and the database as its issuer.
        client.Methods.ShouldBe(["scram-sha-256"]);
        answer.ShouldBe(new LoginAnswer(IsProven: true));
        var session = server.Sessions.ShouldHaveSingleItem();
        session.Role.ShouldBe(role);
        var identity = session.Principal.ShouldNotBeNull().Identities.ShouldHaveSingleItem();
        (identity.IsAuthenticated, identity.AuthenticationType, identity.Name).ShouldBe((true, "Password", "Deploy"));
        var claim = identity.Claims.ShouldHaveSingleItem();
        (claim.Type, claim.Value, claim.Issuer).ShouldBe(("sub", "Deploy", "Sales"));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A client without the right password is refused and cannot find out why")]
    [InlineData("deploy", secondPassword)]
    [InlineData("stranger", firstPassword)]
    [InlineData("clerk", firstPassword)]
    [InlineData(" ", firstPassword)]
    public async Task Login_WrongPassword_ShouldNotSayWhy(string name, string password)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await StartPasswordServerAsync(listener, token);
        await using var client = await PasswordClient.ConnectAsync(listener, "Sales", name, token);

        // Act: the server asks every name for a proof, with a salt of the same size and the same rounds.
        (await client.BeginAsync()).ShouldBeNull();
        var answer = await client.FinishAsync(client.Prove(password));

        // Assert
        client.Salt.Length.ShouldBe(16);
        answer.ShouldBe(new LoginAnswer(false, ProtocolErrorCode.AuthenticationFailed, null, $"Authentication failed for principal '{name}'."));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A name without a password has a salt that stays, as one with a password has")]
    public async Task Login_NameWithoutPassword_ShouldKeepItsSalt()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Act
            string[] first = await ReadSaltsAsync(declared: true, ("Sales", "stranger"), ("Sales", "STRANGER"), ("Sales", "visitor"),
                ("Sales", "clerk"), ("Reports", "stranger"), ("Sales", "Deploy"), ("Reports", "Deploy"));
            string[] second = await ReadSaltsAsync(declared: false, ("Sales", "Stranger"), ("Sales", "clerk"), ("Sales", "deploy"));

            // Assert
            first[1].ShouldBe(first[0]);
            first.Distinct().Count().ShouldBe(6);
            second.ShouldBe([first[0], first[3], first[5]]);
        }
        finally { Directory.Delete(root, recursive: true); }

        async Task<string[]> ReadSaltsAsync(bool declared, params (string Database, string Name)[] logins)
        {
            await using var listener = new InMemoryConnectionListener();
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            if (declared)
            {
                builder.AddDatabase("Sales", database => AddPrincipals(database, [.. _principals, _deploy]))
                    .AddDatabase("Reports", database => AddPrincipals(database, [_deploy]));
            }

            await using var engine = await builder.AddServer(options =>
            {
                options.Listener = listener;
                options.AcceptPasswords = true;
            }).BuildAsync(token);
            await engine.Servers.Single().StartAsync(token);
            var salts = new string[logins.Length];
            for (int i = 0; i < logins.Length; i++)
            {
                await using var client = await PasswordClient.ConnectAsync(listener, logins[i].Database, logins[i].Name, token);
                (await client.BeginAsync()).ShouldBeNull();
                salts[i] = Convert.ToBase64String(client.Salt);
            }
            return salts;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A login is refused when any byte of the client's messages is changed")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_ChangedMessage_ShouldBeRefused(bool isLast)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await StartPasswordServerAsync(listener, token);
        int changes = 0;

        for (int position = 0; isLast ? position < PasswordClient.LastLength : position < PasswordClient.FirstLength; position++)
        {
            // Another letter, the other case of the letter, and a byte that is no text.
            foreach (byte mask in new byte[] { 0x01, 0x20, 0x80 })
            {
                await using var client = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);

                // Act
                var answer = await client.BeginAsync(first =>
                {
                    first.Length.ShouldBe(PasswordClient.FirstLength);
                    if (!isLast) { first[position] ^= mask; }
                });
                answer ??= await client.FinishAsync(client.Prove(firstPassword), last =>
                {
                    last.Length.ShouldBe(PasswordClient.LastLength);
                    if (isLast) { last[position] ^= mask; }
                });

                // Assert
                answer.Value.IsProven.ShouldBeFalse($"byte {position}, mask {mask}");
                answer.Value.Error.ShouldNotBeNull().ShouldBeOneOf(ProtocolErrorCode.AuthenticationFailed, ProtocolErrorCode.ProtocolViolation);
                changes++;
            }
        }

        // Assert
        changes.ShouldBe(3 * (isLast ? PasswordClient.LastLength : PasswordClient.FirstLength));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - The messages of an earlier login do not log anybody in again")]
    public async Task Login_RepeatedMessages_ShouldBeRefused()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await StartPasswordServerAsync(listener, token);
        await using var client = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);
        (await client.BeginAsync()).ShouldBeNull();
        string last = client.Prove(firstPassword);
        (await client.FinishAsync(last)).ShouldBe(new LoginAnswer(IsProven: true));

        // Act: the first message of every login of this client is the same.
        await using var copy = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);
        (await copy.BeginAsync()).ShouldBeNull();
        var answer = await copy.FinishAsync(last);

        // Assert
        copy.Salt.ShouldBe(client.Salt);
        answer.ShouldBe(new LoginAnswer(false, ProtocolErrorCode.AuthenticationFailed, null, "Authentication failed for principal 'deploy'."));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A client that sends something else than its proof is refused")]
    public async Task Login_PingForTheProof_ShouldBeRefused()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await StartPasswordServerAsync(listener, token);
        await using var client = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);
        (await client.BeginAsync()).ShouldBeNull();

        // Act
        var answer = await client.SendAsync(ProtocolMessageType.Ping, []);

        // Assert
        answer.ShouldBe(new LoginAnswer(false, ProtocolErrorCode.ProtocolViolation, null, "Expected an authenticate response but received Ping."));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A server with an authenticator that also takes passwords lets the client choose")]
    public async Task Login_AuthenticatorAndPasswords_ShouldTakeBoth()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var caller = CreateCaller("svc-app");
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, [.. _principals, _deploy]))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = new BadgeAuthenticator(caller);
                options.AcceptPasswords = true;
            }).BuildAsync(token);
        var server = engine.Servers.Single();
        await server.StartAsync(token);
        await using var badge = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);
        await using var password = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);

        // Act: the authenticator gets what stands behind the name of its method.
        var byBadge = await badge.ChooseAsync("application", BadgeAuthenticator.Badge);
        (await password.BeginAsync()).ShouldBeNull();
        var byPassword = await password.FinishAsync(password.Prove(firstPassword));

        // Assert: the authenticator's caller is not the principal of that name, and the owner of the password is.
        badge.Methods.ShouldBe(["application", "scram-sha-256"]);
        byBadge.ShouldBe(new LoginAnswer(IsProven: false));
        byPassword.ShouldBe(new LoginAnswer(IsProven: true));
        server.Sessions.Single(session => ReferenceEquals(session.Principal, caller)).Role.ShouldBe(DatabaseRole.Writer);
        server.Sessions.Single(session => session.Principal!.Identity!.Name == "Deploy").Role.ShouldBe(DatabaseRole.Owner);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A client with a password hears only that a database is not open, because nobody can check the password")]
    public async Task Login_DatabaseThatDoesNotOpen_ShouldNotSayWhy()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        var builder = CreateBuilder().AddServer(options =>
        {
            options.Listener = listener;
            options.AcceptPasswords = true;
        });
        builder.Options.StorageStrategy = new FailingStrategy(new IOException($"Cannot read '{ServerPath}'."), exists: true);
        await using var engine = await builder.BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);
        await using var client = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);

        // Act
        var answer = await client.BeginAsync();

        // Assert
        answer.ShouldBe(new LoginAnswer(false, ProtocolErrorCode.Unavailable, null, "Database 'Sales' is not open, so the server cannot check a password. Try again later."));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A client with a password that waits too long for an open is told so, and a later login is checked")]
    public async Task Login_OpenOutlivesTheDeadline_ShouldAnswerAndCheckLater()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var host = await SlowOpenHost.StartAsync(TimeSpan.FromSeconds(1), authenticator: null, timeout.Token, acceptPasswords: true);

        // Act
        LoginAnswer? early;
        await using (var client = await PasswordClient.ConnectAsync(host.Listener, "Sales", "deploy", timeout.Token))
        {
            early = await client.BeginAsync();
        }
        host.Release();
        await using var late = await PasswordClient.ConnectAsync(host.Listener, "Sales", "deploy", timeout.Token);
        (await late.BeginAsync()).ShouldBeNull();
        var answer = await late.FinishAsync(late.Guess());

        // Assert: the stored database has no principals.
        early.ShouldBe(new LoginAnswer(false, ProtocolErrorCode.Unavailable, null, "Database 'Sales' is not open, so the server cannot check a password. Try again later."));
        answer.ShouldBe(new LoginAnswer(false, ProtocolErrorCode.AuthenticationFailed, null, "Authentication failed for principal 'deploy'."));
        host.Opens.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Only a client that has proven a password hears that the database is offline")]
    [InlineData(firstPassword, true)]
    [InlineData(secondPassword, false)]
    public async Task Login_OfflineDatabase_ShouldTellOnlyThePrincipal(string password, bool isProven)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, [_deploy]))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.AcceptPasswords = true;
            }).BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);
        var database = await engine.OpenDatabaseAsync("Sales", token);
        database.DataStorage.TakeOffline(StorageOfflineCause.CheckpointFailures, "Checkpoint failed.", new IOException("disk")).ShouldBeTrue();
        await using var client = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);

        // Act
        (await client.BeginAsync()).ShouldBeNull();
        var answer = await client.FinishAsync(client.Prove(password));

        // Assert
        (answer.IsProven, answer.Error, answer.Code).ShouldBe(isProven
            ? (true, ProtocolErrorCode.Unavailable, offlineCode)
            : (false, ProtocolErrorCode.AuthenticationFailed, null));
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A build stores a declared password once and replaces another one")]
    [InlineData("nothing", true)]
    [InlineData("role", true)]
    [InlineData("spelling", true)]
    [InlineData("password", false)]
    [InlineData("password to origin", false)]
    [InlineData("origin to password", true)]
    [InlineData("name", true)]
    public async Task BuildAsync_ChangedPassword_ShouldStoreTheDeclaredOne(string change, bool keepsVerifier)
    {
        // Arrange
        var app = new DeclaredPrincipal("app", DatabaseRole.Writer, Password: firstPassword);
        var clerk = _principals[1];
        DeclaredPrincipal[] declared = change switch
        {
            "nothing" => [app, clerk],
            "role" => [app with { Role = DatabaseRole.Reader }, clerk],
            "spelling" => [app with { Name = "App" }, clerk],
            "password" => [app with { Password = secondPassword }, clerk],
            "password to origin" => [app with { Password = null, Subject = "svc-app" }, clerk],
            "origin to password" => [app, clerk with { Subject = null, Password = secondPassword }],
            // Nothing ties a new name to an old password, so the principal of the old name stays.
            "name" => [app with { Name = "service" }, clerk],
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        DeclaredPrincipal[] expected = change == "name" ? [app, .. declared] : declared;
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            byte[]? before = null;
            byte[]? after = null;
            await RunProgramAsync(root, [app, clerk], (principals, storage) =>
            {
                AssertStored(principals, storage, [app, clerk]);
                before = principals.BeginPasswordLogin("app").Principal!.Password!.Salt;
            });

            // Act
            await RunProgramAsync(root, declared, (principals, storage) =>
            {
                AssertStored(principals, storage, expected);
                after = principals.BeginPasswordLogin("app").Principal!.Password?.Salt;
            });

            // Assert: the next program declares none of them.
            (before.ShouldNotBeNull().AsSpan().SequenceEqual(after)).ShouldBe(keepsVerifier);
            await RunProgramAsync(root, [], (principals, storage) => AssertStored(principals, storage, expected));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A database with a damaged password does not open")]
    [InlineData("no keys", true)]
    [InlineData("missing byte", true)]
    [InlineData("extra byte", false)]
    [InlineData("short salt", false)]
    [InlineData("long salt", false)]
    [InlineData("few rounds", false)]
    [InlineData("many rounds", false)]
    [InlineData("short stored key", false)]
    [InlineData("long server key", false)]
    [InlineData("name twice", false)]
    public async Task OpenDatabaseAsync_DamagedPassword_ShouldReportCorruption(string damage, bool hasReason)
    {
        // Arrange
        byte[] valid = EncodePassword("app");
        byte[] damaged = damage switch
        {
            "no keys" => valid[..^66],
            "missing byte" => valid[..^1],
            "extra byte" => [.. valid, 0],
            "short salt" => EncodePassword("app", saltLength: 15),
            "long salt" => EncodePassword("app", saltLength: 17),
            "few rounds" => EncodePassword("app", rounds: 599_999),
            "many rounds" => EncodePassword("app", rounds: 10_000_001),
            "short stored key" => EncodePassword("app", storedKeyLength: 31),
            "long server key" => EncodePassword("app", serverKeyLength: 33),
            "name twice" => EncodePassword("APP"),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await RunProgramAsync(root, [_principals[0]], (_, storage) => ReplaceRecord(storage, _ => valid));
            await RunProgramAsync(root, [], (principals, storage) =>
            {
                // The record is a password until it is damaged.
                principals.BeginPasswordLogin("app").Principal.ShouldNotBeNull().Password.ShouldNotBeNull().Rounds.ShouldBe(600_000);
                ReplaceRecord(storage, _ => damaged, keep: damage == "name twice");
            });
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);

            // Act
            var failure = await Should.ThrowAsync<DatabaseCorruptionException>(async () => await engine.OpenDatabaseAsync("Sales", CancellationToken.None));

            // Assert
            failure.Diagnostics[0].Code.ShouldBe("CK06003");
            failure.Message.ShouldContain("The stored principal is not valid.", Case.Sensitive);
            (failure.GetBaseException() is not StorageCorruptionException).ShouldBe(hasReason);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // Each model runs this in its event source collection so another test cannot throttle the event.
    internal static async Task AssertPasswordRefusalEventAsync(EventSource source, Action resetThrottles, int eventId)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await StartPasswordServerAsync(listener, token);
        (string Name, string Detail)[] logins =
        [
            ("deploy", "The caller did not prove the password of principal 'deploy' of database 'Sales'."),
            ("stranger", "Database 'Sales' has no principal 'stranger'."),
            ("clerk", "Principal 'clerk' of database 'Sales' has no password."),
        ];
        foreach (var (name, detail) in logins)
        {
            resetThrottles();
            using var recorder = new EventSourceRecorder(source, EventLevel.Warning);
            await using var client = await PasswordClient.ConnectAsync(listener, "Sales", name, token);
            (await client.BeginAsync()).ShouldBeNull();

            // Act
            await client.FinishAsync(client.Prove(secondPassword));

            // Assert
            var reported = recorder.Events.Where(item => item.EventId == eventId).ShouldHaveSingleItem();
            reported.Payload!.Skip(1).ShouldBe(["Sales", name, nameof(ProtocolErrorCode.AuthenticationFailed), detail, 0]);
        }
    }

    // Each model runs this in its event source collection, because it listens to every source.
    internal static async Task AssertPasswordStaysSecretAsync()
    {
        // Arrange: the first program creates the event sources, and the second one replaces the password.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await RunProgramAsync(root, [_deploy], (_, _) => { });
            EventSourceRecorder[] recorders = [.. EventSource.GetSources().Where(source => source.Name.StartsWith("Assimalign.Cohesion.", StringComparison.Ordinal))
                .Select(source => new EventSourceRecorder(source, EventLevel.Verbose))];
            await using var listener = new InMemoryConnectionListener();
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            string[] messages;
            byte[] salt;
            await using (var engine = await builder
                .AddDatabase("Sales", database => AddPrincipals(database, [_deploy with { Password = secondPassword }]))
                .AddServer(options =>
                {
                    options.Listener = listener;
                    options.AcceptPasswords = true;
                }).BuildAsync(token))
            {
                await engine.Servers.Single().StartAsync(token);
                await using var right = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);
                await using var wrong = await PasswordClient.ConnectAsync(listener, "Sales", "deploy", token);

                // Act
                (await right.BeginAsync()).ShouldBeNull();
                (await right.FinishAsync(right.Prove(secondPassword))).ShouldBe(new LoginAnswer(IsProven: true));
                (await wrong.BeginAsync()).ShouldBeNull();
                (await wrong.FinishAsync(wrong.Prove(firstPassword))).Error.ShouldBe(ProtocolErrorCode.AuthenticationFailed);
                messages = [.. right.Secrets, .. wrong.Secrets];
                salt = right.Salt;
            }

            // Assert: no event has a password or a part of a login.
            var events = recorders.SelectMany(recorder => recorder.Events).ToArray();
            Array.ForEach(recorders, recorder => recorder.Dispose());
            string[] written = [.. events.SelectMany(item => item.Payload!).OfType<string>()];
            events.Length.ShouldBeGreaterThan(5);
            foreach (string secret in messages.Concat([firstPassword, secondPassword]))
            {
                written.ShouldNotContain(text => text.Contains(secret, StringComparison.Ordinal));
            }

            // Assert: a file has what checks a password, and nothing that logs in.
            byte[] files = [.. Directory.GetFiles(root, "*", SearchOption.AllDirectories).SelectMany(File.ReadAllBytes)];
            byte[] key = DerivePasswordKey(secondPassword, salt);
            byte[] clientKey = HMACSHA256.HashData(key, "Client Key"u8);
            HasBytes(files, SHA256.HashData(clientKey)).ShouldBeTrue();
            foreach (byte[] secret in new[] { key, clientKey, Encoding.UTF8.GetBytes(secondPassword), Encoding.Unicode.GetBytes(secondPassword), Encoding.UTF8.GetBytes(firstPassword), Encoding.Unicode.GetBytes(firstPassword) })
            {
                HasBytes(files, secret).ShouldBeFalse();
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // As they are, or as a record writes them: it escapes a zero byte.
    private static bool HasBytes(byte[] files, byte[] value)
        => files.AsSpan().IndexOf(value) >= 0 || files.AsSpan().IndexOf(new DatabaseKeyWriter().AppendBinary(value).WrittenSpan) >= 0;

    // A server that only takes passwords, over a database that has one principal with a password.
    private static async Task<DatabaseEngine> StartPasswordServerAsync(InMemoryConnectionListener listener, CancellationToken token)
    {
        var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, [.. _principals, _deploy]))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.AcceptPasswords = true;
            }).BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);
        return engine;
    }

    private static byte[] DerivePasswordKey(string password, byte[] salt)
        => _passwordKeys.GetOrAdd((password, Convert.ToBase64String(salt)), _ => Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32));

    // Finds the password that the stored values belong to.
    private static string FindPassword(byte[] salt, int rounds, byte[] storedKey, byte[] serverKey)
    {
        rounds.ShouldBe(600_000);
        salt.Length.ShouldBe(16);
        return new[] { firstPassword, secondPassword }.Single(password =>
        {
            byte[] key = DerivePasswordKey(password, salt);
            return SHA256.HashData(HMACSHA256.HashData(key, "Client Key"u8)).AsSpan().SequenceEqual(storedKey)
                && HMACSHA256.HashData(key, "Server Key"u8).AsSpan().SequenceEqual(serverKey);
        });
    }

    private static byte[] EncodePassword(string name, int saltLength = 16, int rounds = 600_000, int storedKeyLength = 32, int serverKeyLength = 32) =>
    [
        .. new byte[16],
        .. new DatabaseKeyWriter().AppendString(name, Collation.Binary).AppendInt8(2).AppendInt8(3)
            .AppendBinary(Bytes(saltLength, 1)).AppendInt32(rounds).AppendBinary(Bytes(storedKeyLength, 2)).AppendBinary(Bytes(serverKeyLength, 3)).WrittenSpan,
    ];

    private static byte[] Bytes(int length, byte value)
    {
        byte[] bytes = new byte[length];
        bytes.AsSpan().Fill(value);
        return bytes;
    }

    // How a login ended. A session that is ready has no error.
    private readonly record struct LoginAnswer(bool IsProven, ProtocolErrorCode? Error = null, string? Code = null, string? Message = null);

    // The client of a login with a password, one message at a time.
    private sealed class PasswordClient : IAsyncDisposable
    {
        private const string clientNonce = "rOprNGfwEbeRWgbNEkqO";
        private const string clientFirst = "n=,r=" + clientNonce;

        /// <summary>
        /// The length of the first answer: the method behind its length, the header and the message.
        /// </summary>
        internal const int FirstLength = 4 + 13 + 3 + 5 + 20;

        /// <summary>
        /// The length of the last message: the header, both nonces and the proof.
        /// </summary>
        internal const int LastLength = 9 + 20 + 24 + 3 + 44;

        private readonly Peer _peer;
        private readonly string _header;
        private readonly CancellationToken _token;
        private string _serverFirst = string.Empty;
        private string _serverFinal = string.Empty;
        private string _nonce = string.Empty;
        private string _proof = string.Empty;

        private PasswordClient(Peer peer, string[] methods, string header, CancellationToken token)
        {
            _peer = peer;
            Methods = methods;
            _header = header;
            _token = token;
        }

        /// <summary>
        /// Gets the methods that the server offers, in its order.
        /// </summary>
        internal string[] Methods { get; }

        internal byte[] Salt { get; private set; } = [];

        /// <summary>
        /// Gets the parts of the messages that only the two sides may know.
        /// </summary>
        internal string[] Secrets => [_nonce, _proof, _serverFinal[2..], Convert.ToBase64String(Salt)];

        private string WithoutProof => $"c={Convert.ToBase64String(Encoding.ASCII.GetBytes(_header))},r={_nonce}";

        /// <summary>
        /// Connects, says which database and which principal it wants, and reads the server's methods.
        /// </summary>
        internal static async Task<PasswordClient> ConnectAsync(InMemoryConnectionListener listener, string database, string name, CancellationToken token,
            string header = "n,,")
        {
            var peer = new Peer(await listener.CreateFactory().ConnectAsync(listener.EndPoint, token));
            await TestWire.SendAsync(peer.Channel, ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, database, name).Encode(), token);
            var challenge = await TestWire.ReadAsync(peer.Channel, ProtocolMessageType.Authenticate, token);
            var rest = challenge.Payload.Span;
            string[] methods = new string[BinaryPrimitives.ReadUInt16BigEndian(rest)];
            rest = rest[2..];
            for (int i = 0; i < methods.Length; i++)
            {
                int end = 4 + BinaryPrimitives.ReadInt32BigEndian(rest);
                methods[i] = Encoding.ASCII.GetString(rest[4..end]);
                rest = rest[end..];
            }
            rest.IsEmpty.ShouldBeTrue();
            return new PasswordClient(peer, methods, header, token);
        }

        /// <summary>
        /// Chooses the password and reads the salt. Returns null, or how the server ended the login.
        /// </summary>
        internal async Task<LoginAnswer?> BeginAsync(Action<byte[]>? change = null)
        {
            byte[] first = [0, 0, 0, 13, .. Encoding.ASCII.GetBytes("scram-sha-256" + _header + clientFirst)];
            change?.Invoke(first);
            await TestWire.SendAsync(_peer.Channel, ProtocolMessageType.AuthenticateResponse, first, _token);
            var frame = (await _peer.Channel.Reader.ReadFrameAsync(_token)).ShouldNotBeNull();
            if (frame.Type != ProtocolMessageType.Authenticate) { return await ReadAnswerAsync(frame, isProven: false); }

            _serverFirst = Encoding.ASCII.GetString(frame.Payload.Span);
            string[] parts = _serverFirst.Split(',');
            parts.Length.ShouldBe(3);
            parts[0].Length.ShouldBe(2 + 20 + 24);
            _nonce = parts[0][2..];
            Salt = Convert.FromBase64String(parts[1][2..]);
            (parts[0][..2], parts[1][..2], parts[2]).ShouldBe(("r=", "s=", "i=600000"));
            if (change is null) { _nonce.ShouldStartWith(clientNonce, Case.Sensitive); }
            return null;
        }

        /// <summary>
        /// Writes the last message with the proof of a password.
        /// </summary>
        internal string Prove(string password)
        {
            byte[] key = DerivePasswordKey(password, Salt);
            byte[] clientKey = HMACSHA256.HashData(key, "Client Key"u8);
            byte[] conversation = Encoding.ASCII.GetBytes($"{clientFirst},{_serverFirst},{WithoutProof}");
            byte[] signature = HMACSHA256.HashData(SHA256.HashData(clientKey), conversation);
            _proof = Convert.ToBase64String([.. clientKey.Zip(signature, (left, right) => (byte)(left ^ right))]);
            _serverFinal = "v=" + Convert.ToBase64String(HMACSHA256.HashData(HMACSHA256.HashData(key, "Server Key"u8), conversation));
            return $"{WithoutProof},p={_proof}";
        }

        /// <summary>
        /// Writes the last message with a proof of no password. It needs no key, so it takes no time.
        /// </summary>
        internal string Guess() => $"{WithoutProof},p={Convert.ToBase64String(new byte[32])}";

        /// <summary>
        /// Sends the last message and reads to the end of the login.
        /// </summary>
        internal Task<LoginAnswer> FinishAsync(string message, Action<byte[]>? change = null)
        {
            byte[] last = Encoding.ASCII.GetBytes(message);
            change?.Invoke(last);
            return SendAsync(ProtocolMessageType.AuthenticateResponse, last);
        }

        /// <summary>
        /// Chooses another method and reads to the end of the login.
        /// </summary>
        internal Task<LoginAnswer> ChooseAsync(string method, byte[] data)
            => SendAsync(ProtocolMessageType.AuthenticateResponse, [0, 0, 0, (byte)method.Length, .. Encoding.ASCII.GetBytes(method), .. data]);

        internal async Task<LoginAnswer> SendAsync(ProtocolMessageType type, byte[] payload)
        {
            await TestWire.SendAsync(_peer.Channel, type, payload, _token);
            var frame = (await _peer.Channel.Reader.ReadFrameAsync(_token)).ShouldNotBeNull();
            bool isProven = frame.Type == ProtocolMessageType.Authenticate;
            if (isProven)
            {
                Encoding.ASCII.GetString(frame.Payload.Span).ShouldBe(_serverFinal);
                frame = (await _peer.Channel.Reader.ReadFrameAsync(_token)).ShouldNotBeNull();
            }
            return await ReadAnswerAsync(frame, isProven);
        }

        public ValueTask DisposeAsync() => _peer.DisposeAsync();

        // A refusal is the last thing that the server sends.
        private async Task<LoginAnswer> ReadAnswerAsync(ProtocolFrame frame, bool isProven)
        {
            if (frame.Type == ProtocolMessageType.Ready) { return new LoginAnswer(isProven); }

            string? code = null;
            if (frame.Type == ProtocolMessageType.Diagnostics)
            {
                code = ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries.ShouldHaveSingleItem().Code;
                frame = (await _peer.Channel.Reader.ReadFrameAsync(_token)).ShouldNotBeNull();
            }
            frame.Type.ShouldBe(ProtocolMessageType.Error);
            var error = ProtocolErrorMessage.Decode(frame.Payload.Span);
            (await _peer.Channel.Reader.ReadFrameAsync(_token)).ShouldBeNull();
            return new LoginAnswer(isProven, error.Code, code, error.Message);
        }
    }

    // Accepts one caller with one badge and nobody else.
    private sealed class BadgeAuthenticator : DatabaseAuthenticator
    {
        internal static readonly byte[] Badge = [7, 0, 255];

        private readonly ClaimsPrincipal _caller;

        internal BadgeAuthenticator(ClaimsPrincipal caller)
        {
            _caller = caller;
        }

        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal,
            ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
            => ValueTask.FromResult(evidence.Span.SequenceEqual(Badge) ? _caller : null);
    }
}
