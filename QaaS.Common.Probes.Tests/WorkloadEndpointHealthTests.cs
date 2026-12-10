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

    [TestCase("no owner", "no controller")]
    [TestCase("job", "Unsupported restart controller")]
    [TestCase("wrong rs", "no owning Deployment")]
    [TestCase("standalone rs", "no owning Deployment")]
    [TestCase("wrong parent", "no owning Deployment")]
    [TestCase("replaced deployment", "owner of the selected pods changed")]
    public void RestartChecksControllerIdentityBeforeDeleting(string scenario, string message)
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
        var refs = scenario switch
        {
            "no owner" => Array.Empty<object>(),
            "job" => [Owner("Job", "job")],
            _ => [Owner("ReplicaSet", "rs")],
        };
        object Replica(string uid) =>
            new
            {
                metadata = new
                {
                    uid,
                    name = uid,
                    ownerReferences = refs,
                },
            };
        api.EnqueueJsonResponse("GET", Pods, List("PodList", Replica("one"), Replica("two")));
        if (scenario is not ("no owner" or "job"))
        {
            var parent = scenario switch
            {
                "standalone rs" => Array.Empty<object>(),
                "wrong parent" => [Owner("Job", "job")],
                _ => [Owner("Deployment", "previous")],
            };
            api.EnqueueJsonResponse(
                "GET",
                Sets + "/orders",
                JsonSerializer.Serialize(
                    new
                    {
                        metadata = new
                        {
                            uid = scenario == "wrong rs" ? "other" : "rs",
                            ownerReferences = parent,
                        },
                    }
                )
            );
            if (scenario == "replaced deployment")
                api.EnqueueJsonResponse("GET", Deploy, Workload("Deployment", 2));
        }
        Assert.That(
            () => probe.Run([], []),
            Throws.InvalidOperationException.With.Message.Contains(message)
        );
    }

    [TestCase("replaced", "was replaced")]
    [TestCase("unknown selector", "Unknown workload selector operator")]
    public void ReplacedWorkloadAndInvalidSelectorFailImmediately(string scenario, string message)
    {
        using var api = new TestHttpServer();
        using var client = api.CreateKubernetesClient();
        var json = System.Text.Json.Nodes.JsonNode.Parse(Workload("StatefulSet", 1))!;
        if (scenario == "unknown selector")
            json["spec"]!["selector"]!["matchExpressions"]![0]!["operator"] = "Bad";
        else
            json["metadata"]!["uid"] = "replacement";
        api.EnqueueJsonResponse("GET", Sts, json.ToJsonString());
        var wait = new WorkloadEndpointHealth(client, "testing", Globals.Logger);
        Assert.That(
            () =>
                wait.AfterScale(
                    "StatefulSet",
                    new() { Name = "orders", Uid = "workload" },
                    new() { DesiredNumberOfPods = 1 }
                ),
            Throws.InvalidOperationException.With.Message.Contains(message)
        );
    }

    [TestCase("Deployment")]
    [TestCase("StatefulSet")]
    public void ScaleWaitsThroughPartialControllerAndPodStatus(string kind)
    {
        using var api = new TestHttpServer();
        using var client = api.CreateKubernetesClient();
        using var app = new TestHttpServer();
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var path = kind == "Deployment" ? Deploy : Sts;
        foreach (
            var snapshot in new[]
            {
                "absent status",
                "zero",
                "wrong desired",
                "behind current",
                "behind update",
                "count",
                "terminating",
                "missing status",
                "missing conditions",
                "not ready",
                "ready",
            }
        )
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(
                Workload(
                    kind,
                    snapshot switch
                    {
                        "zero" => 0,
                        "wrong desired" => 2,
                        _ => 1,
                    }
                )
            )!;
            if (snapshot == "absent status")
                json["status"] = null;
            if (snapshot == "behind current")
                json["metadata"]!["generation"] = 3;
            if (snapshot == "behind update")
            {
                json["metadata"]!["generation"] = null;
                json["status"]!["observedGeneration"] = 1;
            }
            if (snapshot == "absent status")
                json["spec"]!["replicas"] = null;
            if (
                snapshot
                is "count"
                    or "terminating"
                    or "missing status"
                    or "missing conditions"
                    or "not ready"
                    or "ready"
            )
            {
                json["spec"]!["selector"] =
                    snapshot == "count"
                        ? new System.Text.Json.Nodes.JsonObject()
                        : System.Text.Json.Nodes.JsonNode.Parse(
                            """{"matchExpressions":[{"key":"a","operator":"Exists"},{"key":"b","operator":"DoesNotExist"},{"key":"c","operator":"NotIn","values":["d"]}]}"""
                        );
            }
            api.EnqueueJsonResponse("GET", path, json.ToJsonString());
            if (
                snapshot
                is "absent status"
                    or "zero"
                    or "wrong desired"
                    or "behind current"
                    or "behind update"
            )
                continue;
            var owner =
                kind == "Deployment" ? Owner("ReplicaSet", "rs") : Owner("StatefulSet", "workload");
            if (kind == "Deployment")
                api.EnqueueJsonResponse(
                    "GET",
                    Sets,
                    List(
                        "ReplicaSetList",
                        new { metadata = new { uid = "unowned" } },
                        new
                        {
                            metadata = new
                            {
                                uid = "rs",
                                ownerReferences = new[] { Owner(kind, "workload") },
                            },
                        }
                    )
                );
            var pod = JsonSerializer.SerializeToNode(
                Pod(
                    "pod",
                    "uid",
                    owner,
                    new Uri(app.BaseAddress).Port,
                    ((IPEndPoint)tcp.LocalEndpoint).Port
                )
            )!;
            if (snapshot == "terminating")
                pod["metadata"]!["deletionTimestamp"] = DateTime.UtcNow;
            if (snapshot == "missing status")
                pod["status"] = null;
            if (snapshot == "missing conditions")
                pod["status"]!["conditions"] = null;
            if (snapshot == "not ready")
                pod["status"]!["conditions"] = System.Text.Json.Nodes.JsonNode.Parse(
                    """[{"type":"Running","status":"True"},{"type":"Ready","status":"False"}]"""
                );
            api.EnqueueJsonResponse(
                "GET",
                Pods,
                snapshot == "count"
                    ? List("PodList", new { metadata = new { name = "unowned" } })
                    : List("PodList", pod),
                assertRequest: req =>
                    Assert.That(
                        req.QueryString["labelSelector"] ?? "",
                        Is.EqualTo(snapshot == "count" ? "" : "a,!b,c notin (d)")
                    )
            );
        }
        app.EnqueueJsonResponse("GET", "/ready", "ok");
        new WorkloadEndpointHealth(client, "testing", Globals.Logger).AfterScale(
            kind,
            new()
            {
                Name = "orders",
                Uid = "workload",
                Generation = 2,
            },
            new()
            {
                DesiredNumberOfPods = 1,
                TimeoutWaitForDesiredStateSeconds = 5,
                IntervalBetweenDesiredStateChecksMs = 1,
            }
        );
        Assert.That(tcp.Pending(), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void IndependentSelectionRechecksMembershipAfterAllChecksPass(bool terminating)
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
                Probes = new[] { "/ready", "/live" }
                    .Select(path => new PodEndpointConfig
                    {
                        TimeoutSeconds = 5,
                        PollIntervalMs = 1,
                        Scheme = new()
                        {
                            Http = new() { Path = path, Port = new Uri(app.BaseAddress).Port },
                        },
                    })
                    .ToArray(),
            },
        };
        object Replica(bool deleting) =>
            new
            {
                metadata = new
                {
                    name = "orders",
                    uid = "uid",
                    deletionTimestamp = deleting ? DateTime.UtcNow : (DateTime?)null,
                },
                status = new { podIP = "127.0.0.1" },
            };
        var live = List("PodList", Replica(false));
        api.EnqueueJsonResponse("GET", Pods, live);
        api.EnqueueJsonResponse("GET", Pods, live);
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            terminating ? List("PodList", Replica(true)) : List("PodList")
        );
        var reconciled = false;
        api.EnqueueJsonResponse("GET", Pods, live, assertRequest: _ => reconciled = true);
        for (var i = 0; i < 2; i++)
            app.Enqueue(ctx =>
                TestHttpServer.WriteResponseAsync(ctx.Response, "ok", HttpStatusCode.OK)
            );
        probe.Run([], []);
        Assert.That(reconciled, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SelfSignedHttpsIsAcceptedOnlyForDiscoveredProbes(bool discover)
    {
        using var api = new TestHttpServer();
        using var tls = new TcpListener(IPAddress.Loopback, 0);
        tls.Start();
        var port = ((IPEndPoint)tls.LocalEndpoint).Port;
        var serving = TestHttpServer.ServeSelfSignedHttpsOnce(tls, allowClientRejection: !discover);
        using var probe = new OsPodEndpointHealth
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = Login(api),
                ApplicationLabels = ["app=orders"],
                Probes = discover
                    ? null
                    :
                    [
                        new()
                        {
                            Scheme = new()
                            {
                                Http = new() { Port = port, UseTls = true },
                            },
                            TimeoutSeconds = 3,
                            RequestTimeoutSeconds = 2,
                            PollIntervalMs = 10000,
                        },
                    ],
                TimeoutWaitForDesiredStateSeconds = 3,
                IntervalBetweenDesiredStateChecksMs = 10000,
            },
        };
        api.EnqueueJsonResponse(
            "GET",
            Pods,
            List(
                "PodList",
                new
                {
                    metadata = new { name = "orders", uid = "uid" },
                    status = new { podIP = "127.0.0.1" },
                    spec = new
                    {
                        containers = new[]
                        {
                            new
                            {
                                name = "app",
                                readinessProbe = new { httpGet = new { scheme = "HTTPS", port } },
                            },
                        },
                    },
                }
            )
        );
        if (discover)
            probe.Run([], []);
        else
            Assert.That(
                () => probe.Run([], []),
                Throws.TypeOf<TimeoutException>().With.Message.Contains("SecureConnectionError")
            );
        await serving;
    }
}
