using Microsoft.Extensions.Configuration;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Extensions;
using QaaS.Common.Probes.Infrastructure.ProbeGlobalDict;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Updates CPU and memory requests or limits on ContainerName in the named Deployment.
/// Set ReplicaSetName to the Deployment name. By default the probe waits for the workload rollout.
/// Set WaitForPodEndpointHealth to true to also require every desired replica to be Ready and pass its
/// declared HTTP(S) (status 200) or TCP readiness and liveness checks in one round. The default is false.
/// Runner needs workload get/update access. Endpoint checks also require pod list access, network access to
/// pod IPs and ReplicaSet list access. TimeoutWaitForDesiredStateSeconds covers both stages. Recovery is saved after success.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Resource tuning" />
public class OsUpdateDeploymentResources
    : BaseOsUpdateDeploymentWithGlobalDict<OsUpdateResourcesProbeConfig>
{
    protected override IEnumerable<ProbeGlobalDictReadRequest> GetAdditionalGlobalDictionaryReadRequests(
        IConfiguration localConfiguration)
        => ReadRecovery(localConfiguration, "Resources", WorkloadKind, RecoveryTarget.NamedContainer);

    protected override V1Deployment UpdateReplicaSet(V1Deployment replicaSet)
    {
        replicaSet.Spec.Template =
            replicaSet.Spec.Template.UpdateReplicaSetResources(Configuration.ContainerName!,
                Configuration.ReplicaSetName!, Configuration.DesiredResources);

        return ReplaceWorkload(replicaSet);
    }

    protected override object? BuildRecoveryConfigurationPatch(V1Deployment replicaSet)
        => replicaSet.Spec.Template.CaptureResources(Configuration.ContainerName);

    protected override IReadOnlyList<string> GetRecoveryAliasPath()
        => RecoveryPath("Resources", WorkloadKind, Configuration.ReplicaSetName!,
            Configuration.ContainerName!);
}
