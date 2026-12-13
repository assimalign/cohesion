using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Configuration;

using ConfigurationPath = Assimalign.Cohesion.Configuration.Path;

namespace Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;

/// <summary>
/// Wraps a configuration and records the full path of every entry a reader asks for, present or
/// not, including the entries it asks a section for. The appconfig schema tests compare the paths
/// the HTTP binder reads with the keys the schema describes.
/// </summary>
internal sealed class RecordingConfiguration : IConfiguration
{
    private readonly IConfiguration _inner;
    private readonly HashSet<string> _paths = new(StringComparer.Ordinal);

    public RecordingConfiguration(IConfiguration inner)
    {
        _inner = inner;
    }

    /// <summary>
    /// Gets every path read so far, colon-delimited (<c>Http:Endpoints:Public:Port</c>).
    /// </summary>
    public IReadOnlyCollection<string> Paths => _paths;

    public string? this[ConfigurationPath path]
    {
        get
        {
            Record(path);
            return _inner[path];
        }
        set => _inner[path] = value;
    }

    public IEnumerable<IConfigurationProvider> Providers => _inner.Providers;

    public IConfigurationEntry? GetEntry(ConfigurationPath path)
    {
        Record(path);
        return Wrap(_inner.GetEntry(path), path);
    }

    public IEnumerator<IConfigurationEntry> GetEnumerator() => _inner.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void Record(ConfigurationPath path)
    {
        _paths.Add(string.Join(':', Array.ConvertAll(path.Keys, key => key.ToString())));
    }

    private IConfigurationEntry? Wrap(IConfigurationEntry? entry, ConfigurationPath path)
    {
        return entry is IConfigurationSection section ? new RecordingSection(this, section, path) : entry;
    }

    private sealed class RecordingSection : IConfigurationSection
    {
        private readonly RecordingConfiguration _owner;
        private readonly IConfigurationSection _inner;
        private readonly ConfigurationPath _path;

        public RecordingSection(RecordingConfiguration owner, IConfigurationSection inner, ConfigurationPath path)
        {
            _owner = owner;
            _inner = inner;
            _path = path;
        }

        public Key Key => _inner.Key;

        public ConfigurationPath Path => _inner.Path;

        public string ProviderName => _inner.ProviderName;

        public IChangeToken GetChangeToken() => _inner.GetChangeToken();

        public IConfigurationEntry? GetEntry(ConfigurationPath path)
        {
            ConfigurationPath full = ConfigurationPath.Combine(_path, path);
            _owner.Record(full);
            return _owner.Wrap(_inner.GetEntry(path), full);
        }

        public IEnumerable<IConfigurationEntry> GetChildren()
        {
            foreach (IConfigurationEntry child in _inner.GetChildren())
            {
                yield return _owner.Wrap(child, ConfigurationPath.Combine(_path, child.Key))!;
            }
        }
    }
}
