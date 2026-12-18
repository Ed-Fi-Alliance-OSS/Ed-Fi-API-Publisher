// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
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

    // Resources the source connection excludes with "excludeOnly"
    private readonly IReadOnlySet<string> _excludedResourceUrls;

    // A path segment of an Ed-Fi resource item URL: a schema, a resource collection or a resource id
    private static readonly Regex ResourcePathSegmentRegex = new(
        "^[A-Za-z0-9-]{1,128}$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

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
    /// Identifies the missing dependency to retrieve from the source, or why there is none.
    /// </summary>
    /// <param name="resourceUrl">The resource whose POST failed (e.g. "/ed-fi/studentSchoolAssociations").</param>
    /// <param name="sourceId">The source id of the item whose POST failed, for the log.</param>
    /// <param name="item">The item that was posted, which holds the references and their links.</param>
    /// <param name="responseContent">The body of the failed POST response.</param>
    /// <returns>
    /// The missing dependency to retrieve; or, for an unresolved reference that is not retrieved, why not; or
    /// <see cref="MissingDependencyResolution.None" /> when the response is not an unresolved reference.
    /// </returns>
    public MissingDependencyResolution TryResolve(string resourceUrl, string sourceId, JObject item, string responseContent)
    {
        var (isUnresolvedReference, referencedResourceName) = UnresolvedReferenceParser.Parse(responseContent);

        if (!isUnresolvedReference)
        {
            return MissingDependencyResolution.None;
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

            return MissingDependencyResolution.NotRecovered(null, "the target did not name the referenced resource");
        }

        // The reference property is inferred from the resource name in the message. This is a bit fragile,
        // but there is no other choice here. ODS/API 7.2+ on SQL Server names the referenced table and on
        // PostgreSQL the referenced entity; both give "Student", "Staff", "Contact" or "Parent" for the
        // person resources, which are the only ones the check below lets through with the default
        // configuration.
        string referenceName = referencedResourceName.ToCamelCase() + "Reference";

        // Get the missing reference's source URL
        string dependencyItemHref = item.SelectToken($"{referenceName}.link.href")?.Value<string>();

        if (dependencyItemHref == null)
        {
            LogWarningOnce(
                $"href:{resourceUrl}:{referenceName}",
                "{ResourceUrl} (source id: {Id}): Unable to extract href to '{ReferenceName}' from JSON body for obtaining missing dependency. The source must include links in its responses (FeatureManagement:ResourceLinks in ODS/API). (Reported once per resource.)",
                resourceUrl,
                sourceId,
                referenceName);

            return MissingDependencyResolution.NotRecovered(
                referencedResourceName,
                $"the item has no link for '{referenceName}' (the source must include links in its responses)");
        }

        // The link is expected to end with "/{schema}/{resource}/{id}". Only those segments are used, so the
        // GET goes to the source's own data segment whatever else the link holds.
        var parts = dependencyItemHref.Split('/');

        if (parts.Length < 3 || !parts[^3..].All(ResourcePathSegmentRegex.IsMatch))
        {
            _logger.Warning("{ResourceUrl} (source id: {Id}): Unable to identify missing dependency resource URL from the supplied dependency item URL '{DependencyItemUrl}'.",
                resourceUrl, sourceId, dependencyItemHref);

            return MissingDependencyResolution.NotRecovered(
                referencedResourceName,
                $"its link '{dependencyItemHref}' is not a resource item URL");
        }

        string dependencyResourceUrl = $"/{parts[^3]}/{parts[^2]}";

        // Only the dependencies configured for this resource are fetched: the "path" of the authorization
        // failure handling entry it is a prerequisite of (students, staffs and contacts by default), and its
        // "dependencyPaths" in missing reference recovery. ODS/API 7.2+ reports any missing reference this way,
        // for example a school behind an educationOrganizationReference ("The referenced
        // 'EducationOrganization' item does not exist."), and those are left to the normal retry.
        if (!_dependencyResourceUrlsByResourceUrl.TryGetValue(resourceUrl, out var allowedDependencyResourceUrls)
            || !allowedDependencyResourceUrls.Contains(dependencyResourceUrl))
        {
            if (_logger.IsEnabled(LogEventLevel.Debug))
            {
                _logger.Debug("{ResourceUrl} (source id: {Id}): Missing '{ReferencedResourceName}' reference was not retrieved from the source because '{DependencyResourceUrl}' is not configured for this resource in 'authorizationFailureHandling' or 'missingReferenceRecovery'.",
                    resourceUrl, sourceId, referencedResourceName, dependencyResourceUrl);
            }

            return MissingDependencyResolution.NotRecovered(
                referencedResourceName,
                $"'{dependencyResourceUrl}' is not configured for {resourceUrl} in 'authorizationFailureHandling' or 'missingReferenceRecovery'");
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

            return MissingDependencyResolution.NotRecovered(
                referencedResourceName,
                $"'{dependencyResourceUrl}' is excluded with 'excludeOnly'");
        }

        return new MissingDependencyResolution(
            new MissingDependencyDetails
            {
                DependentResourceUrl = resourceUrl,
                DependentSourceId = sourceId,
                DependencyResourceUrl = dependencyResourceUrl,
                ReferenceName = referenceName,
                ReferencedResourceName = referencedResourceName,
                SourceDependencyItemUrl = $"{dependencyResourceUrl}/{parts[^1]}",
            },
            referencedResourceName,
            null);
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
/// The outcome of <see cref="MissingDependencyResolver.TryResolve" /> for a failed POST.
/// </summary>
/// <param name="Details">The missing dependency to retrieve, or null.</param>
/// <param name="ReferencedResourceName">The resource the target named as missing, or null.</param>
/// <param name="NotRecoveredReason">Why an unresolved reference is not retrieved from the source, or null.</param>
public readonly record struct MissingDependencyResolution(
    MissingDependencyDetails Details,
    string ReferencedResourceName,
    string NotRecoveredReason)
{
    /// <summary>The response does not report an unresolved reference.</summary>
    public static MissingDependencyResolution None => default;

    /// <summary>An unresolved reference that is not retrieved from the source, and why.</summary>
    public static MissingDependencyResolution NotRecovered(string referencedResourceName, string reason)
        => new(null, referencedResourceName, reason);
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
    /// The source URL of the item that is missing on the target ("/{schema}/{resource}/{id}").
    /// </summary>
    public string SourceDependencyItemUrl { get; init; }

    /// <summary>
    /// The relative resource URL of the resource that represents the dependency.
    /// </summary>
    public string DependencyResourceUrl { get; init; }
}
