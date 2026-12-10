using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using k8s.Autorest;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QaaS.Common.Probes.OsProbes;
using QaaS.Framework.SDK.Hooks;

namespace QaaS.Common.Probes.Tests;

[TestFixture]
public class OsPodEndpointHealthTests
{
    private const string PodPath = "/api/v1/namespaces/testing/pods/api";
    private const string Pod =
        """{"apiVersion":"v1","kind":"Pod","metadata":{"name":"api"},"spec":{"containers":[{"name":"app"},{"name":"sidecar"}]},"status":{"podIP":"127.0.0.1"}}""";

    [Test]
    public void Run_UsesOneLoginForHttpAndTcpWithDistinctPathsAndPorts()
    {
        using var api = new TestHttpServer();
        using var live = new TestHttpServer();
        using var ready = new TestHttpServer();
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        Authenticate(api);
        string? token = null;
        api.EnqueueJsonResponse(
            "GET",
            PodPath,
            Pod,
            assertRequest: r => token = r.Headers["Authorization"]
        );
        live.EnqueueJsonResponse("GET", "/live", "{}", HttpStatusCode.NoContent);
        string? appToken = "unset";
        ready.EnqueueJsonResponse(
            "GET",
            "/ready",
            "{}",
            HttpStatusCode.Redirect,
            r => appToken = r.Headers["Authorization"]
        );
        using var probe = Load(
            api,
            "SameRound",
            Endpoint(live, "/live"),
            new
            {
                PodName = "api",
                ContainerName = "app",
                Scheme = new
                {
                    Http = new
                    {
                        Path = "/ready",
                        Port = Port(ready),
                        ExpectedStatusCodes = new[] { 301, 302 },
                    },
                },
            },
            new
            {
                PodName = "api",
                Scheme = new { Tcp = new { Port = ((IPEndPoint)socket.LocalEndpoint).Port } },
            }
        );
        probe.Run([], []);
        Assert.Multiple(() =>
        {
            Assert.That(token, Is.EqualTo("Bearer fixture-token"));
            Assert.That(appToken, Is.Null);
            Assert.That(socket.Pending(), Is.True);
        });
    }

    [TestCase("SameRound", false)]
    [TestCase("Independent", true)]
    public void AlternatingSuccess_OnlyPassesInIndependentMode(string mode, bool shouldPass)
    {
        using var api = new TestHttpServer();
        using var first = new TestHttpServer();
        using var second = new TestHttpServer();
        Authenticate(api);
        for (var i = 0; i < 100; i++)
        {
            api.EnqueueJsonResponse("GET", PodPath, Pod);
            first.EnqueueJsonResponse(
                "GET",
                "/live",
                "{}",
                i == 0 ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable
            );
            second.EnqueueJsonResponse(
                "GET",
                "/ready",
                "{}",
                i == 0 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Accepted
            );
        }
        var timeout = shouldPass ? 15 : 2;
        using var probe = Load(
            api,
            mode,
            Endpoint(first, "/live", timeout),
            Endpoint(second, "/ready", timeout)
        );
        if (shouldPass)
            probe.Run([], []);
        else
            Assert.That(
                () => probe.Run([], []),
                Throws.TypeOf<TimeoutException>().With.Message.Contains("503")
            );
    }

    [Test]
    public void Run_ExplicitCodesOverrideDefaultAndRetryUntilMatched()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, "{}", HttpStatusCode.NotFound);
        api.EnqueueJsonResponse("GET", PodPath, Pod);
        api.EnqueueJsonResponse("GET", PodPath, Pod);
        bool matched = false;
        app.EnqueueJsonResponse("GET", "/health", "{}", HttpStatusCode.OK);
        app.EnqueueJsonResponse(
            "GET",
            "/health",
            "{}",
            HttpStatusCode.Accepted,
            _ => matched = true
        );
        using var probe = Load(
            api,
            "Independent",
            new
            {
                PodName = "api",
                Scheme = new
                {
                    Http = new
                    {
                        Path = "/health",
                        Port = Port(app),
                        ExpectedStatusCodes = new[] { 202 },
                    },
                },
                PollIntervalMs = 10,
            }
        );
        probe.Run([], []);
        Assert.That(matched, Is.True);
    }

    [Test]
    public void Run_ForbiddenPodReadFailsTheAction()
    {
        using var api = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, "{}", HttpStatusCode.Forbidden);
        using var probe = Load(
            api,
            "Independent",
            new { PodName = "api", Scheme = new { Http = new { Port = 80 } } }
        );
        Assert.That(() => probe.Run([], []), Throws.TypeOf<HttpOperationException>());
    }

    [Test]
    public void Run_DeadlineCancelsHangingEndpoint()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, Pod);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Enqueue(_ => release.Task);
        using var probe = Load(
            api,
            "SameRound",
            new
            {
                PodName = "api",
                Scheme = new { Http = new { Port = Port(app) } },
                TimeoutSeconds = 2,
                RequestTimeoutSeconds = int.MaxValue,
                PollIntervalMs = 60000,
            }
        );
        try
        {
            Assert.That(() => probe.Run([], []), Throws.TypeOf<TimeoutException>().With.Message.Contains("request timed out"));
        }
        finally
        {
            release.SetResult();
        }
    }

    [Test]
    public void Run_RefusedTcpConnectionTimesOut()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        // Reserve the port without listening so the connection is refused.
        socket.Server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)socket.Server.LocalEndPoint!).Port;
        using var api = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, Pod);
        using var probe = Load(
            api,
            "Independent",
            new
            {
                PodName = "api",
                Scheme = new { Tcp = new { Port = port } },
                PollIntervalMs = 10000,
                TimeoutSeconds = 2,
            }
        );
        Assert.That(
            () => probe.Run([], []),
            Throws.TypeOf<TimeoutException>().With.Message.Contains("Tcp")
        );
    }

    [TestCase("""[]""")]
    [TestCase("""[null]""")]
    [TestCase("""[{"PodName":"api","Scheme":{"Http":{"Port":80}},"TimeoutSeconds":0}]""")]
    [TestCase("""[{"PodName":"api"}]""")]
    [TestCase("""[{"PodName":"api","Scheme":{"Http":{"Port":80},"Tcp":{"Port":81}}}]""")]
    [TestCase("""[{"PodName":"api","Scheme":{"Http":{"Port":0}}}]""")]
    [TestCase("""[{"PodName":"api","Scheme":{"Tcp":{"Port":70000}}}]""")]
    [TestCase("""[{"PodName":"api","Scheme":{"Http":{"Port":80,"ExpectedStatusCodes":[600]}}}]""")]
    [TestCase("""[{"PodName":"api","Scheme":{"Http":{"Port":80,"Path":"http://elsewhere/"}}}]""")]
    public void InvalidConfigurationIsRejected(string entries)
    {
        using var api = new TestHttpServer();
        using var probe = new OsPodEndpointHealth { Context = Globals.Context };
        var errors = ((IHook)probe).LoadAndValidateConfiguration(
            Config(api, "SameRound", JsonDocument.Parse(entries).RootElement)
        );
        Assert.That(errors, Is.Not.Empty);
    }

    [Test]
    public void MaximumTimeoutsCanBeScheduledAndDisposedOnSuccess()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, Pod);
        app.EnqueueJsonResponse("GET", "/live", "{}", HttpStatusCode.OK);
        using var probe = Load(
            api,
            "SameRound",
            new
            {
                PodName = "api",
                TimeoutSeconds = int.MaxValue,
                RequestTimeoutSeconds = int.MaxValue,
                Scheme = new { Http = new { Port = Port(app), Path = "/live" } },
            }
        );
        probe.Run([], []);
    }

    [Test]
    public async Task UseTlsSendsATlsHandshake()
    {
        using var api = new TestHttpServer();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, Pod);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var probe = Load(
            api,
            "SameRound",
            new
            {
                PodName = "api",
                Scheme = new { Http = new { Port = port, UseTls = true } },
                TimeoutSeconds = 3,
                PollIntervalMs = 10000,
            }
        );
        var run = Task.Run(() => probe.Run([], []));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var peer = await listener.AcceptTcpClientAsync(guard.Token);
        var record = new byte[2];
        await peer.GetStream().ReadExactlyAsync(record, guard.Token);
        Assert.That(
            record,
            Is.EqualTo(new byte[] { 0x16, 0x03 }),
            "Expected a TLS handshake record"
        );
        peer.Close();
        Assert.ThrowsAsync<TimeoutException>(async () => await run);
    }

    [Test, Category("Integration")]
    public void Run_DockerHttpAndTcp()
    {
        var value = Environment.GetEnvironmentVariable("QAAS_TEST_POD_HTTP_PORT");
        if (string.IsNullOrEmpty(value))
            Assert.Ignore("Set QAAS_TEST_POD_HTTP_PORT to the local nginx port.");
        int port = int.Parse(value!);
        using var api = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, "{}", HttpStatusCode.ServiceUnavailable);
        // Keep the pod available on retries while the Docker endpoints start responding.
        for (var round = 0; round < 60; round++)
            api.EnqueueJsonResponse("GET", PodPath, Pod);
        using var probe = Load(
            api,
            "SameRound",
            new { PodName = "api", Scheme = new { Http = new { Path = "/live", Port = port } } },
            new
            {
                PodName = "api",
                Scheme = new
                {
                    Http = new
                    {
                        Path = "/ready",
                        Port = port,
                        ExpectedStatusCodes = new[] { 200 },
                    },
                },
            },
            new { PodName = "api", Scheme = new { Tcp = new { Port = port } } }
        );
        probe.Run([], []);
    }

    private static int Port(TestHttpServer server) => new Uri(server.BaseAddress).Port;

    [Test]
    public void LabelSelectionChecksEachPodOnceAcrossOverlappingSelectors()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        Authenticate(api);
        foreach (var label in new[] { "app=orders", "tier=api" })
            api.EnqueueJsonResponse(
                "GET",
                "/api/v1/namespaces/testing/pods",
                """{"apiVersion":"v1","kind":"PodList","items":[{"metadata":{"name":"orders-0","uid":"p0"},"status":{"podIP":"127.0.0.1"}}]}""",
                assertRequest: r => Assert.That(r.QueryString["labelSelector"], Is.EqualTo(label))
            );
        app.EnqueueJsonResponse("GET", "/ready", "ok");
        var config = Config(
            api,
            "SameRound",
            new[] { new { Scheme = new { Http = new { Port = Port(app), Path = "/ready" } } } }
        );
        config["ApplicationLabels:0"] = "app=orders";
        config["ApplicationLabels:1"] = "tier=api";
        using var probe = new OsPodEndpointHealth { Context = Globals.Context };
        Assert.That(((IHook)probe).LoadAndValidateConfiguration(config), Is.Empty);
        probe.Run([], []);
    }

    private static object Endpoint(TestHttpServer server, string path, int timeout = 15) =>
        new
        {
            PodName = "api",
            Scheme = new { Http = new { Port = Port(server), Path = path } },
            TimeoutSeconds = timeout,
            PollIntervalMs = 100,
        };

    private static IConfiguration Config(TestHttpServer api, string mode, object entries)
    {
        using var stream = new MemoryStream(
            JsonSerializer.SerializeToUtf8Bytes(
                new
                {
                    Openshift = new
                    {
                        Cluster = api.BaseAddress,
                        Username = "test",
                        Password = "test",
                        Namespace = "testing",
                    },
                    SuccessMode = mode,
                    Probes = entries,
                }
            )
        );
        return new ConfigurationBuilder().AddJsonStream(stream).Build();
    }

    private static OsPodEndpointHealth Load(
        TestHttpServer api,
        string mode,
        params object[] entries
    )
    {
        var probe = new OsPodEndpointHealth { Context = Globals.Context };
        Assert.That(
            ((IHook)probe).LoadAndValidateConfiguration(Config(api, mode, entries)),
            Is.Empty
        );
        return probe;
    }

    internal static void Authenticate(TestHttpServer api)
    {
        api.EnqueueJsonResponse(
            "GET",
            "/.well-known/oauth-authorization-server",
            JsonSerializer.Serialize(new { authorization_endpoint = api.BaseAddress + "authorize" })
        );
        api.Enqueue(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.RedirectLocation = api.BaseAddress + "callback#access_token=fixture-token";
            ctx.Response.Close();
            return Task.CompletedTask;
        });
    }
}
