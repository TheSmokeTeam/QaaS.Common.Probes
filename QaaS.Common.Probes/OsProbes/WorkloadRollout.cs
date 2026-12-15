using System.Diagnostics;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Framework.SDK.Hooks.Probe;

namespace QaaS.Common.Probes.OsProbes;

internal static class WorkloadRollout
{
    /// <summary>Capture recovery once, apply the change once and wait for the returned generation.
    /// Replacement and endpoint checks share one polling deadline before recovery is published.</summary>
    internal static object? UpdateAndWait<TConfig, T>(BaseProbe<TConfig> probe, Kubernetes api, Func<T> read,
        Func<T, T> update, Func<T, long?> generation, Func<T, long?> observedGeneration, Func<T, bool> available,
        Func<T, object?>? captureRecovery = null, bool restartPods = false) where TConfig : OsUpdatePodsProbeConfig, new()
    {
        probe.Context.Logger.LogInformation("Running probe to update {ReplicaSetName} ReplicaSet", probe.Configuration.ReplicaSetName);
        var original = read();
        var recovery = captureRecovery?.Invoke(original);
        var updated = update(original);
        if (restartPods || probe.Configuration.WaitForPodEndpointHealth)
        {
            new WorkloadEndpointHealth(api, probe.Configuration.Openshift!.Namespace!, probe.Context.Logger)
                .AfterUpdate(updated!, probe.Configuration, restartPods);
            return recovery;
        }
        var desiredGeneration = generation(updated);
        probe.Context.Logger.LogInformation("Updated ReplicaSet, waiting for ReplicaSet to reach desired state");

        var interval = probe.Configuration.IntervalBetweenDesiredStateChecksMs;
        var timeout = probe.Configuration.TimeoutWaitForDesiredStateSeconds;
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            Thread.Sleep(interval);
            var current = read();
            var observed = observedGeneration(current);
            if ((desiredGeneration == null || observed == null || observed >= desiredGeneration) && available(current))
                break;
            if (elapsed.ElapsedMilliseconds >= timeout * 1000)
            {
                probe.Context.Logger.LogError("ReplicaSet {ReplicaSetName} has not finished updating before timeout of" +
                                " {SecondsTimeout} seconds was reached", probe.Configuration.ReplicaSetName, timeout);
                throw new TimeoutException(
                    $"ReplicaSet '{probe.Configuration.ReplicaSetName}' did not reach the desired state within {probe.Configuration.TimeoutWaitForDesiredStateSeconds} seconds.");
            }
        }

        probe.Context.Logger.LogInformation("Finished updating ReplicaSet {ReplicaSetName} in " +
                              "{NumberOfMillisecondsItTookToScale} milliseconds successfully",
            probe.Configuration.ReplicaSetName, elapsed.ElapsedMilliseconds);
        return recovery;
    }

    internal static bool IsAvailable(V1Deployment replicaSet, ILogger logger, string? name, bool allowZeroUnavailable = false)
    {
        logger.LogDebug(
            "Checking Deployment {DeploymentName} availability, currently it has " +
            "{NumberOfUnavailablePodsInDeployment} unavailable pods" +
            ", {NumberOfAvailablePodsInDeployment} available pods" +
            " and {NumberOfReplicasInStatus} pods in status",
            name,
            replicaSet.Status.UnavailableReplicas ?? 0,
            replicaSet.Status.AvailableReplicas ?? 0,
            replicaSet.Status.Replicas ?? 0);

        return (replicaSet.Status.UnavailableReplicas == null || (allowZeroUnavailable && replicaSet.Status.UnavailableReplicas == 0)) &&
               (replicaSet.Status.AvailableReplicas ?? 0) == (replicaSet.Status.Replicas ?? 0) &&
               (replicaSet.Spec.Replicas ?? 0) == (replicaSet.Status.Replicas ?? 0) &&
               (replicaSet.Status.UpdatedReplicas ?? 0) == (replicaSet.Spec.Replicas ?? 0) &&
               (replicaSet.Status.ReadyReplicas ?? 0) == (replicaSet.Status.Replicas ?? 0);
    }

    internal static bool IsAvailable(V1StatefulSet replicaSet, ILogger logger, string? name)
    {
        logger.LogDebug(
            "Checking StatefulSet {StatefulSetName} availability, currently it has " +
            "{NumberOfReadyPodsInStatefulSet} ready pods" +
            " and {NumberOfReplicasInStatus} pods in status",
            name,
            replicaSet.Status.ReadyReplicas ?? 0,
            replicaSet.Status.Replicas);

        return (replicaSet.Status.ReadyReplicas ?? 0) == replicaSet.Status.Replicas &&
               (replicaSet.Spec.Replicas ?? 0) == replicaSet.Status.Replicas &&
               (replicaSet.Status.UpdatedReplicas ?? 0) == (replicaSet.Spec.Replicas ?? 0);
    }
}
