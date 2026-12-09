using k8s;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

public abstract class
    BaseOsUpdateDeployment<TOsUpdatePodsProbeConfig>
    : BaseOsUpdatePodsProbe<TOsUpdatePodsProbeConfig, V1Deployment>
    where TOsUpdatePodsProbeConfig : OsUpdatePodsProbeConfig, new()
{
    protected override bool IsReplicaSetAvailable(V1Deployment replicaSet)
        => WorkloadRollout.IsAvailable(replicaSet, Context.Logger, Configuration.ReplicaSetName);

    protected override long? GetReplicaSetGeneration(V1Deployment replicaSet) => replicaSet.Metadata?.Generation;

    protected override long? GetObservedGeneration(V1Deployment replicaSet) => replicaSet.Status?.ObservedGeneration;

    protected override V1Deployment ReadReplicaSet()
    {
        return Kubernetes.ReadNamespacedDeployment(Configuration.ReplicaSetName,
            Configuration.Openshift!.Namespace);
    }
}
