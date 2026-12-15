using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

public abstract class
    BaseOsUpdatePodsProbe<TOsUpdatePodsProbeConfig, TReplicaSet> : BaseOsProbe<TOsUpdatePodsProbeConfig>
    where TOsUpdatePodsProbeConfig : OsUpdatePodsProbeConfig, new()
{
    protected override void RunOsProbe()
        => WorkloadRollout.UpdateAndWait(this, Kubernetes!, ReadReplicaSet, UpdateReplicaSet,
            GetReplicaSetGeneration, GetObservedGeneration, IsReplicaSetAvailable);

    /// <summary>
    /// Checks whether all replicas in the replica set are available
    /// </summary>
    /// <param name="replicaSet"> The replicaset to check </param>
    /// <returns> True if all replicas are available, false otherwise </returns>
    protected abstract bool IsReplicaSetAvailable(TReplicaSet replicaSet);

    protected abstract long? GetReplicaSetGeneration(TReplicaSet replicaSet);

    protected abstract long? GetObservedGeneration(TReplicaSet replicaSet);

    /// <summary>
    /// Gets the replicaset manifest from the k8s cluster
    /// </summary>
    protected abstract TReplicaSet ReadReplicaSet();

    protected abstract TReplicaSet UpdateReplicaSet(TReplicaSet replicaSet);
}
