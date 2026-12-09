using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using k8s;
using k8s.Autorest;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>Waits for configured HTTP, HTTPS or TCP endpoints on OpenShift pods to become healthy.</summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Pod health" />
public class OsPodEndpointHealth : BaseOsProbeWithGlobalDict<OsPodEndpointHealthConfig>
{
    protected override void SaveResolvedConfigurationDefaults()
    {
        // A diagnostic check must preserve the OS defaults saved by mutation probes.
    }

    protected override void RunOsProbe()
    {
        using var api = Kubernetes!;
        using var http = new HttpClient(
            new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
            }
        )
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        using var stop = new CancellationTokenSource();
        var probes = Configuration.Probes!;
        var groups =
            Configuration.SuccessMode == EndpointSuccessMode.Independent
                ? probes.Select(probe => new[] { probe })
                : new[] { probes };
        Task.WhenAll(groups.Select(group => WaitAsync(group, api, http, stop)))
            .GetAwaiter()
            .GetResult();
    }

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
        deadline.CancelAfter(timeout);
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
        stop.Token.ThrowIfCancellationRequested();
        stop.Cancel();
        throw new TimeoutException(
            $"Pod endpoints in {ns} exceeded {timeout.TotalSeconds}s: "
                + $"{string.Join(", ", group.Select(Describe))}. Last observation: {last}."
        );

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
                        entries.Select(entry => CheckEndpointAsync(entry, ip, http, deadline.Token))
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

    private static async Task<(bool Passed, string Detail)> CheckEndpointAsync(
        PodEndpointConfig entry,
        IPAddress ip,
        HttpClient http,
        CancellationToken token
    )
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        attempt.CancelAfter(TimeSpan.FromSeconds(entry.RequestTimeoutSeconds));
        var target = Describe(entry);
        try
        {
            if (entry.Scheme.Equals("tcp", StringComparison.OrdinalIgnoreCase))
            {
                using var socket = new TcpClient(ip.AddressFamily);
                await socket.ConnectAsync(ip, entry.Port, attempt.Token).ConfigureAwait(false);
                return (true, target);
            }

            var authority = new UriBuilder(entry.Scheme, ip.ToString(), entry.Port).Uri.GetLeftPart(
                UriPartial.Authority
            );
            using var response = await http.GetAsync(
                    authority + (entry.Path ?? "/"),
                    HttpCompletionOption.ResponseHeadersRead,
                    attempt.Token
                )
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            return (
                entry.ExpectedStatusCodes?.Contains(status) ?? response.IsSuccessStatusCode,
                $"{target}: HTTP {status}"
            );
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            return (false, $"{target}: request timed out");
        }
        catch (HttpRequestException ex)
        {
            return (false, $"{target}: {ex.HttpRequestError}");
        }
        catch (SocketException ex)
        {
            return (false, $"{target}: {ex.SocketErrorCode}");
        }
    }

    private static string Describe(PodEndpointConfig entry) =>
        $"{entry.PodName}{(entry.ContainerName == null ? "" : "/" + entry.ContainerName)} "
        + $"{entry.Scheme}:{entry.Port}{entry.Path?.Split('?')[0]}";
}
