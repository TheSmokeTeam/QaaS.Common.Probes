namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Changes environment variables on the selected container or all containers and forces a StatefulSet rollout in one update.
/// Even when values already match, every owned pod must be replaced and Ready before the timeout.
/// Set ReplicaSetName to the StatefulSet name.
/// OnDelete requires pod delete access. RollingUpdate partitions that retain old replicas are rejected.
/// Runner needs workload get/update and pod list access. Recovery is saved only after the rollout succeeds.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Environment variables" />
public sealed class OsChangeStatefulSetEnvVarsAndRestart : OsChangeStatefulSetEnvVars
{
    private protected override bool RestartPods => true;
}
