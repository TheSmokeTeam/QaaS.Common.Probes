using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

public enum EndpointSuccessMode
{
    SameRound,
    Independent,
}

public record OsPodEndpointHealthConfig : OsProbeConfig, IValidatableObject
{
    [
        Required,
        MinLength(1),
        Description("Pod endpoints to check using the shared OpenShift connection.")
    ]
    public PodEndpointConfig[]? Probes { get; set; }

    [
        EnumDataType(typeof(EndpointSuccessMode)),
        DefaultValue(EndpointSuccessMode.SameRound),
        Description(
            "SameRound requires every endpoint to pass in one round. Independent stops checking each endpoint after it passes."
        )
    ]
    public EndpointSuccessMode SuccessMode { get; set; } = EndpointSuccessMode.SameRound;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Probes?.Any(entry => entry is null) == true)
            yield return new ValidationResult("Every Probes entry must specify a pod endpoint.");
    }
}

public record PodEndpointConfig : IValidatableObject
{
    internal const int MaxTimeoutSeconds = 4_294_967;

    [Required, Description("Name of the pod in Openshift.Namespace.")]
    public string? PodName { get; set; }

    [Description(
        "Optionally verify that this container exists in the pod. Containers share the pod IP."
    )]
    public string? ContainerName { get; set; }

    [
        Required,
        RegularExpression("^([Hh][Tt][Tt][Pp][Ss]?|[Tt][Cc][Pp])$"),
        DefaultValue("http"),
        Description("http or https sends a GET. tcp checks whether a connection opens.")
    ]
    public string Scheme { get; set; } = "http";

    [Range(1, 65535), Description("Numeric port on the pod IP.")]
    public int Port { get; set; }

    [Description("HTTP request path and optional query string. Defaults to /. Omit for TCP.")]
    public string? Path { get; set; }

    [
        MinLength(1),
        Description(
            "HTTP response codes that count as healthy. Omit to accept any 2xx. Omit for TCP."
        )
    ]
    public int[]? ExpectedStatusCodes { get; set; }

    [
        Range(1, MaxTimeoutSeconds),
        DefaultValue(60),
        Description(
            "Polling deadline in seconds after authentication. SameRound uses the shortest deadline."
        )
    ]
    public int TimeoutSeconds { get; set; } = 60;

    [
        Range(1, MaxTimeoutSeconds),
        DefaultValue(1),
        Description(
            "Seconds allowed for one HTTP request or TCP connection, within the polling deadline."
        )
    ]
    public int RequestTimeoutSeconds { get; set; } = 1;

    [
        Range(1, int.MaxValue),
        DefaultValue(1000),
        Description("Delay in milliseconds between attempts. SameRound uses the longest interval.")
    ]
    public int PollIntervalMs { get; set; } = 1000;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (
            string.Equals(Scheme, "tcp", StringComparison.OrdinalIgnoreCase)
            && (Path != null || ExpectedStatusCodes != null)
        )
            yield return new ValidationResult(
                "TCP checks cannot specify Path or ExpectedStatusCodes."
            );
        if (
            Path != null
            && (
                !Path.StartsWith('/')
                || Path.StartsWith("//", StringComparison.Ordinal)
                || Path.Contains('\\')
                || Path.Contains('#')
                || Path.Any(char.IsControl)
            )
        )
            yield return new ValidationResult(
                "Path must be an HTTP request path beginning with /, optionally followed by a query."
            );
        if (ExpectedStatusCodes?.Any(code => code is < 100 or > 599) == true)
            yield return new ValidationResult(
                "ExpectedStatusCodes must contain HTTP codes between 100 and 599."
            );
    }
}
