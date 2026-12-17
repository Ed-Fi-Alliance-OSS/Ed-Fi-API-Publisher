// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Net;
using EdFi.Tools.ApiPublisher.Core.Extensions;
using Newtonsoft.Json.Linq;
using Serilog;
using Serilog.Events;

namespace EdFi.Tools.ApiPublisher.Connections.Api.DependencyResolution;

/// <summary>
/// Decides whether an item that a target POST reports as missing should be retrieved from the source and posted
/// to the target, so that the POST can be retried.
/// </summary>
public sealed class MissingDependencyResolver
{
    private readonly ILogger _logger;

    // Dependency resources (e.g. "/ed-fi/students") that may be retrieved, by the resource whose POST needs them
    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>> _dependencyResourceUrlsByResourceUrl;

    // Every dependency resource configured for any resource
    private readonly HashSet<string> _configuredDependencyResourceUrls;

    // Resources the source connection excludes with "excludeOnly"
    private readonly IReadOnlySet<string> _excludedResourceUrls;

    // Recovery warnings already reported at Warning level, shared for the whole run
    private readonly ConcurrentDictionary<string, byte> _warningIssuedByKey;

    /// <param name="dependencyResourceUrlsByResourceUrl">
    /// The dependency resources that may be retrieved, by the resource whose POST needs them. Keys are compared
    /// case-insensitively.
    /// </param>
    /// <param name="excludedResourceUrls">Resources the operator chose not to publish ("excludeOnly").</param>
    /// <param name="warningIssuedByKey">Recovery warnings already reported, shared across resources.</param>
    /// <param name="logger">The logger to report with.</param>
    public MissingDependencyResolver(
        IReadOnlyDictionary<string, IReadOnlySet<string>> dependencyResourceUrlsByResourceUrl,
        IReadOnlySet<string> excludedResourceUrls,
        ConcurrentDictionary<string, byte> warningIssuedByKey,
        ILogger logger)
    {
        _dependencyResourceUrlsByResourceUrl = new Dictionary<string, IReadOnlySet<string>>(
            dependencyResourceUrlsByResourceUrl,
            StringComparer.OrdinalIgnoreCase);

        _configuredDependencyResourceUrls = new HashSet<string>(
            dependencyResourceUrlsByResourceUrl.Values.SelectMany(v => v),
            StringComparer.OrdinalIgnoreCase);

        _excludedResourceUrls = excludedResourceUrls;
        _warningIssuedByKey = warningIssuedByKey;
        _logger = logger;
    }

    /// <summary>
    /// Whether a failed POST should be retried because it reports a named unresolved reference on a resource
    /// configured for recovery. It does not repeat the checks of <see cref="TryResolve" /> (link, configured
    /// dependency, excludeOnly): an unresolved reference that is not retrieved is retried as before.
    /// </summary>
    public bool IsUnresolvedReferenceOfConfiguredResource(HttpStatusCode statusCode, string resourceUrl, Func<string> readResponseContent)
    {
        return UnresolvedReferenceParser.IsUnresolvedReferenceStatus(statusCode)
            && _dependencyResourceUrlsByResourceUrl.ContainsKey(resourceUrl)
            && UnresolvedReferenceParser.Parse(readResponseContent()).ReferencedResourceName != null;
    }

    /// <summary>
    /// Whether a POST of this resource with this status may need a missing dependency, before reading the body.
    /// </summary>
    public bool MayHaveMissingDependency(HttpStatusCode statusCode, string resourceUrl)
    {
        return UnresolvedReferenceParser.IsUnresolvedReferenceStatus(statusCode)
            && _dependencyResourceUrlsByResourceUrl.ContainsKey(resourceUrl);
    }

    /// <summary>
    /// Identifies the missing dependency to retrieve from the source, or explains (in the log) why there is none.
    /// </summary>
    /// <param name="resourceUrl">The resource whose POST failed (e.g. "/ed-fi/studentSchoolAssociations").</param>
    /// <param name="sourceId">The source id of the item whose POST failed, for the log.</param>
    /// <param name="item">The item that was posted, which holds the references and their links.</param>
    /// <param name="responseContent">The body of the failed POST response.</param>
    /// <returns>The missing dependency to retrieve, or null.</returns>
    public MissingDependencyDetails TryResolve(string resourceUrl, string sourceId, JObject item, string responseContent)
    {
        var (isUnresolvedReference, referencedResourceName) = UnresolvedReferenceParser.Parse(responseContent);

        if (!isUnresolvedReference)
        {
            return null;
        }

        if (referencedResourceName == null)
        {
            // ODS/API 7.2+ answers "A referenced item does not exist." when it cannot map the failed
            // constraint to a resource
            LogWarningOnce(
                $"unnamed:{resourceUrl}",
                "{ResourceUrl} (source id: {Id}): The target reported an unresolved reference without naming the referenced resource, so the missing item cannot be retrieved from the source. (Reported once per resource.)",
                resourceUrl,
                sourceId);

            return null;
        }

        // The reference property is inferred from the resource name in the message. This is a bit fragile,
        // but there is no other choice here. ODS/API 7.2+ on SQL Server names the referenced table and on
        // PostgreSQL the referenced entity; both give "Student", "Staff", "Contact" or "Parent" for the
        // person resources, which are the only ones the check below lets through with the default
        // configuration.
        string referenceName = referencedResourceName.ToCamelCase() + "Reference";

        // Get the missing reference's source URL
        string dependencyItemUrl = item.SelectToken($"{referenceName}.link.href")?.Value<string>();

        if (dependencyItemUrl == null)
        {
            LogWarningOnce(
                $"href:{resourceUrl}:{referenceName}",
                "{ResourceUrl} (source id: {Id}): Unable to extract href to '{ReferenceName}' from JSON body for obtaining missing dependency. The source must include links in its responses (FeatureManagement:ResourceLinks in ODS/API). (Reported once per resource.)",
                resourceUrl,
                sourceId,
                referenceName);

            return null;
        }

        // URL is expected to end with "/{schema}/{resource}/{id}"
        var parts = dependencyItemUrl.Split('/');

        if (parts.Length < 3)
        {
            _logger.Warning("{ResourceUrl} (source id: {Id}): Unable to identify missing dependency resource URL from the supplied dependency item URL '{DependencyItemUrl}'.",
                resourceUrl, sourceId, dependencyItemUrl);

            return null;
        }

        string dependencyResourceUrl = $"/{parts[^3]}/{parts[^2]}";

        // Only the resources configured as a "path" in authorization failure handling (students, staffs and
        // contacts by default) are fetched. ODS/API 7.2+ reports any missing reference this way, for example
        // a school behind an educationOrganizationReference ("The referenced 'EducationOrganization' item
        // does not exist."), and those are left to the normal retry.
        if (!_configuredDependencyResourceUrls.Contains(dependencyResourceUrl))
        {
            if (_logger.IsEnabled(LogEventLevel.Debug))
            {
                _logger.Debug("{ResourceUrl} (source id: {Id}): Missing '{ReferencedResourceName}' reference was not retrieved from the source because '{DependencyResourceUrl}' is not configured in 'authorizationFailureHandling'.",
                    resourceUrl, sourceId, referencedResourceName, dependencyResourceUrl);
            }

            return null;
        }

        // The operator chose not to publish this resource
        if (_excludedResourceUrls.Contains(dependencyResourceUrl))
        {
            LogWarningOnce(
                $"excluded:{dependencyResourceUrl}",
                "{ResourceUrl} (source id: {Id}): Missing '{ReferencedResourceName}' reference was not retrieved from the source because '{DependencyResourceUrl}' is excluded with 'excludeOnly'. (Reported once per resource.)",
                resourceUrl,
                sourceId,
                referencedResourceName,
                dependencyResourceUrl);

            return null;
        }

        return new MissingDependencyDetails
        {
            DependentResourceUrl = resourceUrl,
            DependentSourceId = sourceId,
            DependencyResourceUrl = dependencyResourceUrl,
            ReferenceName = referenceName,
            ReferencedResourceName = referencedResourceName,
            SourceDependencyItemUrl = dependencyItemUrl,
        };
    }

    private void LogWarningOnce(string key, string messageTemplate, params object[] propertyValues)
    {
        // Each POST attempt of each item gets here, so only the first occurrence is a Warning
        if (_warningIssuedByKey.TryAdd(key, 0))
        {
            _logger.Warning(messageTemplate, propertyValues);
        }
        else if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(messageTemplate, propertyValues);
        }
    }
}

/// <summary>
/// Contains details about a missing dependency.
/// </summary>
public sealed record MissingDependencyDetails
{
    /// <summary>
    /// The relative resource URL of the resource being processed for which a missing dependency was identified.
    /// </summary>
    public string DependentResourceUrl { get; init; }

    /// <summary>
    /// The source id of the item whose POST needs the missing dependency.
    /// </summary>
    public string DependentSourceId { get; init; }

    /// <summary>
    /// The property name of the reference which is the missing dependency.
    /// </summary>
    public string ReferenceName { get; init; }

    /// <summary>
    /// The name of the referenced resource.
    /// </summary>
    public string ReferencedResourceName { get; init; }

    /// <summary>
    /// The URL of the source item that is missing on the target.
    /// </summary>
    public string SourceDependencyItemUrl { get; init; }

    /// <summary>
    /// The relative resource URL of the resource that represents the dependency.
    /// </summary>
    public string DependencyResourceUrl { get; init; }
}
