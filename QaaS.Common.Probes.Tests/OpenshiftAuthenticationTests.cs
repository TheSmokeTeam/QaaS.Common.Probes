using System.Net;
using System.Text;
using NUnit.Framework;
using QaaS.Common.Probes.ConfigurationObjects.Os;
using QaaS.Common.Probes.Extensions;

namespace QaaS.Common.Probes.Tests;

[TestFixture]
public class OpenshiftAuthenticationTests
{
    [Test]
    public void OpenshiftConfiguration_ShouldAllowInvalidServerCertificatesByDefault()
    {
        var configuration = new Openshift();

        Assert.That(configuration.AllowInvalidServerCertificates, Is.True);
    }

    [Test]
    public void CreateKubernetesClient_WhenOauthEndpointsRespond_ReturnsAuthenticatedClient()
    {
        using var listener = CreateStartedListener(out var port);

        var serverTask = Task.Run(async () =>
        {
            await HandleOauthDiscoveryAsync(listener, port);
            await HandleAuthorizationAsync(listener, port);
        });

        var kubernetesClient = OpenshiftAuthentication.CreateKubernetesClient(
            $"http://127.0.0.1:{port}",
            "user",
            "pass");

        serverTask.GetAwaiter().GetResult();

        Assert.That(kubernetesClient.BaseUri.AbsoluteUri, Is.EqualTo($"http://127.0.0.1:{port}/"));
    }

    [Test]
    public void CreateKubernetesClient_WhenOauthDiscoveryFails_ShouldThrowHelpfulException()
    {
        using var listener = CreateStartedListener(out _);

        var serverTask = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            context.Response.StatusCode = 500;
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("discovery failed"));
            context.Response.Close();
        });

        var exception = Assert.Throws<InvalidOperationException>(() =>
            OpenshiftAuthentication.CreateKubernetesClient(listener.Prefixes.Single().TrimEnd('/'), "user", "pass"));

        serverTask.GetAwaiter().GetResult();

        Assert.That(exception!.Message, Does.Contain("OpenShift OAuth discovery request"));
        Assert.That(exception.Message, Does.Contain("500"));
    }

    [Test]
    public void CreateKubernetesClient_WhenAuthorizationFails_ShouldThrowHelpfulException()
    {
        using var listener = CreateStartedListener(out var port);

        var serverTask = Task.Run(async () =>
        {
            await HandleOauthDiscoveryAsync(listener, port);

            var context = await listener.GetContextAsync();
            context.Response.StatusCode = 401;
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("unauthorized"));
            context.Response.Close();
        });

        var exception = Assert.Throws<InvalidOperationException>(() =>
            OpenshiftAuthentication.CreateKubernetesClient($"http://127.0.0.1:{port}", "user", "pass"));

        serverTask.GetAwaiter().GetResult();

        Assert.That(exception!.Message, Does.Contain("OpenShift authorization request failed"));
        Assert.That(exception.Message, Does.Contain("401"));
    }

    [Test]
    public void CreateKubernetesClient_WhenAuthorizationRedirectDoesNotContainAccessToken_ShouldThrowHelpfulException()
    {
        using var listener = CreateStartedListener(out var port);

        var serverTask = Task.Run(async () =>
        {
            await HandleOauthDiscoveryAsync(listener, port);

            var context = await listener.GetContextAsync();
            context.Response.StatusCode = 302;
            context.Response.RedirectLocation = $"http://127.0.0.1:{port}/callback?code=test-code&state=1";
            context.Response.Close();
        });

        var exception = Assert.Throws<InvalidOperationException>(() =>
            OpenshiftAuthentication.CreateKubernetesClient($"http://127.0.0.1:{port}", "user", "pass"));

        serverTask.GetAwaiter().GetResult();

        Assert.That(exception, Is.Not.TypeOf<NullReferenceException>());
        Assert.That(exception!.Message, Does.Contain("did not contain an access token"));
    }

    private static async Task HandleOauthDiscoveryAsync(HttpListener listener, int port)
    {
        var context = await listener.GetContextAsync();
        context.Response.StatusCode = 200;
        var payload =
            $$"""
              {"authorization_endpoint":"http://127.0.0.1:{{port}}/auth","token_endpoint":"http://127.0.0.1:{{port}}/token"}
              """;
        await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(payload));
        context.Response.Close();
    }

    private static async Task HandleAuthorizationAsync(HttpListener listener, int port)
    {
        var context = await listener.GetContextAsync();
        context.Response.StatusCode = 302;
        context.Response.RedirectLocation =
            $"http://127.0.0.1:{port}/callback#access_token=token-value&token_type=Bearer&state=1";
        context.Response.Close();
        await Task.CompletedTask;
    }

    private static HttpListener CreateStartedListener(out int port)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            port = Random.Shared.Next(20000, 60000);
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");

            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }

        throw new InvalidOperationException("Failed to bind an HTTP listener to a free local port.");
    }

    [TestCase("/callback?access_token=query", "query")]
    [TestCase("/callback#other=1&access_token", "")]
    [TestCase(null, "fallback")]
    public void ExtractsTheTokenFromRedirectOrOriginalRequest(string? location, string expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://cluster/auth#access_token=fallback");
        using var response = new HttpResponseMessage(HttpStatusCode.Redirect) { RequestMessage = request };
        if (location != null) response.Headers.Location = new Uri(location, UriKind.Relative);
        Assert.That(OpenshiftAuthentication.ExtractAccessTokenFromAuthorizationResponse(response), Is.EqualTo(expected));
    }

    [Test]
    public void SuccessfulHttpResponseWithoutARedirectCannotAuthorize()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        Assert.That(() => OpenshiftAuthentication.ExtractAccessTokenFromAuthorizationResponse(response),
            Throws.InvalidOperationException.With.Message.Contains("200"));
    }

    [TestCase("https://cluster/?error=denied", "denied")]
    [TestCase("https://cluster/#error=denied&error_description=bad+credentials", "bad credentials")]
    [TestCase(null, "redirect location")]
    [TestCase("relative", "relative URI")]
    public void RejectsOAuthErrorsAndIncompleteResponses(string? location, string message)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        if (location != null) response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        Assert.That(() => OpenshiftAuthentication.ExtractAccessTokenFromAuthorizationResponse(response),
            Throws.InvalidOperationException.With.Message.Contains(message).IgnoreCase);
    }

    [TestCase("prefix", "/prefix/.well-known/oauth-authorization-server")]
    [TestCase("prefix/", "/prefix/.well-known/oauth-authorization-server")]
    public void DiscoveryRequiresTheAuthorizationEndpoint(string prefix, string path)
    {
        using var api = new TestHttpServer();
        api.EnqueueJsonResponse("GET", path, "{}");
        Assert.That(() => OpenshiftAuthentication.DiscoverAuthorizationEndpoint(api.BaseAddress + prefix, false),
            Throws.InvalidOperationException.With.Message.Contains("authorization endpoint"));
    }

    [Test]
    public async Task BareHostUsesTlsAndCanDiscoverThroughASelfSignedCertificate()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var csr = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", key,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var generated = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        // Windows Schannel needs a certificate associated with a key container.
        using var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            generated.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var host = $"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task ServeDiscovery()
        {
            using var socket = await listener.AcceptTcpClientAsync(deadline.Token);
            using var tls = new System.Net.Security.SslStream(socket.GetStream());
            await tls.AuthenticateAsServerAsync(new() { ServerCertificate = certificate }, deadline.Token);
            using var reader = new StreamReader(tls, leaveOpen: true);
            while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
            await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"), deadline.Token);
        }
        var serving = ServeDiscovery();
        var error = await Task.Run(() => Assert.Throws<InvalidOperationException>(() => OpenshiftAuthentication.CreateKubernetesClient(host, "x", "x")));
        await serving;
        Assert.That(error!.Message, Does.Contain("authorization endpoint"));
    }

}
