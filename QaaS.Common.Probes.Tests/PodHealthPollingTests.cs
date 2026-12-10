using System.Net;
using k8s.Models;
using NUnit.Framework;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.OsProbes;

namespace QaaS.Common.Probes.Tests;

[TestFixture]
public class PodHealthPollingTests
{
    private static readonly PodEndpointConfig Endpoint = new()
    {
        Scheme = new() { Http = new() { Port = 8080 } },
    };

    private static V1Pod Pod() =>
        new()
        {
            Metadata = new() { Name = "worker" },
            Status = new() { PodIP = "127.0.0.1" },
            Spec = new() { Containers = [new() { Name = "app" }] },
        };

    [TestCase("terminated")]
    [TestCase("pending")]
    [TestCase("missing address")]
    [TestCase("invalid address")]
    public async Task PodWithoutLiveAddressRemainsPending(string reason)
    {
        var pod = Pod();
        switch (reason)
        {
            case "terminated":
                pod.Metadata.DeletionTimestamp = DateTime.UtcNow;
                break;
            case "pending":
                pod.Status = null;
                break;
            case "missing address":
                pod.Status.PodIP = null;
                break;
            default:
                pod.Status.PodIP = "pending";
                break;
        }
        using var http = new HttpClient();
        Assert.That(
            await PodHealthPolling.CheckPodAsync(pod, http, [Endpoint], default),
            Does.Contain("worker")
        );
        if (reason == "invalid address")
            Assert.ThrowsAsync<FormatException>(() =>
                PodHealthPolling.CheckPodAsync(
                    pod,
                    http,
                    [Endpoint],
                    default,
                    requestedName: "worker"
                )
            );
    }

    [Test]
    public void MissingContainerFailsBeforeCheckingEndpoints()
    {
        using var http = new HttpClient();
        Assert.That(
            async () =>
                await PodHealthPolling.CheckPodAsync(
                    Pod(),
                    http,
                    [Endpoint, Endpoint with { ContainerName = "missing" }],
                    default
                ),
            Throws.InvalidOperationException.With.Message.Contains("missing")
        );
    }

    [TestCase("exec", "only HTTP and TCP")]
    [TestCase("http host", "explicit probe host")]
    [TestCase("tcp host", "explicit probe host")]
    [TestCase("bad path", "HTTP probe path")]
    [TestCase("missing port", "unknown probe port")]
    [TestCase("unlisted port", "unknown probe port")]
    public void DiscoveryRejectsChecksThatCannotExerciseThePod(string scenario, string error)
    {
        var pod = Pod();
        var c = pod.Spec.Containers.Single();
        c.ReadinessProbe = scenario switch
        {
            "exec" => new() { Exec = new() { Command = ["true"] } },
            "tcp host" => new()
            {
                TcpSocket = new() { Port = 80, Host = "elsewhere" },
            },
            "http host" => new()
            {
                HttpGet = new() { Port = 80, Host = "elsewhere" },
            },
            "bad path" => new()
            {
                HttpGet = new() { Port = 80, Path = "//elsewhere" },
            },
            _ => new() { TcpSocket = new() { Port = "missing" } },
        };
        if (scenario == "unlisted port")
            c.Ports = [new() { Name = "other", ContainerPort = 80 }];
        using var http = new HttpClient();
        Assert.That(
            async () => await PodHealthPolling.CheckPodAsync(pod, http, null, default),
            Throws.InvalidOperationException.With.Message.Contains(error)
        );
    }

    [Test]
    public async Task DiscoveryChecksRestartableInitContainersAndRemembersSuccessfulChecks()
    {
        using var server = new TestHttpServer();
        var uri = new Uri(server.BaseAddress);
        server.EnqueueJsonResponse("GET", "/", "ok");
        var pod = Pod();
        pod.Spec.InitContainers =
        [
            new()
            {
                Name = "once",
                ReadinessProbe = new() { Exec = new() },
            },
            new()
            {
                Name = "sidecar",
                RestartPolicy = "Always",
                LivenessProbe = new()
                {
                    TimeoutSeconds = 5,
                    HttpGet = new() { Port = uri.Port, Path = "" },
                },
            },
        ];
        var passed = new HashSet<int>();
        using var http = PodEndpointChecks.CreateClient();
        Assert.That(
            await PodHealthPolling.CheckPodAsync(pod, http, null, default, passed),
            Is.Null
        );
        Assert.That(passed, Is.EquivalentTo(new[] { 0 }));
        Assert.That(
            await PodHealthPolling.CheckPodAsync(pod, http, null, default, passed),
            Is.Null
        );
    }

    [TestCase("X-Test", "x\ny")]
    [TestCase("Content-Length", "0")]
    [TestCase("Transfer-Encoding", "chunked")]
    [TestCase("not a header", "bad")]
    public void RejectsUnsupportedHeaders(string key, string value)
    {
        using var http = new HttpClient();
        Assert.That(
            async () =>
                await PodEndpointChecks.CheckEndpointAsync(
                    Endpoint,
                    IPAddress.Loopback,
                    http,
                    default,
                    [new() { Name = key, Value = value }]
                ),
            Throws.InvalidOperationException.With.Message.Contains("header")
        );
    }

    [Test]
    public async Task RetriesTransportFailuresButPropagatesParentCancellation()
    {
        Assert.That(
            await PodHealthPolling.ObserveAsync(() => throw new HttpRequestException(), default),
            Does.Contain("connection failed")
        );
        Assert.That(
            await PodHealthPolling.ObserveAsync(() => throw new TaskCanceledException(), default),
            Does.Contain("timed out")
        );
        var canceled = new CancellationToken(true);
        Assert.CatchAsync<OperationCanceledException>(() =>
            PodHealthPolling.ObserveAsync(
                () => throw new OperationCanceledException(canceled),
                canceled
            )
        );
        Assert.CatchAsync<OperationCanceledException>(() =>
            PodHealthPolling.UntilAsync(
                "pods",
                2,
                1,
                _ => Task.FromResult<string?>(null),
                cancellation: canceled
            )
        );
    }

    [Test]
    public async Task TimerExpiresAcrossMultipleSlices()
    {
        using var source = new CancellationTokenSource();
        var expired = Task.Delay(Timeout.Infinite, source.Token);
        await PodEndpointChecks.ScheduleTimeoutAsync(
            source,
            TimeSpan.FromMilliseconds(40),
            sliceMilliseconds: 5
        );
        Assert.CatchAsync<OperationCanceledException>(() =>
            expired.WaitAsync(TimeSpan.FromSeconds(5))
        );
    }

    [Test]
    public void ExpiredBudgetSkipsPreparationAndChecks()
    {
        Assert.That(
            async () =>
                await PodHealthPolling.UntilAsync(
                    "pods",
                    1,
                    1,
                    _ => throw new AssertionException("Unexpected check"),
                    _ => throw new AssertionException("Unexpected prepare"),
                    elapsedBefore: TimeSpan.FromSeconds(2)
                ),
            Throws.TypeOf<TimeoutException>()
        );
    }

    [Test]
    public void BlankSelectorCannotListTheWholeNamespace()
    {
        using var server = new TestHttpServer();
        using var api = server.CreateKubernetesClient();
        Assert.ThrowsAsync<InvalidOperationException>(() =>
            PodHealthPolling.SelectPodsAsync(api, "testing", [" "], default)
        );
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not-relative")]
    [TestCase("//other")]
    [TestCase("/bad\\path")]
    [TestCase("/with#fragment")]
    [TestCase("/line\nbreak")]
    [TestCase("/health?full=true")]
    public void ValidatesRelativePaths(string? path) =>
        Assert.That(
            PodEndpointValidation.Path(path) == null,
            Is.EqualTo(path is null or "/health?full=true")
        );

    [Test]
    public void ValidatesSelectorAndNamedTargetCombinations()
    {
        foreach (var labels in new[] { Array.Empty<string>(), new[] { " " } })
            Assert.That(
                PodEndpointValidation.Targets(new() { ApplicationLabels = labels }),
                Is.Not.Null
            );
        Assert.That(
            PodEndpointValidation.Targets(
                new() { ApplicationLabels = ["app=x"], Probes = [Endpoint with { PodName = "x" }] }
            ),
            Is.Not.Null
        );
        Assert.That(
            PodEndpointValidation.Targets(
                new() { ApplicationLabels = ["app=x"], Probes = [null!] }
            ),
            Is.Null
        );
        Assert.That(
            PodEndpointValidation.Targets(new() { ApplicationLabels = ["app=x"] }),
            Is.Null
        );
        Assert.That(
            PodEndpointValidation.Targets(
                new() { ApplicationLabels = ["app=x"], Probes = [Endpoint] }
            ),
            Is.Null
        );
        Assert.That(PodEndpointValidation.Targets(new() { Probes = [null!] }), Is.Not.Null);
        Assert.That(PodEndpointValidation.Entries([null!]), Is.Not.Null);
        Assert.That(PodEndpointValidation.StatusCodes([99]), Is.Not.Null);
    }

    [Test]
    public void LateSuccessCannotBeatTheDeadline()
    {
        Assert.That(
            async () =>
                await PodHealthPolling.UntilAsync(
                    "pod",
                    1,
                    1,
                    async _ =>
                    {
                        await Task.Delay(1100);
                        return null;
                    }
                ),
            Throws.TypeOf<TimeoutException>().With.Message.Contains("deadline elapsed during check")
        );
    }

    [TestCase(true, "ConnectionError")]
    [TestCase(false, "ConnectionRefused")]
    public async Task RefusedConnectionIsRetryable(bool httpEndpoint, string error)
    {
        using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)socket.Server.LocalEndPoint!).Port;
        var endpoint = new PodEndpointConfig
        {
            RequestTimeoutSeconds = 10,
            Scheme = httpEndpoint
                ? new() { Http = new() { Port = port } }
                : new() { Tcp = new() { Port = port } },
        };
        using var http = PodEndpointChecks.CreateClient();
        var result = await PodEndpointChecks.CheckEndpointAsync(
            endpoint,
            IPAddress.Loopback,
            http,
            default
        );
        Assert.That(result.Passed, Is.False);
        Assert.That(result.Detail, Does.Contain(error));
    }

    [Test]
    public async Task NamedPodCanWaitBeforeMetadataIsPopulated()
    {
        using var http = new HttpClient();
        Assert.That(
            await PodHealthPolling.CheckPodAsync(
                new(),
                http,
                [Endpoint],
                default,
                requestedName: "worker"
            ),
            Does.Contain("worker")
        );
    }
}
