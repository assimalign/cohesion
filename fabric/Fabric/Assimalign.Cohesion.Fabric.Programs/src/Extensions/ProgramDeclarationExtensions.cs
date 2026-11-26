using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Fabric.Internal;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides the program-specific declaration hooks used by providers and platform packages.
/// </summary>
public static class ProgramDeclarationExtensions
{
    extension(IResourceDeclarationContext context)
    {
        /// <summary>Gets the defaults supplied by the program type, if any.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public ProgramDescriptor? ProgramDescriptor => ProgramDeclarationContext.Find(context.Identity)?.Defaults;

        /// <summary>
        /// Validates that the program has a single source and that a supplied image name is well formed.
        /// </summary>
        /// <param name="project">The program project, if supplied.</param>
        /// <param name="image">The program image, if supplied.</param>
        /// <exception cref="InvalidOperationException">The declaration supplies neither or both sources, or the image name is invalid.</exception>
        /// <remarks>For use by provider, fabric or platform packages.</remarks>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void Source(Project? project, string? image)
        {
            if ((project is null) == (image is null))
            {
                throw context.Refuse(project is null
                    ? ErrorMessages.ProgramSourceMissing
                    : ErrorMessages.ProgramSourcesConflict);
            }
            if (image is not null && (image.Length == 0 || image.Any(char.IsWhiteSpace)))
            {
                throw context.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ImageNameInvalid, image));
            }
        }

        /// <summary>Records the workload's placement class.</summary>
        /// <param name="workloadClass">The class selected for the workload.</param>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void ReportClass(WorkloadClass? workloadClass)
            => ProgramDeclarationContext.For(context).Class = workloadClass;

        /// <summary>Records the tier names of a composite resource.</summary>
        /// <param name="tiers">The names of the composite tiers.</param>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void ReportComposite(params string[] tiers)
            => ProgramDeclarationContext.For(context).Composite = string.Join(" and ", tiers);

        /// <summary>
        /// Reports the effective size and its origin.
        /// </summary>
        /// <param name="size">The declared workload size, if supplied.</param>
        /// <param name="tier">The defaults of the tier, if applicable.</param>
        /// <param name="prefix">The prefix for the reported value.</param>
        /// <remarks>For use by provider, fabric or platform packages.</remarks>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void ReportSize(Size? size, ProgramDescriptor? tier = null, string prefix = "")
            => context.Fact($"{prefix}size {size ?? (tier ?? context.ProgramDescriptor)?.Size ?? Size.Small} "
                + (size is null ? "(type default)" : "(AppHost)"));

        /// <summary>
        /// Records the effective scale and reports its origin.
        /// </summary>
        /// <param name="scale">The declared instance count or range, if supplied.</param>
        /// <param name="prefix">The prefix for the reported value.</param>
        /// <remarks>For use by provider, fabric or platform packages.</remarks>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void ReportScale(Scale? scale, string prefix = "")
        {
            var program = ProgramDeclarationContext.For(context);
            var effective = scale ?? 1;
            program.Scale = effective;
            if (prefix.Length == 0)
            {
                program.ResourceScale = effective;
            }
            context.Fact($"{prefix}instances {effective} {(scale is null ? "(type default)" : "(AppHost)")}"
                + context.InProcessRule("1"));
        }

        /// <summary>
        /// Records the instance count and whether the declaration overrides it.
        /// </summary>
        /// <param name="instances">The instance count supplied by the declaration, if any.</param>
        /// <exception cref="InvalidOperationException">The instance count is less than one.</exception>
        /// <remarks>For use by provider, fabric or platform packages.</remarks>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void ReportInstances(int? instances)
        {
            if (instances is < 1)
            {
                throw context.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.InstanceCountInvalid, instances));
            }
            ProgramDeclarationContext.For(context).ResourceScale = instances ?? 1;
            context.Fact($"instances {instances ?? 1} {(instances is null ? "(type)" : "(hatch)")}" + context.InProcessRule("1"));
        }

        /// <summary>
        /// Reports the effective storage size and its origin.
        /// </summary>
        /// <param name="storage">The requested storage size, if supplied.</param>
        /// <param name="tier">The defaults of the tier, if applicable.</param>
        /// <param name="prefix">The prefix for the reported value.</param>
        /// <remarks>For use by provider, fabric or platform packages.</remarks>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void ReportStorage(ByteSize? storage, ProgramDescriptor? tier = null, string prefix = "")
        {
            if ((storage ?? (tier ?? context.ProgramDescriptor)?.Storage) is { } size)
            {
                context.Fact($"{prefix}storage {size} {(storage is null ? "(type default)" : "(AppHost)")}");
            }
        }

        /// <summary>Validates and records additional ports.</summary>
        /// <param name="added">The ports contributed by the declaration.</param>
        /// <param name="where">The location described by the diagnostic.</param>
        /// <exception cref="InvalidOperationException">A port name or number/protocol pair is already used.</exception>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void AddPorts(IEnumerable<ProgramPortDescriptor> added, string where)
            => ProgramDeclarationContext.For(context).AddPorts(context, added, where);

        /// <summary>
        /// Validates the operable setting patterns and reports affected keys.
        /// </summary>
        /// <param name="listed">The patterns supplied by the AppHost.</param>
        /// <param name="settings">The settings assigned to the declaration, if any.</param>
        /// <param name="byType">The patterns made operable by the resource type.</param>
        /// <param name="reserved">The setting sections reserved by the resource type.</param>
        /// <exception cref="InvalidOperationException">A pattern is malformed, redundant, reserved, or names a setting that holds a reference.</exception>
        /// <exception cref="FabricDeclarationException">A pattern contains reference text.</exception>
        /// <remarks>For use by provider, fabric or platform packages.</remarks>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void ReportOperableSettings(
            IReadOnlyList<string> listed,
            Settings? settings,
            IReadOnlyList<string> byType,
            IReadOnlyList<string> reserved)
        {
            static string Key(string key) => key.Replace("__", ":");
            static bool Covers(string pattern, string key)
                => Key(pattern).EndsWith(":*")
                    ? Key(key).StartsWith(Key(pattern)[..^1], StringComparison.OrdinalIgnoreCase)
                    : string.Equals(Key(pattern), Key(key), StringComparison.OrdinalIgnoreCase);
            var wiring = (settings?.Entries() ?? []).Where(entry => entry.Value.Value.Ref is not null)
                .Select(entry => entry.Key).ToArray();
            for (var index = 0; index < listed.Count; index++)
            {
                var pattern = FabricDeclarationException.ThrowIfLiteralContainsReference(listed[index]);
                if (Key(pattern) == "*")
                {
                    throw context.Refuse(ErrorMessages.OperableSettingsWildcard);
                }
                var segments = Key(pattern).Split(':');
                var named = segments[^1] == "*" ? segments[..^1] : segments;
                if (named.Length == 0 || named.Any(segment => segment.Length == 0 || segment.Contains('*')
                    || segment.Any(char.IsWhiteSpace)))
                {
                    throw context.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.OperableSettingPatternInvalid, pattern));
                }
                if (reserved.Contains(named[0], StringComparer.OrdinalIgnoreCase))
                {
                    var typeLists = byType.Where(key => string.Equals(Key(key).Split(':')[0], named[0],
                        StringComparison.OrdinalIgnoreCase)).ToArray();
                    throw context.Refuse(typeLists.Length == 0
                    ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.ReservedOperableSetting, pattern, named[0], context.Identity.Type)
                    : string.Format(CultureInfo.CurrentCulture, ErrorMessages.ListedReservedOperableSetting, pattern, named[0], context.Identity.Type, string.Join(" and ", typeLists)));
                }
                if (listed.Take(index).FirstOrDefault(other => string.Equals(Key(other), Key(pattern),
                    StringComparison.OrdinalIgnoreCase)) is { } first)
                {
                    throw context.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateOperableSetting, first, pattern));
                }
                if (segments[^1] != "*" && wiring.FirstOrDefault(key => Covers(pattern, key)) is { } reference)
                {
                    throw context.Refuse(string.Format(CultureInfo.CurrentCulture, ErrorMessages.OperableSettingReferencesResource, pattern, reference));
                }
            }
            if (byType.Count + listed.Count == 0)
            {
                return;
            }
            var patterns = byType.Concat(listed).ToArray();
            var wired = wiring.Where(key => patterns.Any(pattern => Covers(pattern, key))).ToArray();
            context.Fact("operable settings "
                + string.Join(" and ", byType.Select(key => $"{key} (type)")
                    .Concat(listed.Select(key => $"{key} (AppHost)")))
                + (wired.Length == 0 ? "" : $"; set to a reference, so not operable: {string.Join(" and ", wired)}"));
        }
    }
}
