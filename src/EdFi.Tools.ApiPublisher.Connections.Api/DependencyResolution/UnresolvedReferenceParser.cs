// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Net;
using System.Text.RegularExpressions;
using EdFi.Tools.ApiPublisher.Core.Helpers;
using Newtonsoft.Json.Linq;

namespace EdFi.Tools.ApiPublisher.Connections.Api.DependencyResolution;

/// <summary>
/// What a target response says about a reference to an item that does not exist on the target.
/// </summary>
/// <param name="IsUnresolvedReference">Whether the response reports an unresolved reference.</param>
/// <param name="ReferencedResourceName">
/// The name of the referenced resource (e.g. "Student"), or null when the target does not name it.
/// </param>
public readonly record struct UnresolvedReference(bool IsUnresolvedReference, string ReferencedResourceName);

/// <summary>
/// Reads an unresolved-reference failure from a target POST response, in the formats the ODS/API versions use.
/// </summary>
public static class UnresolvedReferenceParser
{
    // ODS/API 7.2+ problem details type for a reference to an item that does not exist on the target
    private const string UnresolvedReferenceProblemType = "urn:ed-fi:api:data-conflict:unresolved-reference";

    // ODS/API 5.x to 7.0: 400 with a "message" containing "Student reference could not be resolved."
    // ODS/API 6.x to 7.1: 409 with a "message" of "Access to the resource item could not be authorized because
    // the 'Student' was not found." (relationship-based authorization in 6.x and 7.0, validation in 7.1)
    // ODS/API 7.2 and later: 409 with a "detail" of "The referenced 'Student' item does not exist."
    // (see EDFI-2957)
    // Names are bounded so that an unexpected body with a very long word cannot run up to the timeout.
    private static readonly Regex UnresolvedReferenceRegex = new(
        @"\b(?<ReferencedResourceName>\w{1,128}) reference could not be resolved\."
            + @"|because the '(?<ReferencedResourceName>\w{1,128})' was not found\."
            + @"|The referenced '(?<ReferencedResourceName>\w{1,128})' item does not exist\.",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Whether a response with this status can report an unresolved reference (400 on ODS/API 5.x to 7.0, 409
    /// on later versions).
    /// </summary>
    public static bool IsUnresolvedReferenceStatus(HttpStatusCode statusCode)
        => statusCode == HttpStatusCode.BadRequest || statusCode == HttpStatusCode.Conflict;

    /// <summary>
    /// Reads an unresolved-reference failure from a target response body, in any of the formats above. Both
    /// "message" and "detail" are checked, so a body that carries both still matches.
    /// </summary>
    public static UnresolvedReference Parse(string responseContent)
    {
        if (string.IsNullOrWhiteSpace(responseContent))
        {
            return default;
        }

        JObject body;

        try
        {
            body = JObject.Parse(responseContent, JsonHelpers.NoLineInfoLoadSettings);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            // Unable to parse response, unable to automatically recover
            return default;
        }

        foreach (string propertyName in new[] { "message", "detail" })
        {
            if (body[propertyName] is JValue { Type: JTokenType.String } text)
            {
                Match match;

                try
                {
                    match = UnresolvedReferenceRegex.Match(text.Value<string>());
                }
                catch (RegexMatchTimeoutException)
                {
                    // Not a response the target is known to send; treat it as no match
                    continue;
                }

                if (match.Success)
                {
                    return new UnresolvedReference(true, match.Groups["ReferencedResourceName"].Value);
                }
            }
        }

        bool hasUnresolvedReferenceType = body["type"] is JValue { Type: JTokenType.String } type
            && string.Equals(type.Value<string>(), UnresolvedReferenceProblemType, StringComparison.Ordinal);

        return new UnresolvedReference(hasUnresolvedReferenceType, null);
    }
}
