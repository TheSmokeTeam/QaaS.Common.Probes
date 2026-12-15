namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Changes environment variables on the selected container or all containers and forces a StatefulSet rollout in one update.
/// Even when values already match, every owned pod must be replaced and Ready before the timeout.
/// Set ReplicaSetName to the StatefulSet name.
/// OnDelete requires pod delete access. RollingUpdate partitions that retain old replicas are rejected.
/// Runner needs workload get/update and pod list access. Recovery is saved only after the rollout succeeds.
/// WaitForPodEndpointHealth defaults to false. Set it to true to require every desired replica to pass
/// its declared readiness and liveness checks in one polling round. HTTP(S) requires status 200 and TCP
/// requires a connection to the pod IP. Each pod needs a supported check and Runner must reach its endpoints.
/// TimeoutWaitForDesiredStateSeconds bounds the wait, including endpoint checks. Expiry fails the action.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Environment variables" />
public sealed class OsChangeStatefulSetEnvVarsAndRestart : OsChangeStatefulSetEnvVars
{
    private protected override bool RestartPods => true;
}
