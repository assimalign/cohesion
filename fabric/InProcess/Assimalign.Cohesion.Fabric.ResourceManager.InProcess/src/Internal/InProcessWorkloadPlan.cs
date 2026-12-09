using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Internal;

internal sealed record InProcessWorkloadPlan(
    string Project,
    string? Tier,
    bool OneShot,
    WorkloadProbe? Readiness,
    (string Name, WorkloadPortProtocol Protocol)[] Ports,
    WorkloadMount[] Mounts,
    (string Key, ResourceValue<string> Source, string Value)[] Settings)
{
    internal bool Matches(InProcessWorkloadPlan other)
        => string.Equals(Project, other.Project, StringComparison.Ordinal)
            && string.Equals(Tier, other.Tier, StringComparison.Ordinal)
            && OneShot == other.OneShot
            && Readiness == other.Readiness
            && Ports.SequenceEqual(other.Ports)
            && Mounts.SequenceEqual(other.Mounts)
            && Settings.SequenceEqual(other.Settings);
}
