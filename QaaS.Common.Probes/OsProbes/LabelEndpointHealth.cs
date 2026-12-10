using System.Diagnostics;
using k8s;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>Polls label-selected pod endpoints and reconciles independent successes against current pod UIDs.</summary>
internal static class LabelEndpointHealth
{
    internal static async Task WaitAsync(
        Kubernetes api,
        OsPodEndpointHealthConfig config,
        string[] labels,
        HttpClient http
    )
    {
        var ns = config.Openshift!.Namespace!;
        var target = $"Pods in {ns} matching {string.Join(", ", labels)}";
        var independent = config.SuccessMode == EndpointSuccessMode.Independent;
        var started = Stopwatch.StartNew();
        var groups =
            independent && config.Probes is { } templates
                ? templates.Select(p => new Group([p])).ToArray()
                : [new Group(config.Probes)];
        var pending = groups;
        if (groups.Length == 1)
        {
            await WaitForGroup(groups[0], CancellationToken.None).ConfigureAwait(false);
            return;
        }

        // Independent templates may finish against different snapshots. Reconcile their successes
        // against one current membership before returning, without resetting any template's budget.
        await PodHealthPolling
            .UntilAsync(
                target,
                config.Probes!.Max(p => p.TimeoutSeconds),
                config.Probes!.Min(p => p.PollIntervalMs),
                async token =>
                {
                    await PodHealthPolling
                        .AllAsync(
                            pending,
                            async (group, ct) =>
                            {
                                await WaitForGroup(group, ct).ConfigureAwait(false);
                                return true;
                            },
                            token
                        )
                        .ConfigureAwait(false);
                    pending = [];
                    var current = await PodHealthPolling
                        .SelectPodsAsync(api, ns, labels, token)
                        .ConfigureAwait(false);
                    pending = groups
                        .Where(g => current.Any(p => !g.Complete.Contains(p.Metadata.Uid)))
                        .ToArray();
                    if (
                        current.Length == 0
                        || current.Any(p => p.Metadata.DeletionTimestamp != null)
                    )
                        return "awaiting live matching pods";
                    return pending.Length == 0 ? null : "checking newly selected pods";
                }
            )
            .ConfigureAwait(false);

        async Task WaitForGroup(Group group, CancellationToken stop)
        {
            await PodHealthPolling
                .UntilAsync(
                    target,
                    group.Entries?.Min(p => p.TimeoutSeconds)
                        ?? config.TimeoutWaitForDesiredStateSeconds,
                    group.Entries?.Max(p => p.PollIntervalMs)
                        ?? config.IntervalBetweenDesiredStateChecksMs,
                    async token =>
                    {
                        var pods = await PodHealthPolling
                            .SelectPodsAsync(api, ns, labels, token)
                            .ConfigureAwait(false);
                        if (pods.Length == 0)
                            return "no matching pods";
                        var results = await PodHealthPolling
                            .AllAsync(
                                pods,
                                async (pod, ct) =>
                                {
                                    HashSet<int>? passed = null;
                                    if (independent)
                                        passed = group.Passed.GetOrAdd(pod.Metadata.Uid, _ => []);
                                    var failure = await PodHealthPolling
                                        .CheckPodAsync(pod, http, group.Entries, ct, passed)
                                        .ConfigureAwait(false);
                                    return (pod.Metadata.Uid, failure);
                                },
                                token
                            )
                            .ConfigureAwait(false);
                        if (independent)
                            foreach (var (uid, failure) in results)
                                if (failure == null)
                                    group.Complete.Add(uid);
                        return results.FirstOrDefault(r => r.failure != null).failure;
                    },
                    cancellation: stop,
                    elapsedBefore: started.Elapsed
                )
                .ConfigureAwait(false);
        }
    }

    private sealed class Group(PodEndpointConfig[]? entries)
    {
        internal PodEndpointConfig[]? Entries { get; } = entries;
        internal System.Collections.Concurrent.ConcurrentDictionary<
            string,
            HashSet<int>
        > Passed { get; } = new();
        internal HashSet<string> Complete { get; } = [];
    }
}
