using k8s;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Waits for HTTP, HTTPS or TCP endpoints on named or label-selected pods using the shared OpenShift login.
/// Set ApplicationLabels (for example [app=orders]) to list pods matching any selector. Omit PodName from
/// entries to apply each endpoint to every match. Omit Probes as well to read each container's readiness
/// and liveness checks from the pod spec. Discovery requires exactly HTTP 200 or a successful TCP connect.
/// Discovered HTTPS probes skip server certificate verification, as kubelet does. Explicit HTTPS endpoints validate the certificate.
/// Named container ports and HTTP headers are supported. Exec, gRPC and custom network hosts cannot
/// verify HTTP/TCP health on the pod IP. At least one matching pod and one check per pod are required.
/// Configure one Http or Tcp record per endpoint. HTTP accepts any 2xx response by default. TCP passes
/// when the connection opens. SameRound requires every endpoint to pass in one concurrent round.
/// Independent stops each endpoint after its first success. With ApplicationLabels, replacement pods must pass their own checks. A missed deadline fails the session action.
/// Runner needs permission to get named pods or list pods by label, and network access to their IPs and ports.
/// The YAML scaffold shows all options. Choose a targeting mode and one scheme per entry. Omit ExpectedStatusCodes
/// to accept any 2xx, or supply codes from 100 through 599. Example schemes are
/// <c>Scheme: { Http: { Port: 8080, Path: /ready } }</c> or <c>Scheme: { Tcp: { Port: 6379 } }</c>.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Pod health" />
public class OsPodEndpointHealth : BaseOsProbeWithGlobalDict<OsPodEndpointHealthConfig>
{
    /// <summary>Preserve the OS defaults saved by other probes in this session.</summary>
    protected override void SaveResolvedConfigurationDefaults() { }

    /// <summary>Run the configured groups using the authenticated client created by the OpenShift probe base.</summary>
    protected override void RunOsProbe()
    {
        using var api = Kubernetes!;
        using var http = PodEndpointChecks.CreateClient(discovered: Configuration.Probes == null);
        if (Configuration.ApplicationLabels is { } labels)
        {
            LabelEndpointHealth
                .WaitAsync(api, Configuration, labels, http)
                .GetAwaiter()
                .GetResult();
            return;
        }
        var probes = Configuration.Probes!;
        var groups =
            Configuration.SuccessMode == EndpointSuccessMode.Independent
                ? probes.Select(probe => new[] { probe })
                : new[] { probes };
        var ns = Configuration.Openshift!.Namespace!;
        PodHealthPolling
            .AllAsync(groups, WaitForGroup, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

        async Task<bool> WaitForGroup(PodEndpointConfig[] group, CancellationToken token)
        {
            var byPod = group.ToLookup(p => p.PodName!);
            var target =
                $"Pod endpoints in {ns}: {string.Join(", ", group.Select(PodEndpointChecks.Describe))}";
            await PodHealthPolling
                .UntilAsync(
                    target,
                    group.Min(p => p.TimeoutSeconds),
                    group.Max(p => p.PollIntervalMs),
                    async ct =>
                    {
                        var failures = await PodHealthPolling
                            .AllAsync(byPod, CheckNamedPod, ct)
                            .ConfigureAwait(false);
                        return PodHealthPolling.Failures(failures);
                    },
                    cancellation: token
                )
                .ConfigureAwait(false);
            return true;
        }

        Task<string?> CheckNamedPod(
            IGrouping<string, PodEndpointConfig> entries,
            CancellationToken token
        ) =>
            PodHealthPolling.ObserveAsync(
                async () =>
                {
                    var pod = await api
                        .CoreV1.ReadNamespacedPodAsync(entries.Key, ns, cancellationToken: token)
                        .ConfigureAwait(false);
                    return await PodHealthPolling
                        .CheckPodAsync(
                            pod,
                            http,
                            entries.ToArray(),
                            token,
                            requestedName: entries.Key
                        )
                        .ConfigureAwait(false);
                },
                token,
                entries.Key
            );
    }
}
