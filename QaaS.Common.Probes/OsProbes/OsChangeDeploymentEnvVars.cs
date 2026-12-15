using Microsoft.Extensions.Configuration;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Extensions;
using QaaS.Common.Probes.Infrastructure.ProbeGlobalDict;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Adds, updates or removes environment variables in the named Deployment. Omit ContainerName to edit all containers.
/// Set ReplicaSetName to the Deployment name. By default the probe waits for the workload rollout.
/// Set WaitForPodEndpointHealth to true to also require every desired replica to be Ready and pass its
/// declared HTTP(S) (status 200) or TCP readiness and liveness checks in one round. The default is false.
/// Runner needs workload get/update access. Endpoint checks also require pod list access, network access to
/// pod IPs and ReplicaSet list access. TimeoutWaitForDesiredStateSeconds covers both stages. Recovery is saved after success.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Environment variables" />
public class OsChangeDeploymentEnvVars :
    BaseOsUpdateDeploymentWithGlobalDict<OsChangeEnvVarsConfig>
{
    protected override IEnumerable<ProbeGlobalDictReadRequest> GetAdditionalGlobalDictionaryReadRequests(
        IConfiguration localConfiguration)
        => ReadRecovery(localConfiguration, "EnvVars", WorkloadKind, RecoveryTarget.OptionalContainer);

    protected override V1Deployment UpdateReplicaSet(V1Deployment replicaSet)
    {
        replicaSet.Spec.Template.UpdateEnvironment(Configuration);
        return ReplaceWorkload(replicaSet);
    }

    protected override object? BuildRecoveryConfigurationPatch(V1Deployment replicaSet)
        => ReplicaSetUpdateExtensions.CaptureEnvironment(replicaSet.Spec.Template.Spec.Containers, Configuration.ContainerName);

    protected override IReadOnlyList<string> GetRecoveryAliasPath()
        => RecoveryPath("EnvVars", WorkloadKind, Configuration.ReplicaSetName!,
            Configuration.ContainerName ?? "__all__");
}
