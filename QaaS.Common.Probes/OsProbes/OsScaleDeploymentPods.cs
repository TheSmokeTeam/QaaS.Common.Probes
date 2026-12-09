using Microsoft.Extensions.Configuration;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Infrastructure.ProbeGlobalDict;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Probe that scales openshift deployments
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Scaling" />
public class OsScaleDeploymentPods : BaseOsUpdateDeploymentWithGlobalDict<OsScalePodsProbeConfig>
{
    protected override IEnumerable<ProbeGlobalDictReadRequest> GetAdditionalGlobalDictionaryReadRequests(
        IConfiguration localConfiguration)
        => ReadRecovery(localConfiguration, "Scale", WorkloadKind);

    protected override V1Deployment UpdateReplicaSet(V1Deployment replicaSet)
    {
        replicaSet.Spec.Replicas = Configuration.DesiredNumberOfPods;
        return ReplaceWorkload(replicaSet);
    }

    protected override object BuildRecoveryConfigurationPatch(V1Deployment replicaSet)
        => new { DesiredNumberOfPods = (int)(replicaSet.Spec.Replicas ?? 0) };

    protected override IReadOnlyList<string> GetRecoveryAliasPath()
        => RecoveryPath("Scale", WorkloadKind, Configuration.ReplicaSetName!);
}
