using System.Diagnostics;
using System.Net;
using k8s;
using k8s.Autorest;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Waits for HTTP, HTTPS or TCP endpoints on named or label-selected pods using the shared OpenShift login.
/// Set ApplicationLabels (for example [app=orders]) to list pods matching any selector. Omit PodName from
/// entries to apply each endpoint to every match. Omit Probes as well to read each container's readiness
/// and liveness checks from the pod spec. Discovery requires exactly HTTP 200 or a successful TCP connect.
/// Named container ports and HTTP headers are supported. Exec, gRPC and custom network hosts cannot
/// verify HTTP/TCP health on the pod IP. At least one matching pod and one check per pod are required.
/// Configure one Http or Tcp record per endpoint. HTTP accepts any 2xx response by default. TCP passes
/// when the connection opens. SameRound requires every endpoint to pass in one concurrent round.
/// Independent stops each endpoint on its first success. A missed deadline fails the session action.
/// Runner needs permission to get named pods or list pods by label, and network access to their IPs and ports.
/// Choose one branch from the YAML scaffold for each entry, for example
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
        using var http = PodEndpointChecks.CreateClient();
        using var stop = new CancellationTokenSource();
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
        Task.WhenAll(groups.Select(group => WaitAsync(group, api, http, stop)))
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>Poll a group concurrently until it passes one round, or cancel the other groups on failure.</summary>
    private async Task WaitAsync(
        PodEndpointConfig[] group,
        Kubernetes api,
        HttpClient http,
        CancellationTokenSource stop
    )
    {
        var timeout = TimeSpan.FromSeconds(group.Min(p => p.TimeoutSeconds));
        var started = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var timer = PodEndpointChecks.ScheduleTimeoutAsync(deadline, timeout);
        var interval = group.Max(p => p.PollIntervalMs);
        var byPod = group.GroupBy(p => p.PodName!).ToArray();
        var ns = Configuration.Openshift!.Namespace!;
        string last = "awaiting initial checks";
        try
        {
            while (started.Elapsed < timeout)
            {
                var observations = (
                    await Task.WhenAll(byPod.Select(CheckPodAsync)).ConfigureAwait(false)
                )
                    .SelectMany(results => results)
                    .ToArray();
                last = string.Join(", ", observations.Where(r => !r.Passed).Select(r => r.Detail));
                if (observations.All(r => r.Passed) && started.Elapsed < timeout)
                    return;
                await Task.Delay(interval, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
            when (!stop.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            // Expiry during a pod read, endpoint request or delay is the same action failure.
        }
        finally
        {
            deadline.Cancel();
            await timer.ConfigureAwait(false);
        }
        stop.Token.ThrowIfCancellationRequested();
        stop.Cancel();
        throw new TimeoutException(
            $"Pod endpoints in {ns} exceeded {timeout.TotalSeconds}s: "
                + $"{string.Join(", ", group.Select(PodEndpointChecks.Describe))}. Last observation: {last}."
        );

        // Read the pod IP once per round and share that snapshot across its endpoints.
        async Task<(bool Passed, string Detail)[]> CheckPodAsync(
            IGrouping<string, PodEndpointConfig> entries
        )
        {
            try
            {
                var pod = await api
                    .CoreV1.ReadNamespacedPodAsync(
                        entries.Key,
                        ns,
                        cancellationToken: deadline.Token
                    )
                    .ConfigureAwait(false);
                if (
                    pod.Metadata?.DeletionTimestamp != null
                    || string.IsNullOrEmpty(pod.Status?.PodIP)
                )
                    return [(false, $"{entries.Key}: terminating or awaiting IP")];
                foreach (var entry in entries)
                {
                    if (
                        entry.ContainerName != null
                        && !pod.Spec.Containers.Any(c => c.Name == entry.ContainerName)
                    )
                        throw new InvalidOperationException(
                            $"Pod {ns}/{entries.Key} has no container '{entry.ContainerName}'."
                        );
                }
                var ip = IPAddress.Parse(pod.Status.PodIP);
                return await Task.WhenAll(
                        entries.Select(entry =>
                            PodEndpointChecks.CheckEndpointAsync(entry, ip, http, deadline.Token)
                        )
                    )
                    .ConfigureAwait(false);
            }
            catch (HttpOperationException ex)
                when (ex.Response.StatusCode
                        is HttpStatusCode.NotFound
                            or HttpStatusCode.RequestTimeout
                            or HttpStatusCode.TooManyRequests
                    || (int)ex.Response.StatusCode >= 500
                )
            {
                return [(false, $"{entries.Key}: pod API HTTP {(int)ex.Response.StatusCode}")];
            }
            catch (HttpRequestException)
            {
                return [(false, $"{entries.Key}: pod API connection failed")];
            }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
            {
                return [(false, $"{entries.Key}: pod API request timed out")];
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                stop.Cancel();
                throw;
            }
        }
    }
}
