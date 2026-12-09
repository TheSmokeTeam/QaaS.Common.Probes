using System.Diagnostics;
using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>
/// Calls the selected HTTP probes of a named pod until all selected checks pass in one attempt.
/// </summary>
/// <qaas-docs group="Cluster orchestration" subgroup="Pod health" />
public class KubernetesPodHttpHealth : BaseOsProbeWithGlobalDict<KubernetesPodHttpHealthConfig>
{
    protected override void SaveResolvedConfigurationDefaults()
    {
        // A read-only health check may consume OS defaults without replacing a mutation probe's saved settings.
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
        WaitForHealthyPodAsync(api, http).GetAwaiter().GetResult();
    }

    private async Task WaitForHealthyPodAsync(Kubernetes api, HttpClient http)
    {
        var started = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(Configuration.TimeoutSeconds);
        using var deadline = new CancellationTokenSource(limit);
        var token = deadline.Token;
        var last = "awaiting the first pod read";
        var ns = Configuration.Openshift!.Namespace!;
        try
        {
            while (started.Elapsed < limit)
            {
                try
                {
                    var pod = await api
                        .CoreV1.ReadNamespacedPodAsync(
                            Configuration.PodName,
                            ns,
                            cancellationToken: token
                        )
                        .ConfigureAwait(false);
                    if (
                        pod.Metadata?.DeletionTimestamp != null
                        || string.IsNullOrEmpty(pod.Status?.PodIP)
                    )
                        last = "pod is terminating or has no IP";
                    else
                    {
                        var container = SelectContainer(pod.Spec.Containers);
                        var results = new List<(string Name, bool Passed, string Outcome)>();
                        if (Configuration.Check is PodHttpCheck.Liveness or PodHttpCheck.Both)
                            results.Add(
                                await CheckAsync(
                                        http,
                                        pod.Status.PodIP,
                                        container,
                                        container.LivenessProbe,
                                        "liveness",
                                        token
                                    )
                                    .ConfigureAwait(false)
                            );
                        if (Configuration.Check is PodHttpCheck.Readiness or PodHttpCheck.Both)
                            results.Add(
                                await CheckAsync(
                                        http,
                                        pod.Status.PodIP,
                                        container,
                                        container.ReadinessProbe,
                                        "readiness",
                                        token
                                    )
                                    .ConfigureAwait(false)
                            );

                        last = string.Join(", ", results.Select(r => $"{r.Name}={r.Outcome}"));
                        if (
                            results.Count > 0
                            && results.All(r => r.Passed)
                            && started.Elapsed < limit
                        )
                            return;
                    }
                }
                catch (HttpOperationException ex)
                    when (ex.Response.StatusCode
                            is HttpStatusCode.NotFound
                                or HttpStatusCode.RequestTimeout
                                or HttpStatusCode.TooManyRequests
                        || (int)ex.Response.StatusCode >= 500
                    )
                {
                    last = $"pod API HTTP {(int)ex.Response.StatusCode}";
                }
                catch (HttpRequestException)
                {
                    last = "pod API connection failed";
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    last = "pod API request timed out";
                }
                await Task.Delay(Configuration.PollIntervalMs, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // The deadline can expire during a pod read, an HTTP check, or the interval.
        }

        throw new TimeoutException(
            $"Pod {ns}/{Configuration.PodName} (container {Configuration.ContainerName ?? "(auto)"}, "
                + $"check {Configuration.Check}) did not pass within {Configuration.TimeoutSeconds}s. Last observation: {last}."
        );
    }

    private V1Container SelectContainer(IList<V1Container> containers)
    {
        if (Configuration.ContainerName == null)
            return containers.Count == 1
                ? containers[0]
                : throw new InvalidOperationException(
                    "Specify ContainerName for a pod with multiple containers."
                );
        return containers.FirstOrDefault(c => c.Name == Configuration.ContainerName)
            ?? throw new InvalidOperationException(
                $"Container '{Configuration.ContainerName}' was not found."
            );
    }

    private static async Task<(string Name, bool Passed, string Outcome)> CheckAsync(
        HttpClient http,
        string podIp,
        V1Container container,
        V1Probe? probe,
        string name,
        CancellationToken deadline
    )
    {
        var action =
            probe?.HttpGet
            ?? throw new InvalidOperationException(
                $"Container '{container.Name}' requires an HTTP {name} probe."
            );
        var ip = IPAddress.Parse(podIp);
        if (
            !string.IsNullOrEmpty(action.Host)
            && (!IPAddress.TryParse(action.Host, out var hostIp) || !ip.Equals(hostIp))
        )
            throw new InvalidOperationException(
                $"The {name} probe specifies a host other than the pod IP."
            );
        var portText = action.Port.ToString();
        if (!int.TryParse(portText, out var port))
            port =
                container.Ports?.FirstOrDefault(p => p.Name == portText)?.ContainerPort
                ?? throw new InvalidOperationException(
                    $"Unknown port '{portText}' on container '{container.Name}'."
                );
        var scheme = action.Scheme?.ToLowerInvariant() ?? "http";
        if (scheme is not ("http" or "https"))
            throw new InvalidOperationException($"Unsupported scheme for the {name} probe.");
        var authority = new UriBuilder(scheme, ip.ToString(), port).Uri.GetLeftPart(
            UriPartial.Authority
        );
        var path = action.Path ?? "/";
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            authority + (path.StartsWith('/') ? path : "/" + path)
        );
        foreach (var header in action.HttpHeaders ?? [])
        {
            if (
                header.Value.IndexOfAny(['\r', '\n', '\0']) >= 0
                || header.Name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                || (
                    header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    && header.Value != "0"
                )
            )
                throw new InvalidOperationException(
                    $"Invalid HTTP header on the {name} GET probe."
                );
            if (request.Headers.TryAddWithoutValidation(header.Name, header.Value))
                continue;
            request.Content ??= new ByteArrayContent([]);
            if (!request.Content.Headers.TryAddWithoutValidation(header.Name, header.Value))
                throw new InvalidOperationException(
                    $"Invalid HTTP header on the {name} GET probe."
                );
        }

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        attempt.CancelAfter(TimeSpan.FromSeconds(Math.Min(probe!.TimeoutSeconds ?? 1, 4294967)));
        try
        {
            using var response = await http.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    attempt.Token
                )
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            return (name, status is >= 200 and < 400, status.ToString());
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            return (
                name,
                false,
                deadline.IsCancellationRequested ? "deadline elapsed" : "request timed out"
            );
        }
        catch (HttpRequestException ex)
        {
            return (name, false, ex.HttpRequestError.ToString());
        }
    }
}
