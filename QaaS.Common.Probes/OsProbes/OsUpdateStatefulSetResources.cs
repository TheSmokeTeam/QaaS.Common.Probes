using Microsoft.Extensions.Configuration;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Extensions;
using QaaS.Common.Probes.Infrastructure.ProbeGlobalDict;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Updates container resource requests and limits in a Kubernetes or OpenShift stateful set.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Resource tuning" />
public class OsUpdateStatefulSetResources
    : BaseOsUpdateStatefulSetWithGlobalDict<OsUpdateResourcesProbeConfig>
{
    protected override IEnumerable<ProbeGlobalDictReadRequest> GetAdditionalGlobalDictionaryReadRequests(
        IConfiguration localConfiguration)
        => ReadRecovery(localConfiguration, "Resources", WorkloadKind, RecoveryTarget.NamedContainer);

    protected override V1StatefulSet UpdateReplicaSet(V1StatefulSet replicaSet)
    {
        replicaSet.Spec.Template =
            replicaSet.Spec.Template.UpdateReplicaSetResources(Configuration.ContainerName!,
                Configuration.ReplicaSetName!, Configuration.DesiredResources);

        return ReplaceWorkload(replicaSet);
    }

    protected override object? BuildRecoveryConfigurationPatch(V1StatefulSet replicaSet)
        => replicaSet.Spec.Template.CaptureResources(Configuration.ContainerName);

    protected override IReadOnlyList<string> GetRecoveryAliasPath()
        => RecoveryPath("Resources", WorkloadKind, Configuration.ReplicaSetName!,
            Configuration.ContainerName!);
}
