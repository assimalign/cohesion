using System;
using System.Collections.Generic;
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
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Protocol;

using static Assimalign.Cohesion.Database.Client.Tests.ScriptedClientPeer;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// The login with a password: against a SQL server, and against a scripted server that follows
/// RFC 5802 with its own calculation and breaks one rule at a time.
/// </summary>
public sealed class DatabaseClientPasswordTests
{
    private const string password = "correct horse; battery \"stäple\"";
    private const string malformed = "The login message of the server is malformed.";

    // The salt and the server's half of the nonce, in base64 as they are sent.
    private const string salt = "c2l4dGVlbiBieXRlcyBvaw==";
    private const string serverNonce = "%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0";

    // Deriving a key is slow on purpose, so the scripted servers derive it once.
    private static readonly Lazy<byte[]> _key = new(()
        => Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(salt), 600_000, HashAlgorithmName.SHA256, 32));

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Password: a client with the password of the connection string logs in on every connection")]
    public async Task RentAsync_RightPassword_ShouldLogIn()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await StartServerAsync(listener, authenticator: null, timeout.Token);
        var settings = DatabaseConnectionSettings.Parse("""Database=app;Principal=ada;Password='correct horse; battery "stäple"';MaxPoolSize=2""");
        settings.EndPoint = listener.EndPoint;
        await using var client = CreateClient(listener, settings);

        // Act
        await using var first = await client.RentAsync(timeout.Token);
        await using var second = await client.RentAsync(timeout.Token);

        // Assert
        (await second.ExecuteAsync("SELECT 1", cancellationToken: timeout.Token)).Rows.Count.ShouldBe(1);
        engine.Servers.Single().Sessions.Select(session => (session.Principal!.Identity!.Name, session.Role))
            .ShouldBe([("Ada", DatabaseRole.Owner), ("Ada", DatabaseRole.Owner)]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Password: a wrong password or name is refused without showing the password, and frees the pool slot")]
    [InlineData("ada", "correct horse; battery \"staple\"")]
    [InlineData("ada", "x")]
    [InlineData("grace", password)]
    public async Task RentAsync_WrongPassword_ShouldRefuseAndFreeSlot(string principal, string attempt)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await StartServerAsync(listener, authenticator: null, timeout.Token);
        await using var client = CreateClient(listener, new() { Database = "app", Principal = principal, Password = attempt, EndPoint = listener.EndPoint, MaxPoolSize = 1 });

        // Act and assert: the second login needs the only slot.
        for (int i = 0; i < 2; i++)
        {
            var error = await Should.ThrowAsync<DatabaseClientException>(async () => await client.RentAsync(timeout.Token));
            error.Code.ShouldBe(ProtocolErrorCode.AuthenticationFailed);
            error.Message.ShouldBe($"Authentication failed for principal '{principal}'.");
            error.InnerException.ShouldBeNull();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Password: a client without one logs in only where the application has an authenticator")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RentAsync_NoPassword_ShouldNeedAnAuthenticator(bool hasAuthenticator)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var authenticator = hasAuthenticator ? new GuestAuthenticator() : null;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await StartServerAsync(listener, authenticator, timeout.Token);
        await using var client = CreateClient(listener, new() { Database = "app", Principal = "guest", EndPoint = listener.EndPoint });

        // Act
        var error = await Record.ExceptionAsync(async () => await (await client.RentAsync(timeout.Token)).DisposeAsync());

        // Assert
        if (hasAuthenticator)
        {
            error.ShouldBeNull();
            authenticator!.Evidence.ShouldBe(0);
            return;
        }

        var refusal = error.ShouldBeOfType<DatabaseClientException>();
        refusal.Code.ShouldBe(ProtocolErrorCode.AuthenticationFailed);
        refusal.Message.ShouldBe("The connection settings have no password, and the server accepts only these login methods: scram-sha-256.");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Password: the client sends the messages of RFC 5802, with a new nonce for each login")]
    public async Task RentAsync_ServerOfTheStandard_ShouldLogIn()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var nonces = new List<string>();
        var server = new ScriptedClientPeer(async channel =>
        {
            var (first, nonce) = await ReadFirstAsync(channel, timeout.Token, "application", "scram-sha-256", "later-method");
            nonces.Add(nonce);
            string challenge = $"r={nonce}{serverNonce},s={salt},i=600000,x=an extension";
            await SendTextAsync(channel, challenge, timeout.Token);
            string signature = await ReadProofAsync(channel, first, challenge, nonce, timeout.Token);
            await SendTextAsync(channel, $"v={signature},x=an extension", timeout.Token);
            await SendAsync(channel, ProtocolMessageType.Ready, timeout.Token, new ProtocolReadyMessage(ProtocolVersion.Current, []).Encode());
        });

        for (int i = 0; i < 2; i++)
        {
            await using var client = server.CreateClient(password);

            // Act
            await using (await client.RentAsync(timeout.Token))
            {
            }

            // Assert
            await server.Session;
        }

        nonces.Distinct().Count().ShouldBe(2);
        nonces.ShouldAllBe(nonce => nonce.Length == 24);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Password: a server that does not ask for it gets nothing and is refused")]
    public async Task RentAsync_PasswordNotRequested_ShouldSendNothing()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = new ScriptedClientPeer(async channel =>
        {
            await ExpectAsync(channel, ProtocolMessageType.Startup, timeout.Token);
            await SendAsync(channel, ProtocolMessageType.Authenticate, timeout.Token);
            (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldBeNull();
        });

        // Act and assert
        await AssertRefusedAsync(server, password, ProtocolErrorCode.AuthenticationFailed, "The server did not ask for the password, so it cannot prove that " +
            "it knows it. Check the server's AcceptPasswords option, or remove the password from the connection settings.", timeout.Token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Password: a client says which login methods the server has when it can use none of them")]
    [InlineData(true, "The server does not accept a password. Its login methods: application, later-method.", "application", "later-method")]
    [InlineData(false, "The connection settings have no password, and the server accepts only these login methods: later-method, scram-sha-256.", "later-method", "scram-sha-256")]
    public async Task RentAsync_OtherMethods_ShouldNameThem(bool hasPassword, string message, params string[] methods)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = new ScriptedClientPeer(async channel =>
        {
            await ExpectAsync(channel, ProtocolMessageType.Startup, timeout.Token);
            await SendAsync(channel, ProtocolMessageType.Authenticate, timeout.Token, EncodeMethods(methods));
            (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldBeNull();
        });

        // Act and assert
        await AssertRefusedAsync(server, hasPassword ? password : null, ProtocolErrorCode.AuthenticationFailed, message, timeout.Token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Password: a malformed list of login methods is refused, with or without a password")]
    [InlineData("half a count")]
    [InlineData("no method")]
    [InlineData("many methods")]
    [InlineData("method twice")]
    [InlineData("missing method")]
    [InlineData("empty name")]
    [InlineData("long name")]
    [InlineData("upper case")]
    [InlineData("extra byte")]
    public async Task RentAsync_MalformedMethods_ShouldRefuse(string fault)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        const string method = "scram-sha-256";
        byte[] challenge = fault switch
        {
            "half a count" => [0],
            "no method" => [0, 0],
            "many methods" => EncodeMethods([method, "application", .. Enumerable.Range(0, 15).Select(i => $"m{i}")]),
            "method twice" => EncodeMethods(method, "application", method),
            "missing method" => [0, 3, .. EncodeMethods(method, "application")[2..]],
            "empty name" => EncodeMethods(method, "application", ""),
            "long name" => EncodeMethods(method, "application", new string('a', 65)),
            "upper case" => EncodeMethods(method, "application", "Kerberos"),
            "extra byte" => [.. EncodeMethods(method, "application"), 0],
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        };
        foreach (string? attempt in new[] { password, null })
        {
            var server = new ScriptedClientPeer(async channel =>
            {
                await ExpectAsync(channel, ProtocolMessageType.Startup, timeout.Token);
                await SendAsync(channel, ProtocolMessageType.Authenticate, timeout.Token, challenge);
                (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldBeNull();
            });

            // Act and assert
            await AssertRefusedAsync(server, attempt, ProtocolErrorCode.ProtocolViolation, malformed, timeout.Token);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Password: a server whose first message breaks a rule gets no proof")]
    [InlineData("nothing", "")]
    [InlineData("only the client's nonce", "r={client},s={salt},i=600000")]
    [InlineData("another nonce", "r=x{client}{server},s={salt},i=600000")]
    [InlineData("comma in the nonce", "r={client},{server},s={salt},i=600000")]
    [InlineData("no nonce", "s={salt},i=600000")]
    [InlineData("no salt", "r={client}{server},i=600000")]
    [InlineData("empty salt", "r={client}{server},s=,i=600000")]
    [InlineData("salt that is not base64", "r={client}{server},s=c2l4dGV!,i=600000")]
    [InlineData("salt with unused bits", "r={client}{server},s=c2l4dGVlbiBieXRlcyBvax==,i=600000")]
    [InlineData("no rounds", "r={client}{server},s={salt}")]
    [InlineData("few rounds", "r={client}{server},s={salt},i=599999")]
    [InlineData("many rounds", "r={client}{server},s={salt},i=10000001")]
    [InlineData("more rounds than an integer has", "r={client}{server},s={salt},i=4294967296600000")]
    [InlineData("signed rounds", "r={client}{server},s={salt},i=+600000")]
    [InlineData("rounds with a leading zero", "r={client}{server},s={salt},i=0600000")]
    [InlineData("mandatory extension", "m=ext,r={client}{server},s={salt},i=600000")]
    [InlineData("mandatory extension at the end", "r={client}{server},s={salt},i=600000,m=ext")]
    [InlineData("comma at the end", "r={client}{server},s={salt},i=600000,")]
    [InlineData("other order", "s={salt},r={client}{server},i=600000")]
    [InlineData("long message", "r={client}{server},s={salt},i=600000,x={long}")]
    public async Task RentAsync_MalformedServerFirst_ShouldSendNoProof(string fault, string message)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = new ScriptedClientPeer(async channel =>
        {
            var (_, nonce) = await ReadFirstAsync(channel, timeout.Token, "scram-sha-256");
            await SendTextAsync(channel, message.Replace("{client}", nonce).Replace("{server}", serverNonce).Replace("{salt}", salt)
                .Replace("{long}", new string('x', 2048)), timeout.Token);
            (await channel.Reader.ReadFrameAsync(timeout.Token)).ShouldBeNull(fault);
        });

        // Act and assert
        await AssertRefusedAsync(server, password, ProtocolErrorCode.ProtocolViolation, malformed, timeout.Token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Password: a server that does not prove the password is refused, also when it says that the client is logged in")]
    [InlineData("wrong proof", ProtocolErrorCode.AuthenticationFailed, "The server did not prove that it knows the password. It may be another server.")]
    [InlineData("client's proof", ProtocolErrorCode.AuthenticationFailed, "The server did not prove that it knows the password. It may be another server.")]
    [InlineData("short proof", ProtocolErrorCode.ProtocolViolation, malformed)]
    [InlineData("error of the standard", ProtocolErrorCode.ProtocolViolation, malformed)]
    [InlineData("nothing", ProtocolErrorCode.ProtocolViolation, malformed)]
    [InlineData("no proof", ProtocolErrorCode.ProtocolViolation, "Expected an authenticate challenge but received Ready.")]
    public async Task RentAsync_ServerWithoutProof_ShouldRefuse(string fault, ProtocolErrorCode code, string message)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        byte[] ready = new ProtocolReadyMessage(ProtocolVersion.Current, []).Encode();
        var server = new ScriptedClientPeer(async channel =>
        {
            var (first, nonce) = await ReadFirstAsync(channel, timeout.Token, "scram-sha-256");
            string challenge = $"r={nonce}{serverNonce},s={salt},i=600000";
            await SendTextAsync(channel, challenge, timeout.Token);
            string signature = await ReadProofAsync(channel, first, challenge, nonce, timeout.Token);
            byte[] proof = Convert.FromBase64String(signature);
            if (fault != "no proof")
            {
                await SendTextAsync(channel, fault switch
                {
                    "wrong proof" => "v=" + Convert.ToBase64String([(byte)(proof[0] ^ 1), .. proof[1..]]),
                    "client's proof" => "v=" + Convert.ToBase64String(HMACSHA256.HashData(_key.Value, "Client Key"u8)),
                    "short proof" => "v=" + Convert.ToBase64String(proof[1..]),
                    "error of the standard" => "e=invalid-proof",
                    _ => "",
                }, timeout.Token);
            }

            await SendAsync(channel, ProtocolMessageType.Ready, timeout.Token, ready);
        });

        // Act and assert
        await AssertRefusedAsync(server, password, code, message, timeout.Token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Password: a refusal in place of any message of the login reaches the caller")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RentAsync_RefusedByServer_ShouldReportItsReason(int messages)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var server = new ScriptedClientPeer(async channel =>
        {
            if (messages == 0)
            {
                await ExpectAsync(channel, ProtocolMessageType.Startup, timeout.Token);
            }
            else
            {
                var (first, nonce) = await ReadFirstAsync(channel, timeout.Token, "scram-sha-256");
                if (messages > 1)
                {
                    string challenge = $"r={nonce}{serverNonce},s={salt},i=600000";
                    await SendTextAsync(channel, challenge, timeout.Token);
                    string signature = await ReadProofAsync(channel, first, challenge, nonce, timeout.Token);
                    if (messages > 2) { await SendTextAsync(channel, $"v={signature}", timeout.Token); }
                }
            }

            await SendAsync(channel, ProtocolMessageType.Error, timeout.Token, new ProtocolErrorMessage(ProtocolErrorCode.Unavailable, "Try again later.").Encode());
        });

        // Act and assert
        await AssertRefusedAsync(server, password, ProtocolErrorCode.Unavailable, "Try again later.", timeout.Token);
    }

    private static async Task AssertRefusedAsync(ScriptedClientPeer server, string? attempt, ProtocolErrorCode code, string message, CancellationToken token)
    {
        await using var client = server.CreateClient(attempt);
        var error = await Should.ThrowAsync<DatabaseClientException>(async () => await client.RentAsync(token));
        (error.Code, error.Message).ShouldBe((code, message));
        await server.Session;
    }

    // Offers the methods and reads the client's choice of the password.
    private static async Task<(string First, string Nonce)> ReadFirstAsync(ProtocolChannel channel, CancellationToken token, params string[] methods)
    {
        await ExpectAsync(channel, ProtocolMessageType.Startup, token);
        await SendAsync(channel, ProtocolMessageType.Authenticate, token, EncodeMethods(methods));
        string choice = await ReadTextAsync(channel, token);
        const string start = "\0\0\0\rscram-sha-256n,,n=,r=";
        choice.ShouldStartWith(start, Case.Sensitive);
        string nonce = choice[start.Length..];
        nonce.ShouldAllBe(character => char.IsAsciiLetterOrDigit(character) || character == '+' || character == '/' || character == '=');
        return ($"n=,r={nonce}", nonce);
    }

    // Checks the client's proof and returns the server's.
    private static async Task<string> ReadProofAsync(ProtocolChannel channel, string first, string challenge, string nonce, CancellationToken token)
    {
        string final = await ReadTextAsync(channel, token);
        string withoutProof = $"c=biws,r={nonce}{serverNonce}";
        byte[] conversation = Encoding.ASCII.GetBytes($"{first},{challenge},{withoutProof}");
        byte[] clientKey = HMACSHA256.HashData(_key.Value, "Client Key"u8);
        byte[] signature = HMACSHA256.HashData(SHA256.HashData(clientKey), conversation);
        final.ShouldBe($"{withoutProof},p={Convert.ToBase64String([.. clientKey.Zip(signature, (left, right) => (byte)(left ^ right))])}");
        return Convert.ToBase64String(HMACSHA256.HashData(HMACSHA256.HashData(_key.Value, "Server Key"u8), conversation));
    }

    private static async Task<string> ReadTextAsync(ProtocolChannel channel, CancellationToken token)
    {
        var frame = (await channel.Reader.ReadFrameAsync(token)).ShouldNotBeNull();
        frame.Type.ShouldBe(ProtocolMessageType.AuthenticateResponse);
        return Encoding.ASCII.GetString(frame.Payload.Span);
    }

    private static Task SendTextAsync(ProtocolChannel channel, string text, CancellationToken token)
        => SendAsync(channel, ProtocolMessageType.Authenticate, token, Encoding.ASCII.GetBytes(text));

    private static byte[] EncodeMethods(params string[] methods)
        => [0, (byte)methods.Length, .. methods.SelectMany(method => (byte[])[0, 0, 0, (byte)method.Length, .. Encoding.ASCII.GetBytes(method)])];

    // A server that takes passwords, over a database that has one principal with a password and one without.
    private static async Task<DatabaseEngine> StartServerAsync(InMemoryConnectionListener listener, DatabaseAuthenticator? authenticator, CancellationToken token)
    {
        var engine = await SqlDatabaseEngine.CreateBuilder("passwords")
            .AddDatabase("app", database => database
                .AddPrincipal("Ada", DatabaseRole.Owner, principal => principal.FromPassword(password))
                .AddPrincipal("Guest", DatabaseRole.Reader, principal => principal.FromExternal(GuestAuthenticator.Issuer, "guest")))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = authenticator;
                options.AcceptPasswords = true;
            }).BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);
        return engine;
    }

    private static DatabaseClient CreateClient(InMemoryConnectionListener listener, DatabaseConnectionSettings settings) => DatabaseClient.Create(new()
    {
        Settings = settings,
        ConnectionFactory = listener.CreateFactory(),
        Family = SqlProtocol.Family,
    });

    // Knows every caller that shows no evidence.
    private sealed class GuestAuthenticator : DatabaseAuthenticator
    {
        internal const string Issuer = "https://id.example";

        internal int Evidence { get; private set; } = -1;

        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal,
            ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
        {
            Evidence = evidence.Length;
            return ValueTask.FromResult(evidence.IsEmpty ? new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", principal, ClaimValueTypes.String, Issuer)], "Test")) : null);
        }
    }
}
