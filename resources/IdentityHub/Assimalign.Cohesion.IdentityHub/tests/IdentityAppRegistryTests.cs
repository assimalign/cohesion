using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.IdentityHub.Tests;

/// <summary>
/// The registry serves registrations defined in code locked, stores the ones created at run
/// time, and lets code win where the two meet.
/// </summary>
public class IdentityAppRegistryTests
{
    // The identifier IdentityAppId.FromName derives from "orders-api", as a store key spells it.
    private const string ordersApiId = "bec0a3ee-3f3c-599e-bd0b-3b7194e035ba";

    private static readonly IdentityHubRecordSetName _apps = new("apps");

    private readonly InMemoryIdentityHubStore _store = new();

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse a null store")]
    public void Create_WithANullStore_ShouldThrowArgumentNullException()
    {
        // Act
        ArgumentNullException exception = Should.Throw<ArgumentNullException>(() => IdentityAppRegistry.Create(null!));

        // Assert
        exception.ParamName.ShouldBe("store");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should serve the registrations defined in code locked, in the order of their identifiers")]
    public void Create_WithRegistrationsDefinedInCode_ShouldLockAndOrderThem()
    {
        // Act
        IdentityAppRegistry registry = IdentityAppRegistry.Create(
            _store,
            [TestApps.Web(), TestApps.Daemon(), TestApps.Api()]);
        IdentityAppRegistry reordered = IdentityAppRegistry.Create(
            _store,
            [TestApps.Api(), TestApps.Web(), TestApps.Daemon()]);

        // Assert
        IdentityAppId[] expected = InIdentifierOrder("orders-api", "orders-daemon", "orders-web");
        registry.Locked.Select(app => app.Id).ShouldBe(expected);
        reordered.Locked.Select(app => app.Id).ShouldBe(expected);
        registry.Locked.ShouldAllBe(app => app.IsLocked && app.Version == null);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should never write a registration defined in code to the store")]
    public async Task Create_WithRegistrationsDefinedInCode_ShouldLeaveTheStoreEmpty()
    {
        // Arrange
        var recording = new RecordingIdentityHubStore();

        // Act
        IdentityAppRegistry registry = IdentityAppRegistry.Create(recording, [TestApps.Api(), TestApps.Web()]);
        IdentityApp? found = await registry.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None);
        IdentityApp? byAudience = await registry.FindByAudienceAsync("api://orders", CancellationToken.None);

        // Assert
        found.ShouldNotBeNull();
        byAudience.ShouldBeSameAs(found);
        recording.Calls.ShouldBeEmpty();
        IdentityAppRegistry.Create(_store, [TestApps.Api()]);
        _store.CountHeld(_apps).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should accept no registrations defined in code")]
    public void Create_WithNoRegistrations_ShouldHoldNoneLocked()
    {
        // Act
        IdentityAppRegistry none = IdentityAppRegistry.Create(_store);
        IdentityAppRegistry empty = IdentityAppRegistry.Create(_store, []);

        // Assert
        none.Locked.ShouldBeEmpty();
        empty.Locked.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse a null registration and the same identifier twice")]
    public void Create_WithANullOrRepeatedRegistration_ShouldThrowArgumentException()
    {
        // Act
        ArgumentException nullEntry = Should.Throw<ArgumentException>(
            () => IdentityAppRegistry.Create(_store, [TestApps.Api(), null!]));
        ArgumentException repeated = Should.Throw<ArgumentException>(
            () => IdentityAppRegistry.Create(_store, [TestApps.Api(), TestApps.Api(audience: "api://other")]));

        // Assert
        nullEntry.ParamName.ShouldBe("apps");
        repeated.ParamName.ShouldBe("apps");
        repeated.Message.ShouldContain($"'Orders API ({IdentityAppId.FromName("orders-api")})'", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse one audience exposed by two registrations")]
    public void Create_WithOneAudienceExposedTwice_ShouldThrowArgumentExceptionNamingBoth()
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(
            () => IdentityAppRegistry.Create(_store, [TestApps.Api("orders-api"), TestApps.Api("orders-api-v2")]));

        // Assert
        exception.ParamName.ShouldBe("apps");
        exception.Message.ShouldContain("'api://orders'", Case.Sensitive);
        exception.Message.ShouldContain($"'Orders API ({IdentityAppId.FromName("orders-api")})'", Case.Sensitive);
        exception.Message.ShouldContain($"'Orders API ({IdentityAppId.FromName("orders-api-v2")})'", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse a permission that another registration defined in code does not expose")]
    public void Create_WithAPermissionTheResourceDoesNotExpose_ShouldThrowArgumentException()
    {
        // Arrange
        IdentityApp web = IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-web"),
            Permissions = { IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.write") },
        });
        IdentityApp daemon = IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-daemon"),
            Permissions = { IdentityAppPermission.Application(IdentityAppId.FromName("orders-api"), "orders.read") },
        });

        // Act
        ArgumentException scope = Should.Throw<ArgumentException>(
            () => IdentityAppRegistry.Create(_store, [TestApps.Api(), web]));
        ArgumentException role = Should.Throw<ArgumentException>(
            () => IdentityAppRegistry.Create(_store, [TestApps.Api(), daemon]));

        // Assert
        scope.ParamName.ShouldBe("apps");
        scope.Message.ShouldContain($"'{IdentityAppId.FromName("orders-web")}'", Case.Sensitive);
        scope.Message.ShouldContain("'orders.write'", Case.Sensitive);
        scope.Message.ShouldContain($"'Orders API ({IdentityAppId.FromName("orders-api")})'", Case.Sensitive);
        role.Message.ShouldContain($"'{IdentityAppId.FromName("orders-daemon")}'", Case.Sensitive);
        role.Message.ShouldContain("'orders.read'", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should leave a permission on a registration that code does not define unresolved")]
    public void Create_WithAPermissionOnARegistrationCodeDoesNotDefine_ShouldCreate()
    {
        // Act
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store, [TestApps.Web(api: "stored-api")]);

        // Assert
        registry.Locked.Single().Permissions.Single().Resource.ShouldBe(IdentityAppId.FromName("stored-api"));
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - FindAsync: Should return a stored registration with the version it was read at")]
    public async Task FindAsync_WithAStoredRegistration_ShouldReturnItWithItsVersion()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);
        IdentityAppWriteResult added = await registry.TryAddAsync(TestApps.Api(), CancellationToken.None);

        // Act
        IdentityApp? found = await registry.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None);
        IdentityApp? missing = await registry.FindAsync(IdentityAppId.FromName("no-such-app"), CancellationToken.None);

        // Assert
        found.ShouldNotBeNull();
        found.IsLocked.ShouldBeFalse();
        found.Version.ShouldBe(added.Version);
        found.DisplayName.ShouldBe("Orders API");
        found.Scopes.Single().Name.Value.ShouldBe("orders.read");
        missing.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - FindAsync: Should refuse a default identifier and honor cancellation")]
    public async Task FindAsync_WithADefaultIdentifierOrACanceledToken_ShouldThrow()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store, [TestApps.Api()]);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        // Act
        ArgumentException noId = await Should.ThrowAsync<ArgumentException>(async () => await registry.FindAsync(default));
        ArgumentException noAudience = await Should.ThrowAsync<ArgumentException>(async () => await registry.FindByAudienceAsync(default));

        // Assert
        noId.ParamName.ShouldBe("id");
        noAudience.ParamName.ShouldBe("audience");
        await Should.ThrowAsync<OperationCanceledException>(async () => await registry.FindAsync(IdentityAppId.FromName("orders-api"), canceled.Token));
        await Should.ThrowAsync<OperationCanceledException>(async () => await registry.FindByAudienceAsync("api://orders", canceled.Token));
        await Should.ThrowAsync<OperationCanceledException>(async () => await registry.ListAsync(cancellationToken: canceled.Token));
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - FindAsync: Should report a stored registration that cannot be decoded as a corrupt record")]
    public async Task FindAsync_WithAStoredRecordThatIsNotARegistration_ShouldThrowRecordCorrupt()
    {
        // Arrange
        await _store.TryAddAsync(
            _apps,
            new IdentityHubRecord(new IdentityHubRecordKey(ordersApiId), Encoding.UTF8.GetBytes("""{"v":7}""")),
            CancellationToken.None);
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);

        // Act
        IdentityHubStoreException exception = await Should.ThrowAsync<IdentityHubStoreException>(
            async () => await registry.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None));

        // Assert
        exception.Code.ShouldBe(IdentityHubErrorCode.StoreRecordCorrupt);
        exception.Key!.Value.Value.ShouldBe(ordersApiId);
    }

    [Theory(DisplayName = "Cohesion Test [IdentityHub] - ListAsync: Should report a stored record whose key is not the one spelling of an identifier as a corrupt record")]
    [InlineData("orders-api")]
    [InlineData("BEC0A3EE-3F3C-599E-BD0B-3B7194E035BA")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task ListAsync_WithAStoredKeyThatIsNoAppIdentifier_ShouldThrowRecordCorrupt(string key)
    {
        // Arrange
        await _store.TryAddAsync(
            _apps,
            new IdentityHubRecord(
                new IdentityHubRecordKey(key),
                Encoding.UTF8.GetBytes("""{"v":1,"displayName":"orders","accessTokenLifetime":"01:00:00"}""")),
            CancellationToken.None);
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);

        // Act
        IdentityHubStoreException exception = await Should.ThrowAsync<IdentityHubStoreException>(
            async () => await registry.ListAsync(cancellationToken: CancellationToken.None));

        // Assert
        exception.Code.ShouldBe(IdentityHubErrorCode.StoreRecordCorrupt);
        exception.Key!.Value.Value.ShouldBe(key);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - FindByAudienceAsync: Should find the stored registration that exposes an audience")]
    public async Task FindByAudienceAsync_WithAStoredAudience_ShouldReturnItsRegistration()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store, [TestApps.Api()]);
        await registry.TryAddAsync(TestApps.Api("billing-api", "api://billing"), CancellationToken.None);

        // Act
        IdentityApp? locked = await registry.FindByAudienceAsync("api://orders", CancellationToken.None);
        IdentityApp? stored = await registry.FindByAudienceAsync("api://billing", CancellationToken.None);
        IdentityApp? missing = await registry.FindByAudienceAsync("api://shipping", CancellationToken.None);
        IdentityApp? otherCase = await registry.FindByAudienceAsync("api://Billing", CancellationToken.None);

        // Assert
        locked!.Id.ShouldBe(IdentityAppId.FromName("orders-api"));
        locked.IsLocked.ShouldBeTrue();
        stored!.Id.ShouldBe(IdentityAppId.FromName("billing-api"));
        stored.IsLocked.ShouldBeFalse();
        stored.Version.ShouldNotBeNull();
        missing.ShouldBeNull();
        otherCase.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryAddAsync: Should store a new registration and report its version")]
    public async Task TryAddAsync_WithANewRegistration_ShouldStoreIt()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);

        // Act
        IdentityAppWriteResult result = await registry.TryAddAsync(TestApps.Api(), CancellationToken.None);

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.Written);
        result.IsApplied.ShouldBeTrue();
        result.Version.Value.ShouldNotBeNull();
        _store.CountHeld(_apps).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryAddAsync: Should answer Locked for an identifier code defines, without reaching the store")]
    public async Task TryAddAsync_WithAnIdentifierCodeDefines_ShouldAnswerLocked()
    {
        // Arrange
        var recording = new RecordingIdentityHubStore();
        IdentityAppRegistry registry = IdentityAppRegistry.Create(recording, [TestApps.Api()]);

        // Act
        IdentityAppWriteResult result = await registry.TryAddAsync(
            TestApps.Api(audience: "api://another"),
            CancellationToken.None);

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.Locked);
        result.IsApplied.ShouldBeFalse();
        recording.Calls.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryAddAsync: Should answer IdConflict for an identifier a stored registration has")]
    public async Task TryAddAsync_WithAStoredIdentifier_ShouldAnswerIdConflict()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);
        await registry.TryAddAsync(TestApps.Api(), CancellationToken.None);

        // Act
        IdentityAppWriteResult result = await registry.TryAddAsync(
            TestApps.Api(audience: "api://another"),
            CancellationToken.None);

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.IdConflict);
        (await registry.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None))!.Audiences.Single().Value.ShouldBe("api://orders");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryAddAsync: Should answer AudienceConflict for an audience code exposes, without reaching the store")]
    public async Task TryAddAsync_WithAnAudienceCodeExposes_ShouldAnswerAudienceConflict()
    {
        // Arrange
        var recording = new RecordingIdentityHubStore();
        IdentityAppRegistry registry = IdentityAppRegistry.Create(recording, [TestApps.Api()]);

        // Act
        IdentityAppWriteResult result = await registry.TryAddAsync(
            TestApps.Api("orders-api-v2", "api://orders"),
            CancellationToken.None);

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.AudienceConflict);
        result.ConflictingAudience.Value.ShouldBe("api://orders");
        recording.Calls.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryAddAsync: Should answer AudienceConflict naming the audience another stored registration exposes")]
    public async Task TryAddAsync_WithAnAudienceAStoredRegistrationExposes_ShouldNameTheAudience()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);
        await registry.TryAddAsync(TestApps.Api(), CancellationToken.None);
        IdentityApp contender = IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-api-v2"),
            Audiences = { "api://orders-v2", "api://orders" },
        });

        // Act
        IdentityAppWriteResult result = await registry.TryAddAsync(contender, CancellationToken.None);

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.AudienceConflict);
        result.ConflictingAudience.Value.ShouldBe("api://orders");
        (await registry.FindAsync(IdentityAppId.FromName("orders-api-v2"), CancellationToken.None)).ShouldBeNull();
        (await registry.FindByAudienceAsync("api://orders-v2", CancellationToken.None)).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryAddAsync: Should refuse a null registration")]
    public async Task TryAddAsync_WithANullRegistration_ShouldThrowArgumentNullException()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);

        // Act
        ArgumentNullException nullApp = await Should.ThrowAsync<ArgumentNullException>(
            async () => await registry.TryAddAsync(null!));

        // Assert
        nullApp.ParamName.ShouldBe("app");
        _store.CountHeld(_apps).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryAddAsync: Should store a registration that was read locked or stored elsewhere as a plain one")]
    public async Task TryAddAsync_WithARegistrationServedByAnotherRegistry_ShouldStoreItsContents()
    {
        // Arrange
        IdentityAppRegistry source = IdentityAppRegistry.Create(new InMemoryIdentityHubStore(), [TestApps.Api()]);
        IdentityApp locked = (await source.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None))!;
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);

        // Act
        IdentityAppWriteResult result = await registry.TryAddAsync(locked, CancellationToken.None);
        IdentityApp? stored = await registry.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None);

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.Written);
        stored!.IsLocked.ShouldBeFalse();
        stored.Version.ShouldBe(result.Version);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryReplaceAsync: Should replace a stored registration read at the expected version")]
    public async Task TryReplaceAsync_WithTheExpectedVersion_ShouldReplaceTheRegistration()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);
        await registry.TryAddAsync(TestApps.Api(), CancellationToken.None);
        IdentityApp read = (await registry.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None))!;
        IdentityAppDescriptor descriptor = IdentityAppDescriptor.From(read);
        descriptor.DisplayName = "Orders API v2";
        descriptor.Scopes.Add(IdentityAppScope.Create("orders.write"));

        // Act
        IdentityAppWriteResult result = await registry.TryReplaceAsync(
            IdentityApp.Create(descriptor),
            read.Version!.Value,
            CancellationToken.None);
        IdentityApp replaced = (await registry.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None))!;

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.Written);
        result.Version.ShouldNotBe(read.Version!.Value);
        replaced.Version.ShouldBe(result.Version);
        replaced.DisplayName.ShouldBe("Orders API v2");
        replaced.Scopes.Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryReplaceAsync: Should answer VersionConflict for a stale version and for a registration that is gone")]
    public async Task TryReplaceAsync_WithAStaleVersionOrNoRegistration_ShouldAnswerVersionConflict()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);
        IdentityAppWriteResult added = await registry.TryAddAsync(TestApps.Api(), CancellationToken.None);
        await registry.TryReplaceAsync(TestApps.Api(), added.Version, CancellationToken.None);

        // Act
        IdentityAppWriteResult stale = await registry.TryReplaceAsync(TestApps.Api(), added.Version, CancellationToken.None);
        IdentityAppWriteResult gone = await registry.TryReplaceAsync(
            TestApps.Api("billing-api", "api://billing"),
            added.Version,
            CancellationToken.None);

        // Assert
        stale.Status.ShouldBe(IdentityAppWriteStatus.VersionConflict);
        gone.Status.ShouldBe(IdentityAppWriteStatus.VersionConflict);
        (await registry.FindAsync(IdentityAppId.FromName("billing-api"), CancellationToken.None)).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryReplaceAsync: Should answer Locked for a registration code defines")]
    public async Task TryReplaceAsync_WithARegistrationCodeDefines_ShouldAnswerLocked()
    {
        // Arrange
        var recording = new RecordingIdentityHubStore();
        IdentityAppRegistry registry = IdentityAppRegistry.Create(recording, [TestApps.Api()]);

        // Act
        IdentityAppWriteResult result = await registry.TryReplaceAsync(TestApps.Api(), "1", CancellationToken.None);

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.Locked);
        recording.Calls.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryReplaceAsync: Should answer AudienceConflict for an audience another registration exposes")]
    public async Task TryReplaceAsync_WithAnAudienceAnotherRegistrationExposes_ShouldAnswerAudienceConflict()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store, [TestApps.Api("locked-api", "api://locked")]);
        await registry.TryAddAsync(TestApps.Api("orders-api", "api://orders"), CancellationToken.None);
        IdentityAppWriteResult billing = await registry.TryAddAsync(
            TestApps.Api("billing-api", "api://billing"),
            CancellationToken.None);

        // Act
        IdentityAppWriteResult stored = await registry.TryReplaceAsync(
            TestApps.Api("billing-api", "api://orders"),
            billing.Version,
            CancellationToken.None);
        IdentityAppWriteResult locked = await registry.TryReplaceAsync(
            TestApps.Api("billing-api", "api://locked"),
            billing.Version,
            CancellationToken.None);

        // Assert
        stored.Status.ShouldBe(IdentityAppWriteStatus.AudienceConflict);
        stored.ConflictingAudience.Value.ShouldBe("api://orders");
        locked.Status.ShouldBe(IdentityAppWriteStatus.AudienceConflict);
        locked.ConflictingAudience.Value.ShouldBe("api://locked");
        (await registry.FindByAudienceAsync("api://billing", CancellationToken.None))!.Id.ShouldBe(IdentityAppId.FromName("billing-api"));
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryReplaceAsync: Should free an audience the replacement no longer exposes")]
    public async Task TryReplaceAsync_DroppingAnAudience_ShouldLetAnotherRegistrationTakeIt()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);
        IdentityAppWriteResult added = await registry.TryAddAsync(TestApps.Api(), CancellationToken.None);

        // Act
        await registry.TryReplaceAsync(TestApps.Api("orders-api", "api://orders-v2"), added.Version, CancellationToken.None);
        IdentityAppWriteResult taken = await registry.TryAddAsync(
            TestApps.Api("legacy-api", "api://orders"),
            CancellationToken.None);

        // Assert
        taken.Status.ShouldBe(IdentityAppWriteStatus.Written);
        (await registry.FindByAudienceAsync("api://orders", CancellationToken.None))!.Id.ShouldBe(IdentityAppId.FromName("legacy-api"));
        (await registry.FindByAudienceAsync("api://orders-v2", CancellationToken.None))!.Id.ShouldBe(IdentityAppId.FromName("orders-api"));
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryReplaceAsync: Should refuse null and a default version")]
    public async Task TryReplaceAsync_WithNullOrADefaultVersion_ShouldThrow()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);

        // Act
        ArgumentNullException nullApp = await Should.ThrowAsync<ArgumentNullException>(
            async () => await registry.TryReplaceAsync(null!, "1"));
        ArgumentException noVersion = await Should.ThrowAsync<ArgumentException>(
            async () => await registry.TryReplaceAsync(TestApps.Api(), default));

        // Assert
        nullApp.ParamName.ShouldBe("app");
        noVersion.ParamName.ShouldBe("expectedVersion");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryRemoveAsync: Should remove a stored registration read at the expected version")]
    public async Task TryRemoveAsync_WithTheExpectedVersion_ShouldRemoveTheRegistration()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);
        IdentityAppWriteResult added = await registry.TryAddAsync(TestApps.Api(), CancellationToken.None);

        // Act
        IdentityAppWriteResult stale = await registry.TryRemoveAsync(IdentityAppId.FromName("orders-api"), "not-the-version", CancellationToken.None);
        IdentityAppWriteResult removed = await registry.TryRemoveAsync(IdentityAppId.FromName("orders-api"), added.Version, CancellationToken.None);
        IdentityAppWriteResult again = await registry.TryRemoveAsync(IdentityAppId.FromName("orders-api"), added.Version, CancellationToken.None);

        // Assert
        stale.Status.ShouldBe(IdentityAppWriteStatus.VersionConflict);
        removed.Status.ShouldBe(IdentityAppWriteStatus.Removed);
        removed.IsApplied.ShouldBeTrue();
        again.Status.ShouldBe(IdentityAppWriteStatus.VersionConflict);
        (await registry.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None)).ShouldBeNull();
        (await registry.FindByAudienceAsync("api://orders", CancellationToken.None)).ShouldBeNull();
        _store.CountHeld(_apps).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryRemoveAsync: Should answer Locked for a registration code defines")]
    public async Task TryRemoveAsync_WithARegistrationCodeDefines_ShouldAnswerLocked()
    {
        // Arrange
        var recording = new RecordingIdentityHubStore();
        IdentityAppRegistry registry = IdentityAppRegistry.Create(recording, [TestApps.Api()]);

        // Act
        IdentityAppWriteResult result = await registry.TryRemoveAsync(IdentityAppId.FromName("orders-api"), "1", CancellationToken.None);

        // Assert
        result.Status.ShouldBe(IdentityAppWriteStatus.Locked);
        recording.Calls.ShouldBeEmpty();
        (await registry.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - TryRemoveAsync: Should refuse a default identifier and a default version")]
    public async Task TryRemoveAsync_WithADefaultArgument_ShouldThrowArgumentException()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);

        // Act
        ArgumentException noId = await Should.ThrowAsync<ArgumentException>(async () => await registry.TryRemoveAsync(default, "1"));
        ArgumentException noVersion = await Should.ThrowAsync<ArgumentException>(async () => await registry.TryRemoveAsync(IdentityAppId.FromName("orders-api"), default));

        // Assert
        noId.ParamName.ShouldBe("id");
        noVersion.ParamName.ShouldBe("expectedVersion");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Shadowing: Should serve the registration code defines over a stored one with its identifier")]
    public async Task Shadowing_WithAStoredRegistrationCodeNowDefines_ShouldServeOnlyTheLockedOne()
    {
        // Arrange: a registration created at run time, then a deployment that defines it in code.
        IdentityAppRegistry before = IdentityAppRegistry.Create(_store);
        IdentityAppWriteResult added = await before.TryAddAsync(
            TestApps.Api("orders-api", "api://orders-runtime"),
            CancellationToken.None);
        IdentityAppRegistry after = IdentityAppRegistry.Create(_store, [TestApps.Api("orders-api", "api://orders")]);

        // Act
        IdentityApp found = (await after.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None))!;
        IdentityApp? byShadowedAudience = await after.FindByAudienceAsync("api://orders-runtime", CancellationToken.None);
        IdentityAppPage page = await after.ListAsync(cancellationToken: CancellationToken.None);
        IdentityAppWriteResult remove = await after.TryRemoveAsync(IdentityAppId.FromName("orders-api"), added.Version, CancellationToken.None);

        // Assert
        found.IsLocked.ShouldBeTrue();
        found.Audiences.Single().Value.ShouldBe("api://orders");
        byShadowedAudience.ShouldBeNull();
        page.Apps.Select(app => app.Id).ShouldBe(Ids("orders-api"));
        page.Apps.Single().IsLocked.ShouldBeTrue();
        remove.Status.ShouldBe(IdentityAppWriteStatus.Locked);
        _store.CountHeld(_apps).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Shadowing: Should serve the stored registration again once code no longer defines it")]
    public async Task Shadowing_WhenCodeNoLongerDefinesTheRegistration_ShouldServeTheStoredOneAgain()
    {
        // Arrange
        IdentityAppRegistry before = IdentityAppRegistry.Create(_store);
        await before.TryAddAsync(TestApps.Api("orders-api", "api://orders-runtime"), CancellationToken.None);
        IdentityAppRegistry.Create(_store, [TestApps.Api("orders-api", "api://orders")]);

        // Act
        IdentityAppRegistry rolledBack = IdentityAppRegistry.Create(_store);
        IdentityApp found = (await rolledBack.FindAsync(IdentityAppId.FromName("orders-api"), CancellationToken.None))!;

        // Assert
        found.IsLocked.ShouldBeFalse();
        found.Audiences.Single().Value.ShouldBe("api://orders-runtime");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Adoption: Should lock a registration created at run time once code defines its name")]
    public async Task Adoption_WhenCodeDefinesTheNameARegistrationWasCreatedUnder_ShouldServeTheCodeDefinitionLocked()
    {
        // Arrange: a registration created at run time under a name, with a secret issued at run
        // time, then a deployment whose code defines that name in another case.
        IdentityAppRegistry before = IdentityAppRegistry.Create(_store);
        IdentityAppWriteResult created = await before.TryAddAsync(
            IdentityApp.Create(new()
            {
                Id = IdentityAppId.FromName("Orders-Daemon"),
                DisplayName = "Created at run time",
                Grants = IdentityAppGrants.ClientCredentials,
                Credentials = { IdentityAppSecretCredential.Generate("issued-at-run-time", out string issued) },
            }),
            CancellationToken.None);
        IdentityAppSecretCredential deployed = IdentityAppSecretCredential.Generate("deployed", out string fromDeployment);
        IdentityApp defined = IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-daemon"),
            DisplayName = "Orders daemon",
            Grants = IdentityAppGrants.ClientCredentials,
            Credentials = { deployed },
        });

        // Act
        IdentityAppRegistry after = IdentityAppRegistry.Create(_store, [defined]);
        IdentityApp served = (await after.FindAsync(IdentityAppId.FromName("ORDERS-DAEMON"), CancellationToken.None))!;
        IdentityAppPage page = await after.ListAsync(cancellationToken: CancellationToken.None);
        IdentityAppWriteResult replace = await after.TryReplaceAsync(defined, created.Version, CancellationToken.None);
        IdentityAppWriteResult remove = await after.TryRemoveAsync(defined.Id, created.Version, CancellationToken.None);
        IdentityAppWriteResult add = await after.TryAddAsync(defined, CancellationToken.None);

        // Assert: code wins whole, so the secret issued at run time is no longer accepted.
        created.Status.ShouldBe(IdentityAppWriteStatus.Written);
        served.IsLocked.ShouldBeTrue();
        served.Version.ShouldBeNull();
        served.DisplayName.ShouldBe("Orders daemon");
        var secret = served.Credentials.Single().ShouldBeOfType<IdentityAppSecretCredential>();
        secret.Id.Value.ShouldBe("deployed");
        secret.Verify(fromDeployment, DateTimeOffset.UtcNow).ShouldBeTrue();
        secret.Verify(issued, DateTimeOffset.UtcNow).ShouldBeFalse();
        page.Apps.Single().ShouldBeSameAs(served);
        replace.Status.ShouldBe(IdentityAppWriteStatus.Locked);
        remove.Status.ShouldBe(IdentityAppWriteStatus.Locked);
        add.Status.ShouldBe(IdentityAppWriteStatus.Locked);
        _store.CountHeld(_apps).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Adoption: Should leave a registration created under a random identifier to the API")]
    public async Task Adoption_WithARegistrationCreatedUnderARandomIdentifier_ShouldNotLockIt()
    {
        // Arrange
        IdentityAppRegistry before = IdentityAppRegistry.Create(_store);
        IdentityAppId random = IdentityAppId.New();
        await before.TryAddAsync(
            IdentityApp.Create(new() { Id = random, DisplayName = "orders-api", Audiences = { "api://orders-runtime" } }),
            CancellationToken.None);

        // Act
        IdentityAppRegistry after = IdentityAppRegistry.Create(_store, [TestApps.Api()]);
        IdentityApp stored = (await after.FindAsync(random, CancellationToken.None))!;
        IdentityAppPage page = await after.ListAsync(cancellationToken: CancellationToken.None);

        // Assert
        stored.IsLocked.ShouldBeFalse();
        stored.Version.ShouldNotBeNull();
        page.Apps.Select(app => app.Id).ShouldBe([IdentityAppId.FromName("orders-api"), random]);
        page.Apps.Select(app => app.IsLocked).ShouldBe([true, false]);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - ListAsync: Should list the registrations defined in code first, then the stored ones")]
    public async Task ListAsync_WithLockedAndStoredRegistrations_ShouldListLockedFirst()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store, [TestApps.Web(), TestApps.Api()]);
        await registry.TryAddAsync(TestApps.Api("billing-api", "api://billing"), CancellationToken.None);

        // Act
        IdentityAppPage page = await registry.ListAsync(cancellationToken: CancellationToken.None);

        // Assert
        page.Continuation.ShouldBeNull();
        page.Apps.Select(app => app.Id).ShouldBe([.. InIdentifierOrder("orders-api", "orders-web"), IdentityAppId.FromName("billing-api")]);
        page.Apps.Select(app => app.IsLocked).ShouldBe([true, true, false]);
        page.Apps[2].Version.ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [IdentityHub] - ListAsync: Should return every registration exactly once, whatever the page size")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(100)]
    public async Task ListAsync_PagingWithALimit_ShouldReturnEveryRegistrationOnce(int limit)
    {
        // Arrange: three defined in code, four stored, one of which code shadows.
        IdentityAppRegistry seed = IdentityAppRegistry.Create(_store);
        await seed.TryAddAsync(TestApps.Api("stored-1", "api://stored-1"), CancellationToken.None);
        await seed.TryAddAsync(TestApps.Api("stored-2", "api://stored-2"), CancellationToken.None);
        await seed.TryAddAsync(TestApps.Api("locked-2", "api://shadowed"), CancellationToken.None);
        await seed.TryAddAsync(TestApps.Api("stored-3", "api://stored-3"), CancellationToken.None);
        IdentityAppRegistry registry = IdentityAppRegistry.Create(
            _store,
            [
                TestApps.Api("locked-3", "api://locked-3"),
                TestApps.Api("locked-1", "api://locked-1"),
                TestApps.Api("locked-2", "api://locked-2"),
            ]);

        // Act
        List<IdentityApp> listed = await ListAllAsync(registry, limit);

        // Assert
        listed.Select(app => app.Id).Take(3).ShouldBe(InIdentifierOrder("locked-1", "locked-2", "locked-3"));
        listed.Select(app => app.Id).Skip(3).ShouldBe(Ids("stored-1", "stored-2", "stored-3"), ignoreOrder: true);
        listed.Count(app => app.IsLocked).ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - ListAsync: Should continue into the stored registrations after a page the locked ones fill")]
    public async Task ListAsync_WhenTheLockedRegistrationsFillAPage_ShouldContinueIntoTheStore()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store, [TestApps.Api(), TestApps.Web()]);
        await registry.TryAddAsync(TestApps.Api("billing-api", "api://billing"), CancellationToken.None);

        // Act
        IdentityAppPage first = await registry.ListAsync(1, cancellationToken: CancellationToken.None);
        IdentityAppPage second = await registry.ListAsync(1, first.Continuation, CancellationToken.None);
        IdentityAppPage third = await registry.ListAsync(1, second.Continuation, CancellationToken.None);

        // Assert
        first.Apps.Single().Id.ShouldBe(IdentityAppId.FromName("orders-api"));
        first.Continuation.ShouldNotBeNull();
        second.Apps.Single().Id.ShouldBe(IdentityAppId.FromName("orders-web"));
        second.Continuation.ShouldNotBeNull();
        third.Apps.Single().Id.ShouldBe(IdentityAppId.FromName("billing-api"));
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - ListAsync: Should list an empty registry as one empty last page")]
    public async Task ListAsync_WithNoRegistrations_ShouldReturnAnEmptyLastPage()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);

        // Act
        IdentityAppPage page = await registry.ListAsync(cancellationToken: CancellationToken.None);

        // Assert
        page.Apps.ShouldBeEmpty();
        page.Continuation.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - ListAsync: Should follow a store that returns short and empty pages")]
    public async Task ListAsync_OverAStoreThatPagesShort_ShouldStillReturnEveryRegistration()
    {
        // Arrange
        IdentityAppRegistry seed = IdentityAppRegistry.Create(_store);
        await seed.TryAddAsync(TestApps.Api("stored-1", "api://stored-1"), CancellationToken.None);
        await seed.TryAddAsync(TestApps.Api("stored-2", "api://stored-2"), CancellationToken.None);
        await seed.TryAddAsync(TestApps.Api("stored-3", "api://stored-3"), CancellationToken.None);
        IdentityAppRegistry registry = IdentityAppRegistry.Create(
            new ShortPageIdentityHubStore(_store),
            [TestApps.Api("locked-1", "api://locked-1")]);

        // Act
        List<IdentityApp> listed = await ListAllAsync(registry, 10);
        IdentityApp? byAudience = await registry.FindByAudienceAsync("api://stored-2", CancellationToken.None);

        // Assert
        listed.Select(app => app.Id).ShouldBe(Ids("locked-1", "stored-1", "stored-2", "stored-3"), ignoreOrder: true);
        byAudience!.Id.ShouldBe(IdentityAppId.FromName("stored-2"));
    }

    [Theory(DisplayName = "Cohesion Test [IdentityHub] - ListAsync: Should refuse a continuation it did not issue")]
    [InlineData("x")]
    [InlineData("c")]
    [InlineData("c0")]
    [InlineData("c2")]
    [InlineData("c99")]
    [InlineData("c-1")]
    [InlineData("c1x")]
    [InlineData("snot-a-store-token")]
    public async Task ListAsync_WithAContinuationItDidNotIssue_ShouldThrowContinuationInvalid(string continuation)
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store, [TestApps.Api(), TestApps.Web()]);

        // Act
        IdentityHubStoreException exception = await Should.ThrowAsync<IdentityHubStoreException>(
            async () => await registry.ListAsync(10, continuation, CancellationToken.None));

        // Assert
        exception.Code.ShouldBe(IdentityHubErrorCode.StoreContinuationInvalid);
        exception.Set!.Value.Value.ShouldBe("apps");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - ListAsync: Should refuse a limit out of range and an empty continuation")]
    public async Task ListAsync_WithAnInvalidArgument_ShouldThrow()
    {
        // Arrange
        IdentityAppRegistry registry = IdentityAppRegistry.Create(_store);

        // Act
        ArgumentOutOfRangeException zero = await Should.ThrowAsync<ArgumentOutOfRangeException>(
            async () => await registry.ListAsync(0));
        ArgumentOutOfRangeException tooMany = await Should.ThrowAsync<ArgumentOutOfRangeException>(
            async () => await registry.ListAsync(IdentityAppPage.MaxLimit + 1));
        ArgumentException empty = await Should.ThrowAsync<ArgumentException>(
            async () => await registry.ListAsync(10, string.Empty));

        // Assert
        zero.ParamName.ShouldBe("limit");
        tooMany.ParamName.ShouldBe("limit");
        empty.ParamName.ShouldBe("continuation");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Writes: Should report a status the store cannot answer a write with as a store failure")]
    public async Task Writes_WhenTheStoreAnswersWithAnImpossibleStatus_ShouldThrowIdentityHubStoreException()
    {
        // Arrange
        var recording = new RecordingIdentityHubStore { WriteResult = IdentityHubWriteResult.VersionConflict };
        IdentityAppRegistry registry = IdentityAppRegistry.Create(recording);

        // Act
        IdentityHubStoreException add = await Should.ThrowAsync<IdentityHubStoreException>(
            async () => await registry.TryAddAsync(TestApps.Api(), CancellationToken.None));
        recording.WriteResult = IdentityHubWriteResult.KeyConflict;
        IdentityHubStoreException replace = await Should.ThrowAsync<IdentityHubStoreException>(
            async () => await registry.TryReplaceAsync(TestApps.Api(), "1", CancellationToken.None));

        // Assert
        add.Code.ShouldBe(IdentityHubErrorCode.Unknown);
        add.Set!.Value.Value.ShouldBe("apps");
        replace.Code.ShouldBe(IdentityHubErrorCode.Unknown);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Writes: Should pass the caller's cancellation token to the store")]
    public async Task Writes_WithACancellationToken_ShouldPassItToTheStore()
    {
        // Arrange
        var recording = new RecordingIdentityHubStore();
        IdentityAppRegistry registry = IdentityAppRegistry.Create(recording);
        using var source = new CancellationTokenSource();

        // Act
        await registry.TryAddAsync(TestApps.Api(), source.Token);

        // Assert
        recording.Calls.ShouldBe(["TryAddCoreAsync"]);
        recording.Set.Value.ShouldBe("apps");
        recording.Record!.Key.Value.ShouldBe(ordersApiId);
        recording.CancellationToken.ShouldBe(source.Token);
    }

    private static IdentityAppId[] Ids(params string[] names)
    {
        return names.Select(name => IdentityAppId.FromName(name)).ToArray();
    }

    // The order the registry documents for its locked registrations: the ordinal order of the
    // identifiers' text. Sorting the text here keeps the expectation apart from Guid.CompareTo.
    private static IdentityAppId[] InIdentifierOrder(params string[] names)
    {
        return Ids(names).OrderBy(id => id.ToString(), StringComparer.Ordinal).ToArray();
    }

    private static async Task<List<IdentityApp>> ListAllAsync(IdentityAppRegistry registry, int limit)
    {
        var listed = new List<IdentityApp>();
        string? continuation = null;
        int pages = 0;
        do
        {
            IdentityAppPage page = await registry.ListAsync(limit, continuation, CancellationToken.None);
            page.Apps.Count.ShouldBeLessThanOrEqualTo(limit);
            listed.AddRange(page.Apps);
            continuation = page.Continuation;
            (++pages).ShouldBeLessThan(100);
        }
        while (continuation is not null);

        return listed;
    }
}
