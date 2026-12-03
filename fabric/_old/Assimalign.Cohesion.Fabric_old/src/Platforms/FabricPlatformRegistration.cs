using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// What one platform contributed when it was configured: its extensions, its platform-native
/// providers, its area drivers, and its fault classifiers.
/// </summary>
/// <remarks>
/// The ResourceManager and the AppHost each create one registration for the platform they
/// compile in. The registration is complete when <see cref="Create"/> returns; a registry the
/// platform kept refuses later registrations.
/// </remarks>
[DebuggerDisplay("{Name,nq} {ContractVersion,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class FabricPlatformRegistration
{
    private readonly List<IFabricPlatformOptionsReader> _extensions = [];
    private readonly List<IFabricResourceProvider> _resourceProviders = [];
    private readonly List<IFabricFaultClassifier> _faultClassifiers = [];
    private readonly Dictionary<ResourceTypeName, IFabricDriver> _drivers = [];

    private FabricPlatformRegistration(IFabricPlatform platform)
    {
        Platform = platform;
    }

    /// <summary>
    /// Gets the platform.
    /// </summary>
    public IFabricPlatform Platform { get; }

    /// <summary>
    /// Gets the platform's name.
    /// </summary>
    public PlatformName Name => Platform.Name;

    /// <summary>
    /// Gets the platform's contract version.
    /// </summary>
    public PlatformApiVersion ContractVersion => Platform.Version;

    /// <summary>
    /// Gets the typed platform extensions, in registration order.
    /// </summary>
    public IReadOnlyList<IFabricPlatformOptionsReader> Extensions => _extensions;

    /// <summary>
    /// Gets the platform-native providers, in registration order.
    /// </summary>
    public IReadOnlyList<IFabricResourceProvider> ResourceProviders => _resourceProviders;

    /// <summary>
    /// Gets the fault classifiers, in registration order.
    /// </summary>
    public IReadOnlyList<IFabricFaultClassifier> FaultClassifiers => _faultClassifiers;

    /// <summary>
    /// Finds the registered driver for a portable fabric resource type.
    /// </summary>
    /// <param name="resourceType">The resource type to look up.</param>
    /// <param name="driver">The registered driver if found, otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the resource type has a driver.</returns>
    public bool TryGetDriver(ResourceTypeName resourceType, [NotNullWhen(true)] out IFabricDriver? driver)
        => _drivers.TryGetValue(resourceType, out driver);

    /// <summary>
    /// Configures a platform without requiring drivers for specific resource types.
    /// </summary>
    /// <param name="platform">The platform.</param>
    /// <returns>The registration.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="platform"/> or a registered component is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when platform configuration is invalid.</exception>
    public static FabricPlatformRegistration Create(IFabricPlatform platform)
        => Create(platform, []);

    /// <summary>
    /// Configures a platform and checks that it serves the required portable resource types.
    /// </summary>
    /// <param name="platform">The platform.</param>
    /// <param name="requiredResourceTypes">The portable resource types the caller requires drivers for.</param>
    /// <returns>The validated registration.</returns>
    /// <exception cref="ArgumentNullException">Thrown when an argument or a registered component is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when platform configuration is invalid or a required resource type has no driver.</exception>
    public static FabricPlatformRegistration Create(IFabricPlatform platform, IEnumerable<ResourceTypeName> requiredResourceTypes)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(requiredResourceTypes);

        if (platform.Name == default)
        {
            throw new InvalidOperationException(ErrorMessages.PlatformDefaultName);
        }

        if (platform.Version == default)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformDefaultContractVersion, platform.Name));
        }

        var registration = new FabricPlatformRegistration(platform);
        var registry = new Registry(registration);
        platform.Configure(registry);
        registry.Complete();

        foreach (var resourceType in requiredResourceTypes)
        {
            if (!registration._drivers.ContainsKey(resourceType))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformDriverMissing, registration.Name, resourceType));
            }
        }

        return registration;
    }

    private sealed class Registry : IFabricPlatformRegistry
    {
        private readonly FabricPlatformRegistration _registration;
        private readonly HashSet<ResourceTypeName> _resourceTypes = [];
        private readonly HashSet<ResourceTypeName> _extensionHosts = [];
        private readonly HashSet<Type> _driverContracts = [];
        private bool _completed;

        public Registry(FabricPlatformRegistration registration)
        {
            _registration = registration;
        }

        public void Complete() => _completed = true;

        public IFabricPlatformRegistry AddDriver<TDriver>(TDriver driver) where TDriver : class, IFabricDriver
        {
            ArgumentNullException.ThrowIfNull(driver);
            EnsureOpen();

            var resourceType = driver.ResourceType;
            var contract = typeof(TDriver);

            if (resourceType == default)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformDriverTypeMissing, _registration.Name, contract));
            }

            if (_registration._drivers.ContainsKey(resourceType))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformDriverDuplicate, _registration.Name, resourceType));
            }

            if (!_driverContracts.Add(contract))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformDriverContractDuplicate, _registration.Name, contract, resourceType));
            }

            _registration._drivers.Add(resourceType, driver);
            return this;
        }

        public IFabricPlatformRegistry AddOptionsReader<TOptions>(FabricPlatformOptionsReader<TOptions> extension) where TOptions : class
        {
            ArgumentNullException.ThrowIfNull(extension);
            EnsureOpen();

            if (extension.Platform != _registration.Name)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformExtensionForeign, _registration.Name, extension.Platform));
            }

            if (!_extensionHosts.Add(extension.HostType))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformExtensionDuplicate, _registration.Name, extension.HostType));
            }

            _registration._extensions.Add(extension);
            return this;
        }

        public IFabricPlatformRegistry AddResourceProvider(IFabricResourceProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            EnsureOpen();

            foreach (var type in provider.Manifest.Types)
            {
                if (!_resourceTypes.Add(type.Type))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformResourceTypeDuplicate, _registration.Name, type.Type));
                }
            }

            _registration._resourceProviders.Add(provider);
            return this;
        }

        public IFabricPlatformRegistry AddFaultClassifier(IFabricFaultClassifier classifier)
        {
            ArgumentNullException.ThrowIfNull(classifier);
            EnsureOpen();

            _registration._faultClassifiers.Add(classifier);
            return this;
        }

        private void EnsureOpen()
        {
            if (_completed)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlatformRegistrationCompleted, _registration.Name));
            }
        }
    }

    private sealed class DebugView
    {
        private readonly FabricPlatformRegistration _registration;

        public DebugView(FabricPlatformRegistration registration)
        {
            _registration = registration;
        }

        public PlatformName Name => _registration.Name;

        public PlatformApiVersion ContractVersion => _registration.ContractVersion;

        public IReadOnlyList<IFabricPlatformOptionsReader> Extensions => _registration.Extensions;

        public IReadOnlyList<IFabricResourceProvider> ResourceProviders => _registration.ResourceProviders;

        public IReadOnlyList<IFabricFaultClassifier> FaultClassifiers => _registration.FaultClassifiers;
    }
}
