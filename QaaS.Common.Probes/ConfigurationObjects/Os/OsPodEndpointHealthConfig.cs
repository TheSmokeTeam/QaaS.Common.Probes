using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

/// <summary>Specifies when the list of pod endpoints has passed.</summary>
public enum EndpointSuccessMode
{
    /// <summary>Check all endpoints concurrently until all pass in the same round.</summary>
    SameRound,

    /// <summary>Stop polling each endpoint on its first success. With label selection a replacement pod must pass its own checks.</summary>
    Independent,
}

/// <summary>Shared OpenShift settings and endpoints to check after authentication.</summary>
[CustomValidation(typeof(PodEndpointValidation), nameof(PodEndpointValidation.Targets))]
public record OsPodEndpointHealthConfig : OsProbeConfig
{
    [
        MinLength(1),
        CustomValidation(typeof(PodEndpointValidation), nameof(PodEndpointValidation.Entries)),
        Description(
            "Explicit endpoints to check on each target. With ApplicationLabels, omit Probes to discover HTTP(S) and TCP readiness and liveness checks on containers and restartable init containers. Discovery requires at least one supported check per pod."
        )
    ]
    public PodEndpointConfig[]? Probes { get; set; }

    [
        MinLength(1),
        Description(
            "Pod label selectors in Openshift.Namespace. Matches any selector and checks each matching pod once. Omit PodName from endpoint entries; omit Probes to discover readiness and liveness checks (HTTP 200 or TCP)."
        )
    ]
    public string[]? ApplicationLabels { get; set; }

    [
        Range(1, int.MaxValue),
        DefaultValue(60),
        Description(
            "Deadline in seconds for label-based discovery when Probes is omitted. Explicit endpoint entries use their own TimeoutSeconds."
        )
    ]
    public int TimeoutWaitForDesiredStateSeconds { get; set; } = 60;

    [
        Range(1, int.MaxValue),
        DefaultValue(1000),
        Description(
            "Polling interval in milliseconds for label-based discovery when Probes is omitted."
        )
    ]
    public int IntervalBetweenDesiredStateChecksMs { get; set; } = 1000;

    /// <summary>Defaults to <see cref="EndpointSuccessMode.SameRound"/>. Use
    /// <see cref="EndpointSuccessMode.Independent"/> when endpoints may become healthy at different times.</summary>
    [
        EnumDataType(typeof(EndpointSuccessMode)),
        DefaultValue(EndpointSuccessMode.SameRound),
        Description(
            $"{nameof(EndpointSuccessMode.SameRound)} (default) requires all endpoints to pass in one round, using the shortest deadline and longest interval. "
                + $"{nameof(EndpointSuccessMode.Independent)} polls each endpoint on its own schedule until its first success. With ApplicationLabels, a replacement pod must pass its own checks. Both modes require every endpoint to pass."
        )
    ]
    public EndpointSuccessMode SuccessMode { get; set; } = EndpointSuccessMode.SameRound;
}

/// <summary>A pod endpoint and its polling budget.</summary>
public record PodEndpointConfig
{
    /// <summary>Name of the target pod in <see cref="Openshift.Namespace"/>.</summary>
    [Description(
        $"Without ApplicationLabels, specify the name of the pod in {nameof(OsProbeConfig.Openshift)}.{nameof(Openshift.Namespace)}."
    )]
    public string? PodName { get; set; }

    [Description("Optional application container to verify. All containers share the pod IP.")]
    public string? ContainerName { get; set; }

    [Required, Description("Configure exactly one endpoint, Http or Tcp.")]
    public PodEndpointScheme? Scheme { get; set; }

    [
        Range(1, int.MaxValue),
        DefaultValue(60),
        Description(
            "Polling deadline in seconds after authentication. SameRound uses the shortest deadline."
        )
    ]
    public int TimeoutSeconds { get; set; } = 60;

    [
        Range(1, int.MaxValue),
        DefaultValue(1),
        Description(
            "Seconds allowed for one HTTP request or TCP connection, bounded by the polling deadline."
        )
    ]
    public int RequestTimeoutSeconds { get; set; } = 1;

    [
        Range(1, int.MaxValue),
        DefaultValue(1000),
        Description(
            "Delay in milliseconds between unsuccessful attempts. SameRound uses the longest interval."
        )
    ]
    public int PollIntervalMs { get; set; } = 1000;
}

/// <summary>Selects the HTTP or TCP settings used for a single check.</summary>
[CustomValidation(typeof(PodEndpointValidation), nameof(PodEndpointValidation.Scheme))]
public record PodEndpointScheme
{
    [Description("Send an HTTP GET to the pod IP. Enable UseTls for HTTPS with server certificate validation.")]
    public HttpPodEndpoint? Http { get; set; }

    [Description("Open a TCP connection to the pod IP. A successful connect passes the check.")]
    public TcpPodEndpoint? Tcp { get; set; }
}

/// <summary>Port shared by both pod endpoint protocols.</summary>
public abstract record PodEndpointPort
{
    [Required, Range(1, 65535), Description("Numeric port on the pod IP, from 1 to 65535.")]
    public int Port { get; set; }
}

/// <summary>Checks the HTTP response status without following redirects.</summary>
public record HttpPodEndpoint : PodEndpointPort
{
    [
        DefaultValue(false),
        Description("Use HTTPS and validate the application certificate for the pod IP.")
    ]
    public bool UseTls { get; set; }

    [
        DefaultValue("/"),
        CustomValidation(typeof(PodEndpointValidation), nameof(PodEndpointValidation.Path)),
        Description("HTTP request path and optional query string. Defaults to /.")
    ]
    public string? Path { get; set; }

    [
        MinLength(1),
        CustomValidation(typeof(PodEndpointValidation), nameof(PodEndpointValidation.StatusCodes)),
        Description(
            "HTTP response codes (100–599) that pass. Omit to accept any 2xx. An explicit list replaces this range."
        )
    ]
    public int[]? ExpectedStatusCodes { get; set; }
}

/// <summary>Checks whether Runner can connect to the configured TCP port.</summary>
public record TcpPodEndpoint : PodEndpointPort;

/// <summary>Checks configuration rules that cannot be expressed with standard range or required attributes.</summary>
public static class PodEndpointValidation
{
    /// <summary>Named endpoints and a list of namespace-wide selectors are alternative target configurations.</summary>
    public static ValidationResult? Targets(OsPodEndpointHealthConfig config)
    {
        if (config.ApplicationLabels is { } labels)
        {
            if (labels.Length == 0 || labels.Any(string.IsNullOrWhiteSpace))
                return new ValidationResult("ApplicationLabels must contain nonblank selectors.");
            if (config.Probes?.Any(p => p?.PodName != null) == true)
                return new ValidationResult("Omit PodName when using ApplicationLabels.");
        }
        else if (
            config.Probes is not { Length: > 0 }
            || config.Probes.Any(p => string.IsNullOrWhiteSpace(p?.PodName))
        )
            return new ValidationResult(
                "Specify ApplicationLabels or a PodName for each endpoint."
            );
        return ValidationResult.Success;
    }

    /// <summary>Reject empty entries in the endpoint list.</summary>
    public static ValidationResult? Entries(PodEndpointConfig[]? entries) =>
        entries?.Any(entry => entry == null) == true
            ? new ValidationResult("Every Probes entry must specify a pod endpoint.")
            : ValidationResult.Success;

    /// <summary>Require exactly one protocol.</summary>
    public static ValidationResult? Scheme(PodEndpointScheme scheme) =>
        (scheme.Http == null) == (scheme.Tcp == null)
            ? new ValidationResult("Specify exactly one of Scheme.Http or Scheme.Tcp.")
            : ValidationResult.Success;

    /// <summary>Keep HTTP requests relative to the selected pod IP.</summary>
    public static ValidationResult? Path(string? path) =>
        path != null
        && (
            !path.StartsWith('/')
            || path.StartsWith("//", StringComparison.Ordinal)
            || path.Contains('\\')
            || path.Contains('#')
            || path.Any(char.IsControl)
        )
            ? new ValidationResult("Path must start with / and may include a query string.")
            : ValidationResult.Success;

    /// <summary>Require valid HTTP status codes when overriding the 2xx default.</summary>
    public static ValidationResult? StatusCodes(int[]? codes) =>
        codes?.Any(code => code is < 100 or > 599) == true
            ? new ValidationResult(
                "ExpectedStatusCodes must contain HTTP codes between 100 and 599."
            )
            : ValidationResult.Success;
}
