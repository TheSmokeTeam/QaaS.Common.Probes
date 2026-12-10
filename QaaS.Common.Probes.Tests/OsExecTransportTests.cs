using System.Net.WebSockets;
using System.Text;
using NUnit.Framework;
using QaaS.Common.Probes.Extensions;
using QaaS.Common.Probes.OsProbes;

namespace QaaS.Common.Probes.Tests;

[TestFixture]
public class OsExecTransportTests
{
    private static void EnqueueExec(TestHttpServer api, params (byte Channel, string Text)[] frames)
    {
        api.Enqueue(async context =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var request = context.Request;
            Assert.That(
                request.Url!.AbsolutePath,
                Is.EqualTo("/api/v1/namespaces/testing/pods/p/exec")
            );
            var protocol = request.Headers["Sec-WebSocket-Protocol"]?.Split(',')[0].Trim();
            using var socket = (await context.AcceptWebSocketAsync(protocol)).WebSocket;
            foreach (var (channel, text) in frames)
            {
                byte[] frame = [channel, .. Encoding.UTF8.GetBytes(text)];
                await socket.SendAsync(
                    new ArraySegment<byte>(frame),
                    WebSocketMessageType.Binary,
                    true,
                    deadline.Token
                );
            }
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", deadline.Token);
            try
            {
                await socket.ReceiveAsync(new ArraySegment<byte>(new byte[1]), deadline.Token);
            }
            catch (WebSocketException)
            { /* The Kubernetes client disposes the socket after consuming EOF. */
            }
        });
    }

    [TestCase("", "")]
    [TestCase("{}", "diagnostic")]
    [TestCase("""{"status":"Failure"}""", "")]
    [TestCase("invalid JSON", "")]
    [TestCase("""{"status":"Success"}""", "warning")]
    public void RunReadsOutputAndHonorsTheRemoteExitStatus(string status, string stderr)
    {
        using var api = new TestHttpServer();
        OsPodEndpointHealthTests.Authenticate(api);
        api.EnqueueJsonResponse(
            "GET",
            "/api/v1/namespaces/testing/pods",
            """{"items":[{"metadata":{"name":"p","namespace":"testing"},"spec":{"containers":[{"name":"app"}]}}]}"""
        );
        EnqueueExec(api, (1, "output\n"), (2, stderr), (3, status));
        using var probe = new OsExecuteCommandsInContainers
        {
            Context = Globals.Context,
            Configuration = new()
            {
                Openshift = new()
                {
                    Cluster = api.BaseAddress,
                    Namespace = "testing",
                    Username = "test",
                    Password = "test",
                },
                ApplicationLabels = ["app=orders"],
                Commands = ["echo", "output"],
            },
        };
        if (status == "" || status.Contains("Success"))
            Assert.DoesNotThrow(() => probe.Run([], []));
        else
            Assert.That(
                () => probe.Run([], []),
                Throws.InvalidOperationException.With.Message.Contains(status)
            );
    }

    [Test]
    public async Task CopyTransfersTheRemoteStdoutToTheLocalFile()
    {
        using var api = new TestHttpServer();
        using var client = api.CreateKubernetesClient();
        EnqueueExec(api, (1, "first"), (1, "\nsecond"));
        var path = Path.GetTempFileName();
        try
        {
            await KubernetesClientExtensions.CopyNameSpacedPodFileAsync(
                client,
                "p",
                "testing",
                "app",
                "/data/log",
                path
            );
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("first\nsecond"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
