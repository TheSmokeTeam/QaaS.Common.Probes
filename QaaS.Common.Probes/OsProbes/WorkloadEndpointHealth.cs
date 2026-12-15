using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Extensions;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>Waits for controller-owned replicas and, when enabled, their readiness and liveness endpoints in one round.</summary>
internal sealed class WorkloadEndpointHealth(Kubernetes api, string ns, ILogger logger)
{
    private sealed record Target(
        string Kind,
        string Name,
        string Uid,
        int? Desired = null,
        long? Generation = null,
        string? Marker = null
    );

    /// <summary>Verify the returned workload, preserving the requested scale count even if the API reports a different one.
    /// Forced restarts also require the new template marker on every pod. Endpoint checks are independently opt-in.</summary>
    internal void AfterUpdate(object workload, OsUpdatePodsProbeConfig config, bool restartPods)
    {
        var (kind, metadata, specReplicas, template) = workload switch
        {
            V1Deployment d => ("Deployment", d.Metadata, d.Spec.Replicas, d.Spec.Template),
            V1StatefulSet s => ("StatefulSet", s.Metadata, s.Spec.Replicas, s.Spec.Template),
            _ => throw new InvalidOperationException($"Unsupported workload type {workload.GetType().Name}."),
        };
        var desired = config is OsScalePodsProbeConfig scale ? scale.DesiredNumberOfPods : specReplicas ?? 1;
        var marker = restartPods
            ? template?.Metadata.MutationId()
                ?? throw new InvalidOperationException($"Missing rollout marker on {kind} {metadata.Name}.")
            : null;
        var target = new Target(kind, metadata.Name, metadata.Uid, desired, metadata.Generation, marker);
        using var http = PodEndpointChecks.CreateClient(discovered: true);
        var restartedNames = new HashSet<string>();
        PodHealthPolling
            .UntilAsync(
                $"{kind} {ns}/{metadata.Name}",
                config.TimeoutWaitForDesiredStateSeconds,
                config.IntervalBetweenDesiredStateChecksMs,
                token => CheckAsync(target, http, restartedNames, token, config.WaitForPodEndpointHealth)
            )
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>Resolve owners before deletion, then require replacement UIDs and healthy replicas within the same deadline.</summary>
    internal void Restart(OsRestartPodsConfig config, Func<CancellationToken, Task>? mutate = null)
    {
        using var http = PodEndpointChecks.CreateClient(discovered: true);
        var targets = new Dictionary<string, Target>();
        var deleted = new HashSet<string>();
        PodHealthPolling
            .UntilAsync(
                $"Restart in {ns}",
                config.TimeoutWaitForDesiredStateSeconds,
                config.IntervalBetweenDesiredStateChecksMs,
                async token =>
                {
                    var results = await PodHealthPolling
                        .AllAsync(
                            targets.Values,
                            (t, ct) => CheckAsync(t, http, deleted, ct, config.WaitForPodEndpointHealth),
                            token
                        )
                        .ConfigureAwait(false);
                    return results.FirstOrDefault(r => r != null);
                },
                async token =>
                {
                    var pods = await PodHealthPolling
                        .SelectPodsAsync(api, ns, config.ApplicationLabels!, token)
                        .ConfigureAwait(false);
                    if (pods.Length == 0)
                        throw new InvalidOperationException(
                            $"No pods in {ns} match the restart selectors."
                        );
                    // Resolve all owners before deleting anything. A StatefulSet can reuse a name immediately.
                    var owners = new Dictionary<string, V1OwnerReference>();
                    foreach (var pod in pods)
                    {
                        var owner =
                            Controller(pod.Metadata)
                            ?? throw new InvalidOperationException(
                                $"Pod {ns}/{pod.Name()} has no controller."
                            );
                        if (owner.Kind == "ReplicaSet")
                        {
                            if (!owners.TryGetValue(owner.Uid, out var deployment))
                            {
                                var rs = await api
                                    .AppsV1.ReadNamespacedReplicaSetAsync(
                                        owner.Name,
                                        ns,
                                        cancellationToken: token
                                    )
                                    .ConfigureAwait(false);
                                deployment = Controller(rs.Metadata);
                                if (
                                    rs.Metadata.Uid != owner.Uid
                                    || deployment?.Kind != "Deployment"
                                )
                                    throw new InvalidOperationException(
                                        $"Pod {ns}/{pod.Name()} has no owning Deployment."
                                    );
                                owners[owner.Uid] = deployment;
                            }
                            owner = deployment;
                        }
                        else if (owner.Kind != "StatefulSet")
                            throw new InvalidOperationException(
                                $"Unsupported restart controller {owner.Kind} for {ns}/{pod.Name()}."
                            );
                        targets.TryAdd(owner.Uid, new Target(owner.Kind, owner.Name, owner.Uid));
                        deleted.Add(pod.Metadata.Uid);
                    }
                    foreach (var target in targets.Values)
                    {
                        var metadata =
                            target.Kind == "Deployment"
                                ? (
                                    await api
                                        .AppsV1.ReadNamespacedDeploymentAsync(
                                            target.Name,
                                            ns,
                                            cancellationToken: token
                                        )
                                        .ConfigureAwait(false)
                                ).Metadata
                                : (
                                    await api
                                        .AppsV1.ReadNamespacedStatefulSetAsync(
                                            target.Name,
                                            ns,
                                            cancellationToken: token
                                        )
                                        .ConfigureAwait(false)
                                ).Metadata;
                        if (metadata.Uid != target.Uid)
                            throw new InvalidOperationException(
                                $"The owner of the selected pods changed before restart: {target.Kind} {ns}/{target.Name}."
                            );
                    }
                    // Never mutate on an empty or unsupported selection, or replay a write on a polling retry.
                    if (mutate != null)
                        await mutate(token).ConfigureAwait(false);
                    foreach (var pod in pods)
                        await DeleteAsync(pod, token).ConfigureAwait(false);
                }
            )
            .GetAwaiter()
            .GetResult();
    }

    // A StatefulSet may reuse the name before the delete request reaches the API.
    private Task DeleteAsync(V1Pod pod, CancellationToken token) =>
        api.CoreV1.DeleteNamespacedPodAsync(pod.Name(), ns,
            body: new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = pod.Metadata.Uid } },
            cancellationToken: token);

    private async Task<string?> CheckAsync(
        Target target,
        HttpClient http,
        HashSet<string> restarted,
        CancellationToken token,
        bool verifyEndpoints
    )
    {
        var name = $"{target.Kind} {ns}/{target.Name}";
        int desired;
        V1ObjectMeta meta;
        V1LabelSelector selector;
        long? observed;
        bool available;
        var onDelete = false;
        if (target.Kind == "Deployment")
        {
            var d = await api
                .AppsV1.ReadNamespacedDeploymentAsync(target.Name, ns, cancellationToken: token)
                .ConfigureAwait(false);
            (meta, desired, selector, observed) = (
                d.Metadata,
                d.Spec.Replicas ?? 1,
                d.Spec.Selector,
                d.Status?.ObservedGeneration
            );
            available =
                d.Status != null
                && WorkloadRollout.IsAvailable(d, logger, target.Name, allowZeroUnavailable: true);
        }
        else
        {
            var s = await api
                .AppsV1.ReadNamespacedStatefulSetAsync(target.Name, ns, cancellationToken: token)
                .ConfigureAwait(false);
            (meta, desired, selector, observed) = (
                s.Metadata,
                s.Spec.Replicas ?? 1,
                s.Spec.Selector,
                s.Status?.ObservedGeneration
            );
            onDelete = target.Marker != null && s.Spec.UpdateStrategy?.Type == "OnDelete";
            available = s.Status != null && WorkloadRollout.IsAvailable(s, logger, target.Name);
        }
        if (meta.Uid != target.Uid)
            throw new InvalidOperationException($"{name} was replaced during the action.");
        if (target.Marker != null && meta.Generation != target.Generation)
            throw new InvalidOperationException($"{name} changed during the restart.");
        if (desired == 0 && target.Desired != 0)
            return $"{name} has no desired replacement replicas";
        if (
            (!available && !onDelete)
            || (target.Desired != null && target.Desired != desired)
            || (meta.Generation is long current && !(observed >= current))
            || (target.Generation is long updated && !(observed >= updated))
        )
            return $"{name} awaiting rollout to {target.Desired ?? desired} replicas";

        var label = FormatSelector(selector);
        var ownerUids = new HashSet<string> { target.Uid };
        if (target.Kind == "Deployment")
        {
            var sets = await api
                .AppsV1.ListNamespacedReplicaSetAsync(
                    ns,
                    labelSelector: label,
                    cancellationToken: token
                )
                .ConfigureAwait(false);
            ownerUids = sets
                .Items.Where(rs => Controller(rs.Metadata)?.Uid == target.Uid)
                .Select(rs => rs.Metadata.Uid)
                .ToHashSet();
        }

        var list = await api
            .CoreV1.ListNamespacedPodAsync(ns, labelSelector: label, cancellationToken: token)
            .ConfigureAwait(false);
        var pods = list
            .Items.Where(p => Controller(p.Metadata) is { } o && ownerUids.Contains(o.Uid))
            .ToArray();
        if (pods.Length != desired)
            return $"{name} has {pods.Length} owned pods, expected {desired}";
        // OnDelete controllers only adopt the new revision when the old pod is explicitly removed.
        // Replace one ordinal at a time and never delete a replacement if admission strips its marker.
        if (onDelete && pods.All(p => p.Metadata.DeletionTimestamp == null &&
            (!restarted.Contains(p.Name()) || IsReady(p))))
        {
            var old = pods.FirstOrDefault(p => p.Metadata.MutationId() != target.Marker);
            if (old != null)
            {
                if (!restarted.Contains(old.Name()))
                {
                    await DeleteAsync(old, token).ConfigureAwait(false);
                    restarted.Add(old.Name());
                }
                return $"{name} waiting for replacement of {old.Name()}";
            }
        }
        if (!available) return $"{name} awaiting rollout";
        foreach (var pod in pods)
            if (
                (target.Marker == null && restarted.Contains(pod.Metadata.Uid))
                || (target.Marker != null && pod.Metadata.MutationId() != target.Marker)
                || pod.Metadata.DeletionTimestamp != null
                || !IsReady(pod)
            )
                return $"{name}: {pod.Name()} is an old, terminating or unready replica";
        if (!verifyEndpoints) return null;
        var checks = await PodHealthPolling
            .AllAsync(pods, (p, ct) => PodHealthPolling.CheckPodAsync(p, http, null, ct), token)
            .ConfigureAwait(false);
        var failure = checks.FirstOrDefault(r => r != null);
        return failure == null ? null : $"{name}: {failure}";
    }

    private static bool IsReady(V1Pod pod) =>
        pod.Status?.Conditions?.Any(c => c.Type == "Ready" && c.Status == "True") == true;

    private static V1OwnerReference? Controller(V1ObjectMeta metadata) =>
        metadata.OwnerReferences?.FirstOrDefault(o => o.Controller == true);

    private static string FormatSelector(V1LabelSelector selector)
    {
        var terms = selector.MatchLabels?.Select(p => $"{p.Key}={p.Value}").ToList() ?? [];
        foreach (var requirement in selector.MatchExpressions ?? [])
            terms.Add(
                requirement.OperatorProperty switch
                {
                    "In" => $"{requirement.Key} in ({string.Join(",", requirement.Values)})",
                    "NotIn" => $"{requirement.Key} notin ({string.Join(",", requirement.Values)})",
                    "Exists" => requirement.Key,
                    "DoesNotExist" => $"!{requirement.Key}",
                    _ => throw new InvalidOperationException(
                        $"Unknown workload selector operator {requirement.OperatorProperty}."
                    ),
                }
            );
        return string.Join(",", terms);
    }
}
