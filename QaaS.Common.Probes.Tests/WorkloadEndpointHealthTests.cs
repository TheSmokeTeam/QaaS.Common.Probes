using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using NUnit.Framework;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.OsProbes;

namespace QaaS.Common.Probes.Tests;

[TestFixture]
public class WorkloadEndpointHealthTests
{
    private const string Pods = "/api/v1/namespaces/testing/pods";
    private const string Apps = "/apis/apps/v1/namespaces/testing";
    private const string Sts = Apps + "/statefulsets/orders";
    private const string Deploy = Apps + "/deployments/orders";
    private const string Sets = Apps + "/replicasets";

    private static Openshift Login(TestHttpServer api)
    {
        OsPodEndpointHealthTests.Authenticate(api);
        return new()
        {
            Cluster = api.BaseAddress,
            Namespace = "testing",
            Username = "test",
            Password = "test",
        };
    }

    private static string Workload(string kind, int replicas) =>
        JsonSerializer.Serialize(
            new
            {
                apiVersion = "apps/v1",
                kind,
                metadata = new
                {
                    name = "orders",
                    uid = "workload",
                    generation = 2,
                },
                spec = new
                {
                    replicas,
                    selector = new
                    {
                        matchLabels = new { app = "orders" },
                        matchExpressions = new[]
                        {
                            new
                            {
                                key = "track",
                                @operator = "In",
                                values = new[] { "blue", "green" },
                            },
                        },
                    },
                },
                status = new
                {
                    replicas,
                    readyReplicas = replicas,
                    updatedReplicas = replicas,
                    availableReplicas = replicas,
                    observedGeneration = 2,
                },
            }
        );

    private static object Owner(string kind, string uid) =>
        new
        {
            apiVersion = "apps/v1",
            kind,
            name = "orders",
            uid,
            controller = true,
        };

    private static object Pod(string name, string uid, object owner, int port, int tcpPort) =>
        new
        {
            metadata = new
            {
                name,
                uid,
                ownerReferences = new[] { owner },
            },
            spec = new
            {
                containers = new[]
                {
                    new
                    {
                        name = "app",
                        ports = new[] { new { name = "web", containerPort = port } },
                        readinessProbe = new
                        {
                            httpGet = new
                            {
                                path = "/ready",
                                port = "web",
                                httpHeaders = new[]
                                {
                                    new { name = "X-Probe", value = "ready" },
                                    new { name = "Content-Type", value = "text/plain" },
                                },
                            },
                        },
                        livenessProbe = new { tcpSocket = new { port = tcpPort } },
                    },
                },
            },
            status = new
            {
                podIP = "127.0.0.1",
                conditions = new[] { new { type = "Ready", status = "True" } },
            },
        };

    private static string List(string kind, params object[] items) =>
        JsonSerializer.Serialize(new { kind, items });

    [Test]
    public void RestartRequiresNewUidAndExact200FromItsDeclaredNamedPort()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        using var probe = new OsRestartPods
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                WaitForPodEndpointHealth = true,
                TimeoutWaitForDesiredStateSeconds = 10,
                IntervalBetweenDesiredStateChecksMs = 1,
            },
        };
        var old = Pod(
            "orders-0",
            "old",
            Owner("StatefulSet", "workload"),
            new Uri(app.BaseAddress).Port,
            ((IPEndPoint)tcp.LocalEndpoint).Port
        );
        var replacement = Pod(
            "orders-0",
            "new",
            Owner("StatefulSet", "workload"),
            new Uri(app.BaseAddress).Port,
            ((IPEndPoint)tcp.LocalEndpoint).Port
        );
        api.EnqueueJsonResponse("GET", Pods, List("PodList", old));
        api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 1));
        api.EnqueueJsonResponse(
            "DELETE",
            Pods + "/orders-0",
            "{}",
            assertBody: body =>
                Assert.That(
                    JsonDocument
                        .Parse(body)
                        .RootElement.GetProperty("preconditions")
                        .GetProperty("uid")
                        .GetString(),
                    Is.EqualTo("old")
                )
        );
        foreach (var p in new[] { old, replacement, replacement })
        {
            api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 1));
            api.EnqueueJsonResponse("GET", Pods, List("PodList", p));
        }
        var observed = 0;
        foreach (var code in new[] { HttpStatusCode.NoContent, HttpStatusCode.OK })
            app.EnqueueJsonResponse(
                "GET",
                "/ready",
                "",
                code,
                r =>
                {
                    Assert.That(r.Headers["X-Probe"], Is.EqualTo("ready"));
                    Assert.That(r.ContentType, Is.EqualTo("text/plain"));
                    observed++;
                }
            );
        probe.Run([], []);
        Assert.That(observed, Is.EqualTo(2));
        Assert.That(tcp.Pending(), Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ScaleVerifiesDesiredPodsAndIgnoresAnUnrelatedOwner(bool deployment)
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var config = new OsScalePodsProbeConfig
        {
            Openshift = Login(api),
            ReplicaSetName = "orders",
            DesiredNumberOfPods = 2,
            WaitForPodEndpointHealth = true,
            TimeoutWaitForDesiredStateSeconds = 10,
            IntervalBetweenDesiredStateChecksMs = 1,
        };
        var path = deployment ? Deploy : Sts;
        var kind = deployment ? "Deployment" : "StatefulSet";
        api.EnqueueJsonResponse("GET", path, Workload(kind, 1));
        api.EnqueueJsonResponse("PUT", path, Workload(kind, 2));
        api.EnqueueJsonResponse("GET", path, Workload(kind, 2));
        if (deployment)
            api.EnqueueJsonResponse(
                "GET",
                Sets,
                List(
                    "ReplicaSetList",
                    new
                    {
                        metadata = new
                        {
                            name = "orders-rs",
                            uid = "rs",
                            ownerReferences = new[] { Owner("Deployment", "workload") },
                        },
                    }
                )
            );
        var owner = deployment ? Owner("ReplicaSet", "rs") : Owner("StatefulSet", "workload");
        object Replica(string name, object parent) =>
            Pod(
                name,
                name,
                parent,
                new Uri(app.BaseAddress).Port,
                ((IPEndPoint)tcp.LocalEndpoint).Port
            );
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            List(
                "PodList",
                Replica("surviving", owner),
                Replica("added", owner),
                Replica("unrelated", Owner(kind, "other"))
            ),
            assertRequest: r =>
                Assert.That(
                    r.QueryString["labelSelector"],
                    Is.EqualTo("app=orders,track in (blue,green)")
                )
        );
        var observed = 0;
        for (var i = 0; i < 2; i++)
            app.EnqueueJsonResponse("GET", "/ready", "ok", assertRequest: _ => observed++);
        if (deployment)
        {
            using var probe = new OsScaleDeploymentPods
            {
                Context = Globals.Context,
                Configuration = config,
            };
            probe.Run([], []);
        }
        else
        {
            using var probe = new OsScaleStatefulSetPods
            {
                Context = Globals.Context,
                Configuration = config,
            };
            probe.Run([], []);
        }
        Assert.That(observed, Is.EqualTo(2));
        Assert.That(tcp.Pending(), Is.True);
    }

    [Test]
    public void ScaleToZeroSucceedsWithNoOwnedPods()
    {
        using var api = new TestHttpServer();
        using var probe = new OsScaleStatefulSetPods
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ReplicaSetName = "orders",
                DesiredNumberOfPods = 0,
                WaitForPodEndpointHealth = true,
                TimeoutWaitForDesiredStateSeconds = 5,
            },
        };
        api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 1));
        api.EnqueueJsonResponse("PUT", Sts, Workload("StatefulSet", 0));
        api.EnqueueJsonResponse("GET", Sts, Workload("StatefulSet", 0));
        var checkedPods = false;
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            List("PodList"),
            assertRequest: _ => checkedPods = true
        );
        probe.Run([], []);
        Assert.That(checkedPods, Is.True);
    }

    [Test]
    public void IndependentSelectionChecksBothEndpointsOfAReplacement()
    {
        using var api = new TestHttpServer();
        using var app = new TestHttpServer();
        using var probe = new OsPodEndpointHealth
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                SuccessMode = EndpointSuccessMode.Independent,
                Probes = Enumerable
                    .Range(0, 2)
                    .Select(_ => new PodEndpointConfig
                    {
                        Scheme = new()
                        {
                            Http = new() { Port = new Uri(app.BaseAddress).Port, Path = "/ready" },
                        },
                        TimeoutSeconds = 5,
                        PollIntervalMs = 1,
                    })
                    .ToArray(),
            },
        };
        foreach (var uid in new[] { "old", "new", "new", "new", "new" })
            api.EnqueueJsonResponse(
                "GET",
                Pods,
                List(
                    "PodList",
                    new
                    {
                        metadata = new { uid, name = "orders-0" },
                        status = new { podIP = "127.0.0.1" },
                    }
                )
            );
        var checks = 0;
        for (var i = 0; i < 3; i++)
            app.EnqueueJsonResponse("GET", "/ready", "ok", assertRequest: _ => checks++);
        probe.Run([], []);
        Assert.That(checks, Is.EqualTo(3));
    }

    [Test]
    public void AutoDiscoveryRejectsAPodWithoutSupportedChecks()
    {
        using var api = new TestHttpServer();
        using var probe = new OsPodEndpointHealth
        {
            Context = Globals.Context,
            Configuration = new() { Openshift = Login(api), ApplicationLabels = ["app=orders"] },
        };
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            List(
                "PodList",
                new
                {
                    metadata = new { name = "orders-0", uid = "new" },
                    status = new { podIP = "127.0.0.1" },
                    spec = new { containers = new[] { new { name = "app" } } },
                }
            )
        );
        Assert.That(
            () => probe.Run([], []),
            Throws.InvalidOperationException.With.Message.Contains("orders-0 has no HTTP or TCP")
        );
    }

    [Test]
    public void RestartWithHealthEnabledFailsWhenNoPodsMatch()
    {
        using var api = new TestHttpServer();
        using var probe = new OsRestartPods
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                WaitForPodEndpointHealth = true,
            },
        };
        api.EnqueueJsonResponse("GET", Pods, List("PodList"));
        Assert.That(
            () => probe.Run([], []),
            Throws.InvalidOperationException.With.Message.Contains("No pods")
        );
    }

    [Test]
    public void DiscoveryDeadlineExpiresWithNoMatchingPods()
    {
        using var api = new TestHttpServer();
        using var probe = new OsPodEndpointHealth
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=missing"],
                TimeoutWaitForDesiredStateSeconds = 1,
                IntervalBetweenDesiredStateChecksMs = 10000,
            },
        };
        api.EnqueueJsonResponse("GET", Pods, List("PodList"));
        Assert.That(
            () => probe.Run([], []),
            Throws.TypeOf<TimeoutException>().With.Message.Contains("no matching pods")
        );
    }
}
