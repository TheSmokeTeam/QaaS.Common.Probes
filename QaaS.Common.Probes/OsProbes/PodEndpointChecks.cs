using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.OsProbes;

/// <summary>Direct pod HTTP and TCP checks shared by standalone and post-mutation polling.</summary>
internal static class PodEndpointChecks
{
    internal static HttpClient CreateClient(bool discovered = false) =>
        new HttpClient(
            new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                // Kubelet skips certificate verification for HTTPS probes declared on the pod.
                ServerCertificateCustomValidationCallback = discovered
                    ? HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                    : null,
            }
        )
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

    /// <summary>Check one endpoint and report a retryable network or status failure without exposing its query string.</summary>
    internal static async Task<(bool Passed, string Detail)> CheckEndpointAsync(
        PodEndpointConfig entry,
        IPAddress ip,
        HttpClient http,
        CancellationToken token,
        IList<k8s.Models.V1HTTPHeader>? headers = null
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
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                authority + (endpoint.Path ?? "/")
            );
            if (headers != null)
                foreach (var header in headers)
                {
                    if (
                        header.Value.IndexOfAny(['\r', '\n', '\0']) >= 0
                        || header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                        || header.Name.Equals(
                            "Transfer-Encoding",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        throw new InvalidOperationException(
                            $"{target}: unsupported HTTP probe header."
                        );
                    if (request.Headers.TryAddWithoutValidation(header.Name, header.Value))
                        continue;
                    request.Content ??= new ByteArrayContent([]);
                    if (!request.Content.Headers.TryAddWithoutValidation(header.Name, header.Value))
                        throw new InvalidOperationException(
                            $"{target}: unsupported HTTP probe header."
                        );
                }
            using var response = await http.SendAsync(
                    request,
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
    internal static async Task ScheduleTimeoutAsync(
        CancellationTokenSource source,
        TimeSpan timeout,
        int sliceMilliseconds = int.MaxValue
    )
    {
        var start = Stopwatch.GetTimestamp();
        var slice = TimeSpan.FromMilliseconds(sliceMilliseconds);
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
    internal static string Describe(PodEndpointConfig entry)
    {
        var target =
            entry.ContainerName == null ? entry.PodName : $"{entry.PodName}/{entry.ContainerName}";
        if (entry.Scheme!.Tcp is { } tcp)
            return $"{target} Tcp:{tcp.Port}";
        var http = entry.Scheme.Http!;
        return $"{target} {(http.UseTls ? "Https" : "Http")}:{http.Port}{http.Path?.Split('?')[0]}";
    }
}
