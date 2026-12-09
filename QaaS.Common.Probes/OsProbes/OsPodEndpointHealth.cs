using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using k8s;
using k8s.Autorest;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Waits for configured HTTP, HTTPS or TCP endpoints on OpenShift pods using the shared OpenShift login.
/// Configure one Http or Tcp record per endpoint. HTTP accepts any 2xx response by default. TCP passes
/// when the connection opens. SameRound requires every endpoint to pass in one concurrent round.
/// Independent stops each endpoint on its first success. A missed deadline fails the session action.
/// Runner needs permission to get the pods and network access to their IPs and ports.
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
        var timer = ScheduleTimeoutAsync(deadline, timeout);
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
                + $"{string.Join(", ", group.Select(Describe))}. Last observation: {last}."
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

    /// <summary>Check one endpoint and report a retryable network or status failure without exposing its query string.</summary>
    private static async Task<(bool Passed, string Detail)> CheckEndpointAsync(
        PodEndpointConfig entry,
        IPAddress ip,
        HttpClient http,
        CancellationToken token
    )
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timer = ScheduleTimeoutAsync(
            attempt,
            TimeSpan.FromSeconds(entry.RequestTimeoutSeconds)
        );
        var target = Describe(entry);
        try
        {
            if (entry.Scheme!.Tcp is { } tcp)
            {
                using var socket = new TcpClient(ip.AddressFamily);
                await socket.ConnectAsync(ip, tcp.Port, attempt.Token).ConfigureAwait(false);
                return (true, target);
            }

            var endpoint = entry.Scheme.Http!;
            var authority = new UriBuilder(
                endpoint.UseTls ? Uri.UriSchemeHttps : Uri.UriSchemeHttp,
                ip.ToString(),
                endpoint.Port
            ).Uri.GetLeftPart(UriPartial.Authority);
            using var response = await http.GetAsync(
                    authority + (endpoint.Path ?? "/"),
                    HttpCompletionOption.ResponseHeadersRead,
                    attempt.Token
                )
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            return (
                endpoint.ExpectedStatusCodes?.Contains(status) ?? response.IsSuccessStatusCode,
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
        finally
        {
            attempt.Cancel();
            await timer.ConfigureAwait(false);
        }
    }

    /// <summary>Arm a cancellable deadline, including durations longer than a single .NET timer supports.</summary>
    private static async Task ScheduleTimeoutAsync(CancellationTokenSource source, TimeSpan timeout)
    {
        var start = Stopwatch.GetTimestamp();
        var slice = TimeSpan.FromMilliseconds(int.MaxValue);
        var remaining = timeout;
        while (remaining > slice)
        {
            await Task.Delay(slice, source.Token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (source.IsCancellationRequested)
                return;
            remaining = timeout - Stopwatch.GetElapsedTime(start);
        }
        source.CancelAfter(remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining);
    }

    /// <summary>Identify a check in diagnostics while omitting any query parameters.</summary>
    private static string Describe(PodEndpointConfig entry)
    {
        var target =
            entry.ContainerName == null ? entry.PodName : $"{entry.PodName}/{entry.ContainerName}";
        if (entry.Scheme!.Tcp is { } tcp)
            return $"{target} Tcp:{tcp.Port}";
        var http = entry.Scheme.Http!;
        return $"{target} {(http.UseTls ? "Https" : "Http")}:{http.Port}{http.Path?.Split('?')[0]}";
    }
}
