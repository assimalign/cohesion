using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.Workloads;

/// <summary>
/// A workload: a container image or a program that the platform runs.
/// </summary>
public sealed class WorkloadResource : Resource<WorkloadResourceProperties>, IResourceReadable<WorkloadResource>
{
    private const string periodFormat = "c";

    /// <summary>
    /// Creates a workload with default properties.
    /// </summary>
    /// <param name="name">The name of the workload.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    public WorkloadResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = ResourceCategory.Workload;
        Properties = new WorkloadResourceProperties();
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    static ResourceCategory IResourceReadable<WorkloadResource>.Category => ResourceCategory.Workload;

    /// <summary>
    /// Gets the image and, when supplied, the program by assembly name or project path, with its tier.
    /// </summary>
    /// <exception cref="InvalidOperationException">The properties have no source or declare both a standalone image and a program.</exception>
    /// <exception cref="ArgumentException">The tier is empty or white space.</exception>
    public WorkloadSource Source
    {
        get
        {
            if (HasImage(Properties))
            {
                return HasProgramSource(Properties)
                    ? throw new InvalidOperationException(ErrorMessages.WorkloadSourceAmbiguous)
                    : WorkloadSource.FromImage(Properties.Image!);
            }

            var image = GetProgramImage(Properties);
            var program = GetProgram(Properties);
            if (program is not null)
            {
                return WorkloadSource.FromProgram(program, Properties.Tier, image);
            }
            return image is not null
                ? WorkloadSource.FromImage(image)
                : throw new InvalidOperationException(ErrorMessages.WorkloadSourceRequired);
        }
    }

    internal static bool HasImage(WorkloadResourceProperties properties) => !string.IsNullOrWhiteSpace(properties.Image);

    internal static bool HasProgramSource(WorkloadResourceProperties properties)
        => GetProgram(properties) is not null || GetProgramImage(properties) is not null;

    internal static string? GetProgramImage(WorkloadResourceProperties properties)
        => string.IsNullOrWhiteSpace(properties.Program?.Image) ? null : properties.Program.Image;

    // The program by assembly name, else by project path, or null when the properties name no program.
    internal static string? GetProgram(WorkloadResourceProperties properties)
    {
        var program = properties.Program;
        if (program is null)
        {
            return null;
        }
        return !string.IsNullOrWhiteSpace(program.AssemblyName) ? program.AssemblyName
            : !string.IsNullOrWhiteSpace(program.ProjectPath) ? program.ProjectPath
            : null;
    }

    static WorkloadResource IResourceReadable<WorkloadResource>.Read(ResourceAddress address, ResourceModelReader reader)
    {
        var workload = new WorkloadResource(address.Resource.Name);
        var properties = workload.Properties;
        properties.Image = reader.ReadString("image");
        if (reader.TryReadProperty("program", out var program) && !program.IsNull)
        {
            properties.Program = new ProgramInfo
            {
                ProjectPath = program.ReadString("projectPath"),
                AssemblyName = program.ReadString("assemblyName"),
                Image = program.ReadString("image"),
            };
        }
        properties.Tier = reader.ReadString("tier");
        var replicas = reader.ReadInt64("replicas", 1);
        if (replicas is < int.MinValue or > int.MaxValue)
        {
            throw Invalid("replicas", address, replicas.ToString(CultureInfo.InvariantCulture));
        }
        properties.Replicas = (int)replicas;
        ReadPorts(reader, address, properties.Ports);
        if (reader.TryReadProperty("settings", out var settings) && !settings.IsNull)
        {
            foreach (var (key, _) in settings.ReadProperties())
            {
                properties.Settings[key] = settings.ReadValue(key, static value => value.ReadString())
                    ?? throw Required($"settings.{key}", address);
            }
        }
        properties.Stateful = reader.ReadBoolean("stateful", false);
        properties.OneShot = reader.ReadBoolean("oneShot", false);
        ReadMounts(reader, address, properties.Mounts);
        if (reader.TryReadProperty("readiness", out var readiness) && !readiness.IsNull)
        {
            properties.Readiness = ReadProbe(readiness, address);
        }
        var identity = reader.ReadString("identity");
        if (identity is not null)
        {
            properties.Identity = ReadId(identity, "identity", address);
        }
        return workload;
    }

    private static void ReadPorts(ResourceModelReader reader, ResourceAddress address, IList<WorkloadPort> ports)
    {
        if (!reader.TryReadProperty("ports", out var items) || items.IsNull)
        {
            return;
        }
        foreach (var item in items.ReadItems())
        {
            var path = $"ports[{ports.Count}]";
            var name = item.ReadString("name") ?? throw Required($"{path}.name", address);
            if (!item.TryReadProperty("number", out var number) || number.IsNull)
            {
                throw Required($"{path}.number", address);
            }
            var value = number.ReadInt64();
            var text = item.ReadString("protocol");
            var protocol = WorkloadPortProtocol.Tcp;
            if (text is not null && (text.Length == 0 || !char.IsAsciiLetter(text[0]) ||
                !Enum.TryParse(text, ignoreCase: false, out protocol) || !Enum.IsDefined(protocol)))
            {
                throw Invalid($"{path}.protocol", address, text);
            }
            if (value is < int.MinValue or > int.MaxValue)
            {
                throw Invalid($"{path}.number", address, value.ToString(CultureInfo.InvariantCulture));
            }
            try
            {
                ports.Add(new WorkloadPort(name, (int)value, protocol));
            }
            catch (ArgumentException exception)
            {
                throw Invalid(path, address, exception.Message, exception);
            }
        }
    }

    private static void ReadMounts(ResourceModelReader reader, ResourceAddress address, IList<WorkloadMount> mounts)
    {
        if (!reader.TryReadProperty("mounts", out var items) || items.IsNull)
        {
            return;
        }
        foreach (var item in items.ReadItems())
        {
            var path = $"mounts[{mounts.Count}]";
            var volume = ReadId(item.ReadString("volume") ?? throw Required($"{path}.volume", address), $"{path}.volume", address);
            var target = item.ReadString("path") ?? throw Required($"{path}.path", address);
            try
            {
                mounts.Add(new WorkloadMount(volume, target));
            }
            catch (ArgumentException exception)
            {
                throw Invalid(path, address, exception.Message, exception);
            }
        }
    }

    private static WorkloadProbe ReadProbe(ResourceModelReader reader, ResourceAddress address)
    {
        var port = reader.ReadString("port") ?? throw Required("readiness.port", address);
        var path = reader.ReadString("path") ?? throw Required("readiness.path", address);
        var text = reader.ReadString("period");
        TimeSpan? period = null;
        if (text is not null)
        {
            if (!TimeSpan.TryParseExact(text, periodFormat, CultureInfo.InvariantCulture, out var value))
            {
                throw Invalid("readiness.period", address, text);
            }
            period = value;
        }
        return new WorkloadProbe(port, path, period);
    }

    private static ResourceId ReadId(string text, string name, ResourceAddress address)
    {
        try
        {
            return text;
        }
        catch (FormatException exception)
        {
            throw Invalid(name, address, exception.Message, exception);
        }
    }

    private static InvalidDataException Required(string name, ResourceAddress address)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PropertyRequired, name, address.Resource));

    private static InvalidDataException Invalid(string name, ResourceAddress address, string detail, Exception? inner = null)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PropertyInvalid, name, address.Resource, detail), inner);

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
    {
        var properties = Properties;
        writer.WriteString("image", properties.Image);
        if (properties.Program is { } program)
        {
            writer.WriteStartObject("program");
            writer.WriteString("projectPath", program.ProjectPath);
            writer.WriteString("assemblyName", program.AssemblyName);
            if (GetProgramImage(properties) is { } programImage)
            {
                writer.WriteString("image", programImage);
            }
            writer.WriteEndObject();
        }
        writer.WriteString("tier", properties.Tier);
        writer.WriteNumber("replicas", properties.Replicas);
        writer.WriteStartArray("ports");
        foreach (var port in properties.Ports)
        {
            writer.WriteStartObject();
            writer.WriteString("name", port.Name);
            writer.WriteNumber("number", port.Number);
            writer.WriteString("protocol", port.Protocol.ToString());
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteStartObject("settings");
        foreach (var (key, value) in properties.Settings)
        {
            writer.WriteValue(key, value, static (target, literal) => target.WriteString(literal));
        }
        writer.WriteEndObject();
        writer.WriteBoolean("stateful", properties.Stateful);
        writer.WriteBoolean("oneShot", properties.OneShot);
        writer.WriteStartArray("mounts");
        foreach (var mount in properties.Mounts)
        {
            writer.WriteStartObject();
            writer.WriteString("volume", mount.Volume.Value);
            writer.WriteString("path", mount.Path);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        if (properties.Readiness is { } readiness)
        {
            writer.WriteStartObject("readiness");
            writer.WriteString("port", readiness.Port);
            writer.WriteString("path", readiness.Path);
            writer.WriteString("period", readiness.Period?.ToString(periodFormat, CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }
        writer.WriteString("identity", properties.Identity?.Value);
    }

    /// <inheritdoc />
    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn)
        => new WorkloadResourceDefinition(this, dependsOn);
}
