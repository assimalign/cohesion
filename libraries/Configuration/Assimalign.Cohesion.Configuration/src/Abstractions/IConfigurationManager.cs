namespace Assimalign.Cohesion.Configuration;

/// <summary>
/// Defines a mutable configuration root that can load additional providers at runtime.
/// It accepts providers until it is built through <see cref="IConfigurationBuilder"/>.
/// </summary>
public interface IConfigurationManager : IConfiguration, IConfigurationBuilder;