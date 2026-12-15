using k8s.Models;
using Microsoft.IdentityModel.Tokens;
using QaaS.Common.Probes.ConfigurationObjects.Os;

namespace QaaS.Common.Probes.Extensions;

public static class ReplicaSetUpdateExtensions
{
    private const string Cpu = "cpu", Memory = "memory";
    private const string LastMutationAnnotation = "qaas.smoketeam.io/last-mutation-id";

    private static string? GetQuantity(IDictionary<string, ResourceQuantity>? resources, string key)
    {
        if (resources == null || !resources.TryGetValue(key, out var resourceQuantity))
            return null;
        return resourceQuantity.ToString();
    }

    private static V1Container GetContainerFromTemplate(V1PodTemplateSpec template, string containerName,
        string replicaSetName)
    {
        var containersList = template.Spec.Containers;
        var container = containersList.FirstOrDefault(container => container.Name == containerName) ??
                        throw new InvalidOperationException(
                            $"Container {containerName} not found in {replicaSetName} replicaSet's containers");
        return container;
    }

    /// <summary>
    /// Updates replicaset's template's resources
    /// </summary>
    /// <param name="template">The replicaset's template</param>
    /// <param name="containerName">The name of the container to update its resources</param>
    /// <param name="replicaSetName">The replicaset's name</param>
    /// <param name="desiredResources">The resources to update the replicaset with</param>
    /// <returns></returns>
    /// <exception cref="InvalidOperationException">If can't find the given container in the given template</exception>
    public static V1PodTemplateSpec UpdateReplicaSetResources(this V1PodTemplateSpec template, string containerName,
        string replicaSetName, Resources? desiredResources)
    {
        var container = GetContainerFromTemplate(template, containerName, replicaSetName);
        var containerResources = container.Resources;

        // Overrides replicaSet based on configuration
        var newLimits = new Dictionary<string, ResourceQuantity>();
        var newRequests = new Dictionary<string, ResourceQuantity>();
        var cpuLimit = desiredResources?.Limits?.Cpu ??
                       GetQuantity(containerResources?.Limits, Cpu);
        var memoryLimit = desiredResources?.Limits?.Memory ??
                          GetQuantity(containerResources?.Limits, Memory);
        var cpuRequests = desiredResources?.Requests?.Cpu ??
                          GetQuantity(containerResources?.Requests, Cpu);
        var memoryRequests = desiredResources?.Requests?.Memory ??
                             GetQuantity(containerResources?.Requests, Memory);
        if (cpuLimit != null)
            newLimits.Add(Cpu, new ResourceQuantity(cpuLimit));
        if (memoryLimit != null)
            newLimits.Add(Memory, new ResourceQuantity(memoryLimit));
        if (cpuRequests != null)
            newRequests.Add(Cpu, new ResourceQuantity(cpuRequests));
        if (memoryRequests != null)
            newRequests.Add(Memory, new ResourceQuantity(memoryRequests));

        container.Resources = new V1ResourceRequirements
        {
            Limits = newLimits,
            Requests = newRequests
        };
        return template;
    }

    public static V1PodTemplateSpec UpdateReplicaSetImage(this V1PodTemplateSpec template, string containerName,
        string replicaSetName,
        string desiredImage)
    {
        var container = GetContainerFromTemplate(template, containerName, replicaSetName);
        container.Image = desiredImage;
        return template;
    }

    /// <summary>
    /// Changes replica sets containers envVar.
    /// Changes all containers envVar if no specific container to change is specified.
    /// If containerToChange is specified then its the only container that is changed.
    /// </summary>
    /// <param name="containers"> The containers of the replicaset </param>
    /// <param name="envVarsToUpdate"> The envVars you wish to change key - envVar name, value - the new value </param>
    /// <param name="envVarsToRemove"> The envVars you wish to remove </param>
    /// <param name="containerToChange"> Specifies the name of the specific container youd like to update,
    ///                                     if you dont wish to update the entire replicaset </param>
    /// <exception cref="ArgumentException"> Is thrown if the containerToChange does not exist </exception>
    public static void ChangeReplicaSetEnvVars(IList<V1Container> containers,
        Dictionary<string, string?> envVarsToUpdate,
        IList<string> envVarsToRemove, string? containerToChange)
    {
        // if the user configured a specific container to change
        if (containerToChange != null)
        {
            var container = containers.FirstOrDefault(c => c.Name.Equals(containerToChange)) ??
                            throw new ArgumentException($"Could not find a container named '{containerToChange}'");
            ChangeContainerEnvVars(container, envVarsToUpdate, envVarsToRemove);
        }
        else
            foreach (var container in containers)
                ChangeContainerEnvVars(container, envVarsToUpdate, envVarsToRemove);
    }

    private static void ChangeContainerEnvVars(V1Container container, Dictionary<string, string?> envVarsToUpdate,
        IList<string> envVarsToRemove)
    {
        var envDict = container.Env == null ? [] : container.Env.ToDictionary(e => e.Name, e => e);

        foreach (var desiredEnvVar in envVarsToUpdate)
        {
            envDict[desiredEnvVar.Key] = new V1EnvVar { Name = desiredEnvVar.Key, Value = desiredEnvVar.Value };
        }

        foreach (var envVarToRemove in envVarsToRemove)
        {
            if (!envDict.Remove(envVarToRemove))
                throw new ArgumentException($"Could not find an env var named '{envVarToRemove}'");
        }

        container.Env = envDict.Values.ToList();
    }

    public static void RestoreReplicaSetEnvVars(IList<V1Container> containers,
        IReadOnlyDictionary<string, Dictionary<string, string?>> containerEnvVars)
    {
        foreach (var containerSnapshot in containerEnvVars)
        {
            var container = containers.FirstOrDefault(existingContainer => existingContainer.Name == containerSnapshot.Key)
                            ?? throw new ArgumentException($"Could not find a container named '{containerSnapshot.Key}'");

            container.Env = containerSnapshot.Value
                .Select(environmentVariable => new V1EnvVar
                {
                    Name = environmentVariable.Key,
                    Value = environmentVariable.Value
                })
                .ToList();
        }
    }

    internal static string? MutationId(this V1ObjectMeta? metadata) =>
        metadata?.Annotations?.TryGetValue(LastMutationAnnotation, out var id) == true ? id : null;

    public static V1PodTemplateSpec TouchReplicaSetTemplate(this V1PodTemplateSpec template)
    {
        template.Metadata ??= new V1ObjectMeta();
        template.Metadata.Annotations ??= new Dictionary<string, string>();
        template.Metadata.Annotations[LastMutationAnnotation] = Guid.NewGuid().ToString("N");
        return template;
    }

    internal static object? CaptureEnvironment(IList<V1Container> containers, string? containerName)
    {
        var targetContainers = string.IsNullOrWhiteSpace(containerName)
            ? containers.ToArray()
            : containers.Where(container => container.Name == containerName).ToArray();
        if (targetContainers.Length == 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(containerName) && targetContainers.Length > 1)
        {
            return new
            {
                ContainerEnvVarsToUpdate = targetContainers.ToDictionary(container => container.Name,
                    container => (container.Env ?? [])
                        .ToDictionary(environmentVariable => environmentVariable.Name,
                            environmentVariable => environmentVariable.Value)),
                EnvVarsToRemove = Array.Empty<string>()
            };
        }

        var targetContainer = targetContainers[0];
        return new
        {
            ContainerName = targetContainer.Name,
            EnvVarsToUpdate = (targetContainer.Env ?? [])
                .ToDictionary(environmentVariable => environmentVariable.Name,
                    environmentVariable => environmentVariable.Value),
            EnvVarsToRemove = Array.Empty<string>()
        };
    }

    internal static void UpdateEnvironment(this V1PodTemplateSpec template, OsChangeEnvVarsConfig config)
    {
        if (config.ContainerEnvVarsToUpdate is { Count: > 0 })
        {
            RestoreReplicaSetEnvVars(template.Spec.Containers,
                config.ContainerEnvVarsToUpdate);
        }
        else
        {
            ChangeReplicaSetEnvVars(
                template.Spec.Containers, config.EnvVarsToUpdate, config.EnvVarsToRemove,
                config.ContainerName);
        }
        template.TouchReplicaSetTemplate();
    }

    internal static object? CaptureImage(this V1PodTemplateSpec template, string? containerName)
    {
        var container = template.Spec.Containers
            .SingleOrDefault(existingContainer => existingContainer.Name == containerName);
        return container == null
            ? null
            : new
            {
                ContainerName = container.Name,
                DesiredImage = container.Image
            };
    }

    internal static object? CaptureResources(this V1PodTemplateSpec template, string? containerName)
    {
        var container = template.Spec.Containers
            .SingleOrDefault(existingContainer => existingContainer.Name == containerName);
        return container == null
            ? null
            : new
            {
                ContainerName = container.Name,
                DesiredResources = ToConfigurationResources(container.Resources)
            };
    }

    private static Resources ToConfigurationResources(V1ResourceRequirements? resourceRequirements)
    {
        return new Resources
        {
            Limits = ToResourceUnit(resourceRequirements?.Limits),
            Requests = ToResourceUnit(resourceRequirements?.Requests)
        };
    }

    private static ResourceUnit? ToResourceUnit(IDictionary<string, ResourceQuantity>? resourceDictionary)
    {
        if (resourceDictionary == null || resourceDictionary.Count == 0)
        {
            return null;
        }

        return new ResourceUnit
        {
            Cpu = GetQuantity(resourceDictionary, Cpu),
            Memory = GetQuantity(resourceDictionary, Memory)
        };
    }
}
