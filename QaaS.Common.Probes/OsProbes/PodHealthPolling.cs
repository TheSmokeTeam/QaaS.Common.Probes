using System.Diagnostics;
using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>Shares endpoint polling deadlines, transient Kubernetes errors and per-pod HTTP/TCP checks across the OpenShift probes.</summary>
internal static class PodHealthPolling
{
    // A round returns null only when every target passes. Preparation (including deletion)
    // shares the deadline but is never replayed on a transient API failure.
    internal static async Task UntilAsync(
        string target,
        int seconds,
        int interval,
        Func<CancellationToken, Task<string?>> check,
        Func<CancellationToken, Task>? prepare = null,
        CancellationToken cancellation = default,
        TimeSpan elapsedBefore = default
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var timeout = TimeSpan.FromSeconds(seconds) - elapsedBefore;
        var elapsed = Stopwatch.StartNew();
        var timer = PodEndpointChecks.ScheduleTimeoutAsync(deadline, timeout);
        var last = "awaiting first observation";
        try
        {
            if (elapsed.Elapsed < timeout && prepare != null)
                await prepare(deadline.Token).ConfigureAwait(false);
            while (elapsed.Elapsed < timeout)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var failure = await ObserveAsync(() => check(deadline.Token), deadline.Token)
                    .ConfigureAwait(false);
                last = failure ?? "deadline elapsed during check";
                if (failure == null)
                {
                    if (elapsed.Elapsed >= timeout)
                        break;
                    deadline.Token.ThrowIfCancellationRequested();
                    return;
                }
                await Task.Delay(interval, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
            when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested) { }
        finally
        {
            deadline.Cancel();
            await timer.ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"{target} did not reach endpoint health within {seconds}s. Last observation: {last}."
        );
    }

    internal static async Task<string?> ObserveAsync(
        Func<Task<string?>> check,
        CancellationToken token,
        string source = "Kubernetes"
    )
    {
        try
        {
            return await check().ConfigureAwait(false);
        }
        catch (HttpOperationException e)
            when (e.Response.StatusCode
                    is HttpStatusCode.NotFound
                        or HttpStatusCode.TooManyRequests
                        or HttpStatusCode.RequestTimeout
                || (int)e.Response.StatusCode >= 500
            )
        {
            return $"{source} returned HTTP {(int)e.Response.StatusCode}";
        }
        catch (HttpRequestException e)
        {
            return $"{source} connection failed ({e.HttpRequestError})";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return $"{source} request timed out";
        }
    }

    internal static string? Failures(IEnumerable<string?> observations)
    {
        var failures = string.Join(", ", observations.Where(s => s != null));
        return failures.Length == 0 ? null : failures;
    }

    /// <summary>Cancel sibling network operations promptly on a permanent validation or API error.</summary>
    internal static async Task<TResult[]> AllAsync<T, TResult>(
        IEnumerable<T> items,
        Func<T, CancellationToken, Task<TResult>> run,
        CancellationToken token
    )
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(token);
        return await Task.WhenAll(
                items.Select(async item =>
                {
                    try
                    {
                        return await run(item, round.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        round.Cancel();
                        throw;
                    }
                })
            )
            .ConfigureAwait(false);
    }

    internal static async Task<V1Pod[]> SelectPodsAsync(
        Kubernetes api,
        string ns,
        string[] labels,
        CancellationToken token
    )
    {
        var pods = new Dictionary<string, V1Pod>(StringComparer.Ordinal);
        foreach (var label in labels.Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(label))
                throw new InvalidOperationException(
                    "ApplicationLabels cannot contain a blank selector."
                );
            var list = await api
                .CoreV1.ListNamespacedPodAsync(ns, labelSelector: label, cancellationToken: token)
                .ConfigureAwait(false);
            foreach (var pod in list.Items)
                pods[pod.Name()] = pod;
        }
        return pods.Values.ToArray();
    }

    // Each entry uses the declaring container's named ports and timeout. Startup probes run only during startup.
    internal static async Task<string?> CheckPodAsync(
        V1Pod pod,
        HttpClient http,
        PodEndpointConfig[]? templates,
        CancellationToken token,
        HashSet<int>? passed = null,
        string? requestedName = null
    )
    {
        var name = requestedName ?? pod.Name();
        var address = pod.Status?.PodIP;
        if (pod.Metadata?.DeletionTimestamp != null || string.IsNullOrEmpty(address))
            return $"{name} terminating or awaiting pod IP";
        if (!IPAddress.TryParse(address, out var ip))
        {
            if (requestedName != null)
                throw new FormatException($"Invalid pod IP address for {name}.");
            return $"{name} terminating or awaiting pod IP";
        }
        var endpoints =
            templates == null
                ? Discover(pod).ToArray()
                : templates
                    .Select(t =>
                        (Entry: t with { PodName = name }, Headers: (IList<V1HTTPHeader>?)null)
                    )
                    .ToArray();
        if (endpoints.Length == 0)
            throw new InvalidOperationException(
                $"{pod.Name()} has no HTTP or TCP readiness or liveness probe."
            );
        foreach (var (entry, _) in endpoints)
            if (
                templates != null
                && entry.ContainerName != null
                && !pod.Spec.Containers.Any(c => c.Name == entry.ContainerName)
            )
                throw new InvalidOperationException(
                    $"Pod {name} has no container '{entry.ContainerName}'."
                );

        var results = await AllAsync(
                Enumerable.Range(0, endpoints.Length),
                async (index, ct) =>
                {
                    var endpoint = endpoints[index];
                    var entry = endpoint.Entry;
                    if (passed?.Contains(index) == true)
                        return (Index: index, Failure: (string?)null);
                    var result = await PodEndpointChecks
                        .CheckEndpointAsync(entry, ip, http, ct, endpoint.Headers)
                        .ConfigureAwait(false);
                    return (Index: index, Failure: result.Passed ? null : result.Detail);
                },
                token
            )
            .ConfigureAwait(false);
        foreach (var result in results.Where(r => r.Failure == null))
            passed?.Add(result.Index);
        return Failures(results.Select(r => r.Failure));
    }

    private static IEnumerable<(PodEndpointConfig Entry, IList<V1HTTPHeader>? Headers)> Discover(
        V1Pod pod
    )
    {
        var containers = pod.Spec.Containers.Concat(
            pod.Spec.InitContainers?.Where(c => c.RestartPolicy == "Always") ?? []
        );
        foreach (var c in containers)
        foreach (var probe in new[] { c.ReadinessProbe, c.LivenessProbe }.OfType<V1Probe>())
        {
            var get = probe.HttpGet;
            var tcp = probe.TcpSocket;
            var target = $"{pod.Name()}/{c.Name}";
            var portValue =
                (get?.Port ?? tcp?.Port)?.Value
                ?? throw new InvalidOperationException(
                    $"{target}: only HTTP and TCP readiness/liveness checks are supported."
                );
            if (!string.IsNullOrEmpty(get?.Host) || !string.IsNullOrEmpty(tcp?.Host))
                throw new InvalidOperationException(
                    $"{target}: an explicit probe host cannot verify the pod IP."
                );
            if (!int.TryParse(portValue, out var port))
                port =
                    c.Ports?.FirstOrDefault(p => p.Name == portValue)?.ContainerPort
                    ?? throw new InvalidOperationException(
                        $"{target}: unknown probe port '{portValue}'."
                    );
            if (
                get != null
                && PodEndpointValidation.Path(get.Path) != null
                && !string.IsNullOrEmpty(get.Path)
            )
                throw new InvalidOperationException($"{target}: unsupported HTTP probe path.");
            yield return (
                new PodEndpointConfig
                {
                    PodName = pod.Name(),
                    ContainerName = c.Name,
                    RequestTimeoutSeconds = probe.TimeoutSeconds ?? 1,
                    Scheme =
                        get == null
                            ? new() { Tcp = new() { Port = port } }
                            : new()
                            {
                                Http = new()
                                {
                                    Port = port,
                                    Path = string.IsNullOrEmpty(get.Path) ? "/" : get.Path,
                                    UseTls = get.Scheme == "HTTPS",
                                    ExpectedStatusCodes = [200],
                                },
                            },
                },
                get?.HttpHeaders
            );
        }
    }
}
