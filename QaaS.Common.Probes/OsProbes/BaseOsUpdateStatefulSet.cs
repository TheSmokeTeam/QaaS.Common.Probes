using k8s;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

public abstract class
    BaseOsUpdateStatefulSet<TOsUpdatePodsProbeConfig>
    : BaseOsUpdatePodsProbe<TOsUpdatePodsProbeConfig, V1StatefulSet>
    where TOsUpdatePodsProbeConfig : OsUpdatePodsProbeConfig, new()
{
    protected override bool IsReplicaSetAvailable(V1StatefulSet replicaSet)
        => WorkloadRollout.IsAvailable(replicaSet, Context.Logger, Configuration.ReplicaSetName);

    protected override long? GetReplicaSetGeneration(V1StatefulSet replicaSet) => replicaSet.Metadata?.Generation;

    protected override long? GetObservedGeneration(V1StatefulSet replicaSet) => replicaSet.Status?.ObservedGeneration;

    protected override V1StatefulSet ReadReplicaSet()
    {
        return Kubernetes.ReadNamespacedStatefulSet(Configuration.ReplicaSetName,
            Configuration.Openshift!.Namespace);
    }
}
