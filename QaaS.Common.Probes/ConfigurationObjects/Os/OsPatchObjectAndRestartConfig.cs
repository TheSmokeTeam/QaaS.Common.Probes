using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace QaaS.Common.Probes.ConfigurationObjects.Os;

/// <summary>Identifies one namespaced resource and the pods that must reload its settings.</summary>
[CustomValidation(typeof(OsPatchObjectAndRestartConfig), nameof(ValidatePatch))]
public record OsPatchObjectAndRestartConfig : OsRestartPodsConfig
{
    [Description("API group, for example apps or route.openshift.io. Omit for core resources such as ConfigMaps.")]
    public string? Group { get; set; }

    [Required, DefaultValue("v1"), Description("Resource API version within the group, for example v1.")]
    public string Version { get; set; } = "v1";

    [Required, Description("Plural API resource name, for example configmaps or routes.")]
    public string? Resource { get; set; }

    [Required, Description("Object name in the configured OpenShift namespace.")]
    public string? Name { get; set; }

    [Required, Description("JSON Merge Patch object as a string. Arrays are replaced in full and null removes a field. Example: {\"data\":{\"mode\":\"test\"}}.")]
    public string? MergePatch { get; set; }

    /// <summary>Reject malformed resource paths and empty or non-object patches before contacting the cluster.</summary>
    public static ValidationResult? ValidatePatch(OsPatchObjectAndRestartConfig config)
    {
        if (config.ApplicationLabels is not { Length: > 0 } || config.ApplicationLabels.Any(string.IsNullOrWhiteSpace))
            return new ValidationResult("ApplicationLabels requires at least one non-blank selector.");
        return config.ValidateResource();
    }

    private ValidationResult? ValidateResource()
    {
        foreach (var segment in new[] { Group ?? "core", Version, Resource, Name, Openshift?.Namespace })
            if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ||
                segment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '.'))
                return new ValidationResult("Supply a valid API group, version, resource, namespace and object name.");

        try
        {
            using var patch = JsonDocument.Parse(MergePatch ?? "");
            if (patch.RootElement.ValueKind == JsonValueKind.Object && patch.RootElement.EnumerateObject().Any())
                return ValidationResult.Success;
        }
        catch (JsonException)
        {
            return new ValidationResult("MergePatch must be valid JSON.");
        }
        return new ValidationResult("MergePatch must be a non-empty JSON object.");
    }
}
