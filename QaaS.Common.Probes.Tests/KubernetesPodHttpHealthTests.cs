using System.Net;
using System.Text.Json;
using k8s.Autorest;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.OsProbes;
using QaaS.Framework.SDK.Hooks;
using QaaS.Framework.SDK.Hooks.Probe;

namespace QaaS.Common.Probes.Tests;

[TestFixture]
public class KubernetesPodHttpHealthTests
{
    private const string PodPath = "/api/v1/namespaces/testing/pods/api";

    [TestCase("Liveness", "/live")]
    [TestCase("Readiness", "/ready")]
    public void SingleMode_UsesExistingOauthAndOnlyTheSelectedEndpoint(string mode, string path)
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        Authenticate(api);
        var pod = Pod(app, mode == "Liveness", mode == "Readiness");
        string? token = null;
        api.EnqueueJsonResponse(
            "GET",
            PodPath,
            pod,
            assertRequest: req => token = req.Headers["Authorization"]
        );
        string? appAuthorization = "unset";
        string? header = null;
        string? contentType = null;
        app.EnqueueJsonResponse(
            "GET",
            path,
            "{}",
            assertRequest: req =>
            {
                appAuthorization = req.Headers["Authorization"];
                header = req.Headers["X-Probe"];
                contentType = req.ContentType;
            }
        );
        using var probe = Configure(api, mode);
        probe.Run([], []);
        Assert.Multiple(() =>
        {
            Assert.That(token, Is.EqualTo("Bearer fixture-token"));
            Assert.That(appAuthorization, Is.Null);
            Assert.That(header, Is.EqualTo("health"));
            Assert.That(contentType, Is.EqualTo("application/json"));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Both_RequiresSuccessInTheSameRound(bool eventuallyHealthy)
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        Authenticate(api);
        var pod = Pod(app);
        for (var round = 0; round < 30; round++)
        {
            api.EnqueueJsonResponse("GET", PodPath, pod);
            var live = round % 2 == 0 || eventuallyHealthy;
            var ready = round % 2 != 0;
            app.EnqueueJsonResponse(
                "GET",
                "/live",
                "{}",
                live ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable
            );
            app.EnqueueJsonResponse(
                "GET",
                "/ready",
                "{}",
                ready ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable
            );
        }
        using var probe = Configure(api, timeout: eventuallyHealthy ? 15 : 2);
        if (eventuallyHealthy)
            Assert.DoesNotThrow(() => probe.Run([], []));
        else
            Assert.That(
                () => probe.Run([], []),
                Throws.TypeOf<TimeoutException>().With.Message.Contains("readiness")
            );
    }

    [Test]
    public void Run_PodNotFoundThenReady_Succeeds()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, "{}", HttpStatusCode.NotFound);
        api.EnqueueJsonResponse("GET", PodPath, Pod(app));
        app.EnqueueJsonResponse("GET", "/ready", "{}");
        using var probe = Configure(api, "Readiness");
        probe.Run([], []);
    }

    [Test]
    public void Run_ApiForbidden_PropagatesImmediately()
    {
        using var api = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, "{}", HttpStatusCode.Forbidden);
        using var probe = Configure(api);
        Assert.That(() => probe.Run([], []), Throws.TypeOf<HttpOperationException>());
    }

    [Test]
    public void Run_SelectedProbeMissing_ReportsConfigurationError()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, Pod(app, ready: false));
        using var probe = Configure(api, "Readiness");
        Assert.That(
            () => probe.Run([], []),
            Throws.InvalidOperationException.With.Message.Contains("readiness")
        );
    }

    [Test]
    public void Run_OverallDeadlineCancelsPendingHttpRequest()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, Pod(app, requestTimeout: 60));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Enqueue(_ => release.Task);
        using var probe = Configure(api, "Readiness", timeout: 2);
        try
        {
            Assert.That(
                () => probe.Run([], []),
                Throws.TypeOf<TimeoutException>().With.Message.Contains("Readiness")
            );
        }
        finally
        {
            release.SetResult();
        }
    }

    [Test]
    [Category("Integration")]
    public void Run_DockerHttpEndpoints_PassUsingTheOpenShiftConnectionFlow()
    {
        var value = Environment.GetEnvironmentVariable("QAAS_TEST_POD_HTTP_PORT");
        if (string.IsNullOrEmpty(value))
            Assert.Ignore("Set QAAS_TEST_POD_HTTP_PORT to the local Docker fixture port.");
        var port = int.Parse(value!);
        using var api = new TestHttpServer();
        Authenticate(api);
        api.EnqueueJsonResponse("GET", PodPath, Pod(port, true, true, 1));
        using var probe = Configure(api);
        probe.Run([], []);
    }

    private static KubernetesPodHttpHealth Configure(
        TestHttpServer api,
        string mode = "Both",
        int timeout = 15
    )
    {
        var type = typeof(OsRestartPods)
            .Assembly.GetExportedTypes()
            .Single(t => t.Name == "KubernetesPodHttpHealth" && typeof(IProbe).IsAssignableFrom(t));
        var probe = (KubernetesPodHttpHealth)Activator.CreateInstance(type)!;
        probe.Context = Globals.Context;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Openshift:Cluster"] = api.BaseAddress,
                    ["Openshift:Username"] = "test",
                    ["Openshift:Password"] = "test",
                    ["Openshift:Namespace"] = "testing",
                    ["PodName"] = "api",
                    ["Check"] = mode,
                    ["TimeoutSeconds"] = timeout.ToString(),
                    ["PollIntervalMs"] = "100",
                }
            )
            .Build();
        Assert.That(((IHook)probe).LoadAndValidateConfiguration(config), Is.Empty);
        return probe;
    }

    private static void Authenticate(TestHttpServer api)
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

    private static string Pod(
        TestHttpServer app,
        bool live = true,
        bool ready = true,
        int requestTimeout = 1
    ) => Pod(new Uri(app.BaseAddress).Port, live, ready, requestTimeout);

    private static string Pod(int port, bool live, bool ready, int requestTimeout)
    {
        object Endpoint(string path) =>
            new
            {
                timeoutSeconds = requestTimeout,
                httpGet = new
                {
                    path,
                    port = "web",
                    httpHeaders = new[]
                    {
                        new { name = "X-Probe", value = "health" },
                        new { name = "Content-Type", value = "application/json" },
                    },
                },
            };
        return JsonSerializer.Serialize(
            new
            {
                apiVersion = "v1",
                kind = "Pod",
                metadata = new { name = "api", @namespace = "testing" },
                spec = new
                {
                    containers = new[]
                    {
                        new
                        {
                            name = "app",
                            ports = new[] { new { name = "web", containerPort = port } },
                            livenessProbe = live ? Endpoint("/live") : null,
                            readinessProbe = ready ? Endpoint("/ready") : null,
                        },
                    },
                },
                status = new { podIP = "127.0.0.1" },
            }
        );
    }
}
