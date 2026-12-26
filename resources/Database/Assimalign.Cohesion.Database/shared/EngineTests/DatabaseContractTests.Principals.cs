using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Claims;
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

public sealed partial class DatabaseContractTests
{
    private const string issuer = "https://id.example";

    // Every client of these tests calls itself "tester". The principal of that name stands for
    // somebody else, so the name must never give the client a role.
    private static readonly DeclaredPrincipal[] _principals =
    [
        new("app", DatabaseRole.Writer, Subject: "svc-app"),
        new("clerk", DatabaseRole.Reader, Subject: "clerk"),
        new("analysts", DatabaseRole.Reader, Group: "data-analysts"),
        new("operators", DatabaseRole.Owner, Group: "operators"),
        new("tester", DatabaseRole.Owner, Subject: "root"),
    ];

    [Theory(DisplayName = "Cohesion Test [Database] - A caller gets the highest role of the principals that stand for it or for one of its groups")]
    [InlineData("svc-app", "", DatabaseRole.Writer)]
    [InlineData("clerk", "guests", DatabaseRole.Reader)]
    [InlineData("clerk", "guests operators", DatabaseRole.Owner)]
    [InlineData("svc-app", "data-analysts", DatabaseRole.Writer)]
    [InlineData("stranger", "operators data-analysts", DatabaseRole.Owner)]
    [InlineData("stranger", "data-analysts operators", DatabaseRole.Owner)]
    [InlineData(null, "data-analysts", DatabaseRole.Reader)]
    public async Task Login_DeclaredPrincipals_ShouldGetTheHighestRole(string? subject, string groups, DatabaseRole role)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var caller = CreateCaller(subject, groups);
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, _principals))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = new AcceptingAuthenticator(caller);
            }).BuildAsync(token);
        var server = engine.Servers.Single();
        await server.StartAsync(token);

        await TestWire.ConnectAsync(listener, "Sales", _ =>
        {
            // Act
            var session = server.Sessions.ShouldHaveSingleItem();

            // Assert
            session.Role.ShouldBe(role);
            session.Principal.ShouldBeSameAs(caller);
            return Task.CompletedTask;
        }, token);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Each database of an engine gives a caller its own role, and one without principals refuses it")]
    public async Task Login_SeveralDatabases_ShouldUseThePrincipalsOfEach()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, [new("app", DatabaseRole.Writer, Subject: "svc-app")]))
            .AddDatabase("Reports", database => AddPrincipals(database, [new("app", DatabaseRole.Reader, Subject: "svc-app")]))
            .AddDatabase("Archive")
            .AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = new AcceptingAuthenticator(CreateCaller("svc-app"));
            }).BuildAsync(token);
        var server = engine.Servers.Single();
        await server.StartAsync(token);

        // Act
        var (message, _) = await TestWire.ReadRefusalAsync(listener, "Archive", ProtocolErrorCode.NotAuthorized, token);
        await TestWire.ConnectAsync(listener, "Sales", _ => TestWire.ConnectAsync(listener, "Reports", _ =>
        {
            // Assert
            RoleIn("Sales").ShouldBe(DatabaseRole.Writer);
            RoleIn("Reports").ShouldBe(DatabaseRole.Reader);
            return Task.CompletedTask;
        }, token), token);
        message.ShouldBe("Database 'Archive' has no principal for caller 'tester'.");

        DatabaseRole RoleIn(string database)
            => server.Sessions.Where(session => session.DatabaseSession?.Database.Name == database).ShouldHaveSingleItem().Role;
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A caller that no principal stands for is refused with a coded reason")]
    [InlineData("issuer")]
    [InlineData("case")]
    [InlineData("group as subject")]
    [InlineData("subject as group")]
    [InlineData("names and roles")]
    [InlineData("second identity")]
    [InlineData("unproved")]
    public async Task Login_NoPrincipalOfTheCaller_ShouldBeRefused(string kind)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var caller = kind switch
        {
            "issuer" => CreateCaller("svc-app", "operators", "https://other.example"),
            "case" => CreateCaller("Svc-App", "Operators"),
            "group as subject" => CreateCaller("operators"),
            "subject as group" => CreateCaller("stranger", "svc-app"),
            "names and roles" => new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "app", null, issuer), new Claim(ClaimTypes.Role, "operators", null, issuer)], "Test")),
            // Only the first identity is the one that the authenticator had to prove.
            "second identity" => new ClaimsPrincipal(CreateCaller("stranger").Identities.Concat(CreateCaller("svc-app", "operators").Identities)),
            // The caller of AllowAll has a name that nobody checked.
            "unproved" => (await DatabaseAuthenticator.AllowAll.AuthenticateAsync("Sales", "svc-app", ReadOnlyMemory<byte>.Empty, token)).ShouldNotBeNull(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, _principals))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = new AcceptingAuthenticator(caller);
            }).BuildAsync(token);
        await engine.Servers.Single().StartAsync(token);

        // Act
        var (message, diagnostics) = await TestWire.ReadRefusalAsync(listener, "Sales", ProtocolErrorCode.NotAuthorized, token);

        // Assert
        message.ShouldBe("Database 'Sales' has no principal for caller 'tester'.");
        diagnostics.ShouldBe([new ProtocolDiagnostic(ProtocolDiagnosticSeverity.Error, "CK07107", message, null, null, 1)]);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A server that trusts every caller makes each one an owner, whatever the database declares")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_TrustedCaller_ShouldBeAnOwner(bool chosen)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, [new("tester", DatabaseRole.Reader, Subject: "tester")]))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = chosen ? DatabaseAuthenticator.AllowAll : null;
            }).BuildAsync(token);
        var server = engine.Servers.Single();
        await server.StartAsync(token);

        await TestWire.ConnectAsync(listener, "Sales", _ =>
        {
            // Act
            var session = server.Sessions.ShouldHaveSingleItem();

            // Assert
            session.Role.ShouldBe(DatabaseRole.Owner);
            return Task.CompletedTask;
        }, token);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A stored principal counts in a program that does not declare it or its database")]
    public async Task Login_StoredPrincipal_ShouldNeedNoDeclaration()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await RunProgramAsync(root, _principals, (_, _) => { });
            await using var listener = new InMemoryConnectionListener();
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = new AcceptingAuthenticator(CreateCaller("svc-app"));
            }).BuildAsync(token);
            var server = engine.Servers.Single();
            await server.StartAsync(token);

            // Act: the login opens the database.
            await TestWire.ConnectAsync(listener, "Sales", _ =>
            {
                // Assert
                server.Sessions.ShouldHaveSingleItem().Role.ShouldBe(DatabaseRole.Writer);
                return Task.CompletedTask;
            }, token);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A build stores the principals as it declares them and keeps the others")]
    [InlineData("nothing")]
    [InlineData("role")]
    [InlineData("subject")]
    [InlineData("group")]
    [InlineData("name")]
    [InlineData("spelling")]
    [InlineData("exchange")]
    public async Task BuildAsync_ChangedPrincipals_ShouldStoreTheDeclaredOnes(string change)
    {
        // Arrange
        var app = _principals[0];
        var clerk = _principals[1];
        DeclaredPrincipal[] declared = change switch
        {
            "nothing" => [app, clerk],
            "role" => [app with { Role = DatabaseRole.Reader }, clerk],
            "subject" => [app with { Subject = "svc-app-2" }, clerk],
            "group" => [app with { Subject = null, Group = "svc-app" }, clerk],
            // The old name must go, or the caller would keep the higher role through it.
            "name" => [app with { Name = "service", Role = DatabaseRole.Reader }, clerk],
            "spelling" => [app with { Name = "App" }, clerk],
            "exchange" => [app with { Subject = clerk.Subject }, clerk with { Subject = app.Subject }],
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        DeclaredPrincipal[] expected = [.. declared, .. _principals[2..]];
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await RunProgramAsync(root, _principals, (principals, storage) => AssertStored(principals, storage, _principals));

            // Act
            await RunProgramAsync(root, declared, (principals, storage) => AssertStored(principals, storage, expected));

            // Assert: the next program declares none of them.
            await RunProgramAsync(root, [], (principals, storage) => AssertStored(principals, storage, expected));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principals that are stored as declared write nothing, and changes are written in one transaction")]
    public async Task ApplyPrincipals_Changes_ShouldBeWrittenTogether()
    {
        // Arrange
        DeclaredPrincipal[] principals = [.. _principals, _deploy];
        var builder = CreateBuilder();
        builder.Options.CheckpointInterval = TimeSpan.FromHours(1);
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        await using var engine = await builder.AddDatabase("Sales", database => AddPrincipals(database, principals)).BuildAsync(CancellationToken.None);
        var database = await engine.OpenDatabaseAsync("Sales", CancellationToken.None);
        var journal = WriteAheadLog(database.DataStorage);
        DeclaredPrincipal[] readers = [.. principals.Select(principal => principal with { Role = DatabaseRole.Reader })];
        long before = journal.LastLsn;

        // Act: the same principals in another order, and a change that is canceled.
        database.ApplyPrincipals([.. principals.Select(principal => principal.Declare()).Reverse()], CancellationToken.None);
        Should.Throw<OperationCanceledException>(() => database.ApplyPrincipals(
            [.. readers.Select(principal => principal.Declare())], new CancellationToken(canceled: true)));

        // Assert
        journal.LastLsn.ShouldBe(before);
        AssertStored(database.Principals, database.DataStorage, principals);

        // Act
        database.ApplyPrincipals([.. readers.Select(principal => principal.Declare())], CancellationToken.None);

        // Assert
        journal.ReadAll().Count(record => record.Lsn > before && record.Type == JournalRecordType.CommitTransaction).ShouldBe(1);
        AssertStored(database.Principals, database.DataStorage, readers);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - An offline database stores no principal and keeps the roles that it has")]
    public async Task ApplyPrincipals_OfflineDatabase_ShouldBeRefused()
    {
        // Arrange
        await using var engine = await CreateBuilder().AddDatabase("Sales", database => AddPrincipals(database, _principals)).BuildAsync(CancellationToken.None);
        var database = await engine.OpenDatabaseAsync("Sales", CancellationToken.None);
        database.DataStorage.TakeOffline(StorageOfflineCause.CheckpointFailures, "Checkpoint failed.", new IOException("disk")).ShouldBeTrue();
        var app = _principals[0];

        // Act
        var failure = Should.Throw<DatabaseOfflineException>(() => database.ApplyPrincipals(
            [(app with { Role = DatabaseRole.Owner }).Declare()], CancellationToken.None));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe(offlineCode);
        FindRole(database.Principals, app).ShouldBe(DatabaseRole.Writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A canceled start stops at the first principal, also when it would write nothing")]
    public async Task ApplyPrincipals_CanceledWithoutChanges_ShouldStop()
    {
        // Arrange
        await using var engine = await CreateBuilder().AddDatabase("Sales", database => AddPrincipals(database, _principals)).BuildAsync(CancellationToken.None);
        var database = await engine.OpenDatabaseAsync("Sales", CancellationToken.None);
        DatabasePrincipalBuilder[] declared = [.. _principals.Select(principal => principal.Declare())];
        var canceled = new CancellationToken(canceled: true);

        // Act / Assert
        Should.Throw<OperationCanceledException>(() => database.ApplyPrincipals(declared, canceled));
        Should.Throw<OperationCanceledException>(() => database.Principals.FindMissing(declared, canceled));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - The principals survive a crash that also leaves an unfinished transaction")]
    public async Task OpenDatabaseAsync_AfterACrash_ShouldHaveThePrincipals()
    {
        // Arrange
        DeclaredPrincipal[] principals = [.. _principals, _deploy];
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await CaptureUnfinishedAsync(root, principals, CancellationToken.None);
            var builder = CreateBuilder();
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(CancellationToken.None);

            // Act
            var database = await engine.OpenDatabaseAsync("sales", CancellationToken.None);

            // Assert
            AssertStored(database.Principals, database.DataStorage, principals);
            (await ReadDataAsync(database)).ShouldBe(7);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - No other data of a database has the owner of the principals")]
    public async Task CreateDatabaseAsync_WithoutPrincipals_ShouldLeaveTheirOwnerEmpty()
    {
        // Arrange
        await using var engine = await CreateBuilder().BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("Sales", CancellationToken.None);

        // Act
        await WriteDataAsync(database);

        // Assert
        database.DataStorage.GetOwnerPages(DatabasePrincipalStore.Owner).ShouldBeEmpty();
        database.DataStorage.GetOwnerIndexPages(DatabasePrincipalStore.Owner).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A database with a damaged principal does not open")]
    [InlineData("version stamp", false)]
    [InlineData("no fields", true)]
    [InlineData("missing byte", true)]
    [InlineData("extra byte", false)]
    [InlineData("no role", true)]
    [InlineData("unknown role", true)]
    [InlineData("unknown origin", false)]
    [InlineData("empty issuer", true)]
    [InlineData("name twice", false)]
    [InlineData("origin twice", false)]
    public async Task OpenDatabaseAsync_DamagedPrincipal_ShouldReportCorruption(string damage, bool hasReason)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await RunProgramAsync(root, [_principals[0]], (_, storage) => DamagePrincipal(storage, damage));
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

    [Fact(DisplayName = "Cohesion Test [Database] - A principal needs a name, a role and an origin of its own, and a refused one is not declared")]
    public async Task AddPrincipal_InvalidDeclaration_ShouldDeclareNothing()
    {
        // Arrange
        var stop = new InvalidDataException("stop");
        var builder = CreateBuilder();
        int checks = 0;

        // Act
        builder.AddDatabase("Sales", database =>
        {
            // The first call is refused because its own callback has declared the name.
            Should.Throw<InvalidOperationException>(() => database.AddPrincipal("app", DatabaseRole.Reader, principal =>
            {
                principal.FromExternal(issuer, "service");
                database.AddPrincipal("app", DatabaseRole.Writer, nested => nested.FromExternal(issuer, "svc-app"));
            })).Message.ShouldBe("Database 'Sales' already declares principal 'app'.");

            // Assert
            Should.Throw<InvalidOperationException>(() => database.AddPrincipal("APP", DatabaseRole.Reader, principal => principal.FromExternalGroup(issuer, "svc-app")))
                .Message.ShouldBe("Database 'Sales' already declares principal 'app'.");
            Should.Throw<InvalidOperationException>(() => database.AddPrincipal("service", DatabaseRole.Reader, principal => principal.FromExternal(issuer, "svc-app")))
                .Message.ShouldBe("Principals 'app' and 'service' of database 'Sales' are declared with the same origin.");
            Should.Throw<InvalidOperationException>(() => database.AddPrincipal("service", DatabaseRole.Reader, _ => { }))
                .Message.ShouldBe("Principal 'service' of database 'Sales' is declared without an origin. Choose one with FromExternal, FromExternalGroup or FromPassword.");
            Should.Throw<InvalidDataException>(() => database.AddPrincipal("service", DatabaseRole.Reader, principal =>
            {
                principal.FromExternal(issuer, "service");
                throw stop;
            })).ShouldBeSameAs(stop);
            Should.Throw<ArgumentOutOfRangeException>(() => database.AddPrincipal("service", DatabaseRole.None, principal => principal.FromExternal(issuer, "service")))
                .ParamName.ShouldBe("role");
            Should.Throw<ArgumentException>(() => database.AddPrincipal(default, DatabaseRole.Reader, principal => principal.FromExternal(issuer, "service")))
                .ParamName.ShouldBe("name");
            Should.Throw<ArgumentNullException>(() => database.AddPrincipal("service", DatabaseRole.Reader, null!)).ParamName.ShouldBe("configure");
            checks++;
        });
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        checks.ShouldBe(1);
        var sales = await engine.OpenDatabaseAsync("Sales", CancellationToken.None);
        AssertStored(sales.Principals, sales.DataStorage, [_principals[0]]);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A principal cannot be declared once the engine is built")]
    public async Task AddPrincipal_AfterTheBuild_ShouldBeRefused()
    {
        // Arrange
        Action? late = null;
        await using var engine = await CreateBuilder().AddDatabase("Sales", database =>
            late = () => database.AddPrincipal("late", DatabaseRole.Owner, principal => principal.FromExternal(issuer, "late")))
            .BuildAsync(CancellationToken.None);

        // Act
        Should.Throw<InvalidOperationException>(late.ShouldNotBeNull());

        // Assert
        var database = await engine.OpenDatabaseAsync("Sales", CancellationToken.None);
        AssertStored(database.Principals, database.DataStorage, []);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A database whose declaration fails is not created")]
    public async Task AddDatabase_CallbackThrows_ShouldCreateNothing()
    {
        // Arrange
        var stop = new InvalidDataException("stop");
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var builder = CreateBuilder();
            builder.Options.RootPath = root;

            // Act
            var failure = await Record.ExceptionAsync(async () =>
            {
                builder.AddDatabase("Sales", database =>
                {
                    AddPrincipals(database, _principals);
                    throw stop;
                });
                await using var engine = await builder.BuildAsync(CancellationToken.None);
            });

            // Assert
            failure.ShouldBeSameAs(stop);
            Directory.Exists(Path.Combine(root, "sales")).ShouldBeFalse();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Each build reports the stored principals that the program does not declare")]
    public async Task BuildAsync_UndeclaredPrincipals_ShouldBeReported()
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await RunProgramAsync(root, _principals, (_, _) => { });
            using var recorder = new EventSourceRecorder(
                EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database"), EventLevel.Warning);

            // Act
            await RunProgramAsync(root, _principals[1..], (_, _) => { });
            await RunProgramAsync(root, _principals[1..], (_, _) => { });
            await RunProgramAsync(root, _principals, (_, _) => { });

            // Assert: once for each build without it. A declared principal is never reported.
            var reported = recorder.Events.Where(item => item.EventId == 37 && item.Payload![0] is "contracts").ToArray();
            reported.Length.ShouldBe(2);
            foreach (var item in reported)
            {
                item.PayloadNames.ShouldBe(["engineName", "model", "database", "principal", "role"]);
                item.Payload!.Skip(2).ShouldBe(["Sales", "app", nameof(DatabaseRole.Writer)]);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // Each model runs this in its event source collection so another test cannot throttle the event.
    internal static async Task AssertCallerRefusalEventAsync(EventSource source, int eventId)
    {
        // Arrange
        await using var listener = new InMemoryConnectionListener();
        await using var engine = await CreateBuilder()
            .AddDatabase("Sales", database => AddPrincipals(database, _principals))
            .AddServer(options =>
            {
                options.Listener = listener;
                options.Authenticator = new AcceptingAuthenticator(CreateCaller("stranger", "guests visitors"));
            }).BuildAsync(CancellationToken.None);
        using var recorder = new EventSourceRecorder(source, EventLevel.Warning);

        // Act
        await ReadRefusalAsync(engine.Servers.Single(), listener, ProtocolErrorCode.NotAuthorized);

        // Assert
        var reported = recorder.Events.Where(item => item.EventId == eventId).ShouldHaveSingleItem();
        reported.Payload!.Skip(1).ShouldBe(["Sales", "tester", nameof(ProtocolErrorCode.NotAuthorized),
            "No principal of the database stands for subject 'stranger' of issuer 'https://id.example' or for one of the caller's 2 groups.", 0]);
    }

    // Runs one program over the files, from its build to its end. A program without principals does
    // not declare the database either.
    private static async Task RunProgramAsync(string root, DeclaredPrincipal[] declared, Action<DatabasePrincipalStore, Storage.Storage> check)
    {
        var builder = CreateBuilder();
        builder.Options.RootPath = root;
        if (declared.Length > 0)
        {
            builder.AddDatabase("Sales", database => AddPrincipals(database, declared));
        }

        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.OpenDatabaseAsync("Sales", CancellationToken.None);
        check(database.Principals, database.DataStorage);
    }

    // The groups are separated by blanks.
    private static ClaimsPrincipal CreateCaller(string? subject, string groups = "", string source = issuer)
    {
        // Only the issuer of a claim counts, not the one that it had before it was passed on.
        const string original = "https://original.example";
        var claims = groups.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(group => new Claim("groups", group, null, source, original)).ToList();
        if (subject is not null)
        {
            claims.Add(new Claim("sub", subject, null, source, original));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private static DatabaseRole FindRole(DatabasePrincipalStore principals, DeclaredPrincipal principal)
    {
        var caller = CreateCaller(principal.Subject, principal.Group ?? "");
        return principals.FindRole(new AcceptingAuthenticator(caller), caller);
    }

    // The records are exactly these, each name leads to its principal, and each origin that the
    // tests declare has the role of its principal, or none.
    private static void AssertStored(DatabasePrincipalStore principals, Storage.Storage storage, DeclaredPrincipal[] expected)
    {
        ReadPrincipals(storage).ShouldBe(expected, ignoreOrder: true);
        foreach (var principal in expected)
        {
            var found = principals.BeginPasswordLogin(principal.Name.ToUpperInvariant()).Principal.ShouldNotBeNull();
            (found.Name.Value, found.Role, found.Password is not null).ShouldBe((principal.Name, principal.Role, principal.Password is not null));
        }

        foreach (var principal in _principals.Concat(expected).Where(principal => principal.Password is null))
        {
            var role = expected.Where(other => other.Subject == principal.Subject && other.Group == principal.Group)
                .Select(other => other.Role).SingleOrDefault();
            FindRole(principals, principal).ShouldBe(role, principal.ToString());
        }
    }

    // Reads the records as the design describes them, without the engine's own code.
    private static List<DeclaredPrincipal> ReadPrincipals(Storage.Storage storage)
    {
        var stored = new List<DeclaredPrincipal>();
        using var records = storage.GetUnitIterator(DatabasePrincipalStore.Owner);
        while (records.MoveNext())
        {
            var record = records.Current.Data.Span;
            record[..16].IndexOfAnyExcept((byte)0).ShouldBe(-1);
            var reader = new DatabaseKeyReader(record[16..]);
            string name = reader.ReadString(out _);
            var role = (DatabaseRole)reader.ReadInt8();
            sbyte origin = reader.ReadInt8();
            if (origin == 3)
            {
                stored.Add(new(name, role, Password: FindPassword(reader.ReadBinary(), reader.ReadInt32(), reader.ReadBinary(), reader.ReadBinary())));
            }
            else
            {
                origin.ShouldBeOneOf<sbyte>(1, 2);
                reader.ReadString(out _).ShouldBe(issuer);
                string value = reader.ReadString(out _);
                stored.Add(origin == 1 ? new(name, role, Subject: value) : new(name, role, Group: value));
            }

            reader.IsAtEnd.ShouldBeTrue();
        }

        return stored;
    }

    private static byte[] EncodePrincipal(string name, sbyte role, sbyte origin, string source, string value) =>
    [
        .. new byte[16],
        .. new DatabaseKeyWriter().AppendString(name, Collation.Binary).AppendInt8(role).AppendInt8(origin)
            .AppendString(source, Collation.Binary).AppendString(value, Collation.Binary).WrittenSpan,
    ];

    private static void DamagePrincipal(Storage.Storage storage, string damage) => ReplaceRecord(storage, valid =>
    {
        valid.ShouldBe(EncodePrincipal("app", 2, 1, issuer, "svc-app"));
        return damage switch
        {
            "version stamp" => [1, .. valid[1..]],
            "no fields" => valid[..16],
            "missing byte" => valid[..^1],
            "extra byte" => [.. valid, 0],
            "no role" => EncodePrincipal("app", 0, 1, issuer, "svc-app"),
            "unknown role" => EncodePrincipal("app", 4, 1, issuer, "svc-app"),
            "unknown origin" => EncodePrincipal("app", 2, 4, issuer, "svc-app"),
            "empty issuer" => EncodePrincipal("app", 2, 1, "", "svc-app"),
            "name twice" => EncodePrincipal("APP", 2, 1, issuer, "other"),
            "origin twice" => EncodePrincipal("other", 2, 1, issuer, "svc-app"),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
    }, keep: damage is "name twice" or "origin twice");

    // Puts another record in the place of the only principal, or beside it.
    private static void ReplaceRecord(Storage.Storage storage, Func<byte[], byte[]> change, bool keep = false)
    {
        PageId page;
        int slot;
        byte[] valid;
        using (var records = storage.GetUnitIterator(DatabasePrincipalStore.Owner))
        {
            records.MoveNext().ShouldBeTrue();
            (page, slot, valid) = (records.Current.PageId, records.Current.SlotIndex, records.Current.Data.ToArray());
            records.MoveNext().ShouldBeFalse();
        }

        byte[] record = change(valid);
        using var transaction = storage.BeginTransaction();
        if (!keep)
        {
            DeleteRecord(storage, transaction, page, slot);
        }

        InsertRecord(storage, transaction, DatabasePrincipalStore.Owner, record);
        transaction.Commit();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InsertRecord")]
    private static extern (PageId, int) InsertRecord(Storage.Storage storage, StorageTransaction transaction,
        ulong owner, ReadOnlySpan<byte> bytes);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DeleteRecord")]
    private static extern void DeleteRecord(Storage.Storage storage, StorageTransaction transaction, PageId page, int slot);

    private sealed record DeclaredPrincipal(string Name, DatabaseRole Role, string? Subject = null, string? Group = null, string? Password = null)
    {
        internal void Choose(DatabasePrincipalBuilder principal)
        {
            if (Password is not null)
            {
                principal.FromPassword(Password);
            }
            else if (Subject is not null)
            {
                principal.FromExternal(issuer, Subject);
            }
            else
            {
                principal.FromExternalGroup(issuer, Group!);
            }
        }

        internal DatabasePrincipalBuilder Declare()
        {
            var principal = new DatabasePrincipalBuilder(Name, Role);
            Choose(principal);
            return principal;
        }
    }
}
