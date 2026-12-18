// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks.Dataflow;
using EdFi.Tools.ApiPublisher.Connections.Api.ApiClientManagement;
using EdFi.Tools.ApiPublisher.Connections.Api.Configuration;
using EdFi.Tools.ApiPublisher.Connections.Api.DependencyResolution;
using EdFi.Tools.ApiPublisher.Connections.Api.Helpers;
using EdFi.Tools.ApiPublisher.Connections.Api.Processing.Target.Messages;
using EdFi.Tools.ApiPublisher.Core.Capabilities;
using EdFi.Tools.ApiPublisher.Core.Configuration;
using EdFi.Tools.ApiPublisher.Core.Extensions;
using EdFi.Tools.ApiPublisher.Core.Helpers;
using EdFi.Tools.ApiPublisher.Core.Metadata;
using EdFi.Tools.ApiPublisher.Core.Processing;
using EdFi.Tools.ApiPublisher.Core.Processing.Blocks;
using EdFi.Tools.ApiPublisher.Core.Processing.Messages;
using EdFi.Tools.ApiPublisher.Core.Processing.RunState;
using Jering.Javascript.NodeJS;
using Newtonsoft.Json.Linq;
using Polly;
using Polly.Contrib.WaitAndRetry;
using Polly.RateLimit;
using Serilog;
using Serilog.Events;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace EdFi.Tools.ApiPublisher.Connections.Api.Processing.Target.Blocks
{
    public class PostResourceProcessingBlocksFactory : IProcessingBlocksFactory<PostItemMessage>
    {
        private readonly ILogger _logger = Log.ForContext(typeof(PostResourceProcessingBlocksFactory));
        private readonly INodeJSService _nodeJsService;
        private readonly ITargetEdFiApiClientProvider _targetEdFiApiClientProvider;
        private readonly ISourceConnectionDetails _sourceConnectionDetails;
        private readonly ISourceCapabilities _sourceCapabilities;
        private readonly ISourceResourceItemProvider _sourceResourceItemProvider;
        private readonly IRunSummaryCollector _runSummaryCollector;
        private readonly IPageCheckpointCoordinator _pageCheckpointCoordinator;
        private readonly IRateLimiting<HttpResponseMessage> _rateLimiter;

        // Dependency resources for which a deferred (Forbidden) dependency post has already been reported at Warning level
        private readonly ConcurrentDictionary<string, byte> _dependencyDeferralWarnedByResourceUrl = new();

        // Missing-dependency recovery warnings already reported at Warning level (see MissingDependencyResolver)
        private readonly ConcurrentDictionary<string, byte> _recoveryWarningIssuedByKey = new();

        // Why the recovery of a missing item failed, by the item's source URL. A failed recovery is not repeated
        // on the retries of the item that needs it, nor for other items that reference the same missing item.
        private readonly ConcurrentDictionary<string, string> _recoveryFailureReasonBySourceItemUrl = new(StringComparer.Ordinal);

        // Resources the source connection excludes with "excludeOnly": a missing reference to one of them is not
        // retrieved from the source and posted to the target
        private readonly HashSet<string> _excludeOnlyResourcePaths;

        public PostResourceProcessingBlocksFactory(
            INodeJSService nodeJsService,
            ITargetEdFiApiClientProvider targetEdFiApiClientProvider,
            ISourceConnectionDetails sourceConnectionDetails,
            ISourceCapabilities sourceCapabilities,
            ISourceResourceItemProvider sourceResourceItemProvider,
            IRunSummaryCollector runSummaryCollector,
            IPageCheckpointCoordinator pageCheckpointCoordinator,
            IRateLimiting<HttpResponseMessage> rateLimiter = null
        )
        {
            _runSummaryCollector = runSummaryCollector;
            _pageCheckpointCoordinator = pageCheckpointCoordinator;
            _nodeJsService = nodeJsService;
            _targetEdFiApiClientProvider = targetEdFiApiClientProvider;
            _sourceConnectionDetails = sourceConnectionDetails;
            _sourceCapabilities = sourceCapabilities;
            _sourceResourceItemProvider = sourceResourceItemProvider;
            _rateLimiter = rateLimiter;

            _excludeOnlyResourcePaths = new HashSet<string>(
                ResourcePathHelper.ParseResourcesCsvToResourcePathArray(sourceConnectionDetails?.ExcludeOnly),
                StringComparer.OrdinalIgnoreCase);

            // Ensure that the API connections are configured correctly with regards to Profiles
            // If we have no Profile applied to the target... ensure that the source also has no profile specified (to prevent accidental data loss on POST)
            if (string.IsNullOrEmpty(targetEdFiApiClientProvider.GetApiClient().ConnectionDetails.ProfileName)

                // If the source is an API
                && (sourceConnectionDetails is ApiConnectionDetails sourceApiConnectionDetails)

                // If the source API is not using a Profile, prevent processing by throwing an exception
                && (!string.IsNullOrEmpty(sourceApiConnectionDetails.ProfileName)))
            {
                throw new Exception(
                    "The source API connection has a ProfileName specified, but the target API connection does not. POST requests against a target API without the Profile-based context of the source data can lead to accidental data loss.");
            }
        }

        public (ITargetBlock<PostItemMessage>, ISourceBlock<ErrorItemMessage>) CreateProcessingBlocks(
            CreateBlocksRequest createBlocksRequest)
        {
            var knownUnremediatedRequests = new ConcurrentDictionary<(string resourceUrl, HttpStatusCode statusCode), byte>();

            var options = createBlocksRequest.Options;

            var targetEdFiApiClient = _targetEdFiApiClientProvider.GetApiClient();

            var javaScriptModuleFactory = createBlocksRequest.JavaScriptModuleFactory;

            var ignoredResourceByUrl = new ConcurrentDictionary<string, bool>();

            // An update prerequisite (e.g. "/ed-fi/studentSchoolAssociations") may retrieve the resource it is a
            // prerequisite of (e.g. "/ed-fi/students") from the source when the target reports it missing, and so
            // may any resource configured in "missingReferenceRecovery" for its dependency paths
            var dependencyResourceUrlsByResourceUrl = (createBlocksRequest.AuthorizationFailureHandling ?? Array.Empty<AuthorizationFailureHandling>())
                .SelectMany(
                    h => (h.UpdatePrerequisitePaths ?? Array.Empty<string>()).Select(
                        prerequisite => (ResourceUrl: prerequisite, DependencyResourceUrl: h.Path)))
                .Concat(
                    (createBlocksRequest.MissingReferenceRecovery ?? Array.Empty<MissingReferenceRecovery>())
                        .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Path))
                        .SelectMany(
                            r => (r.DependencyPaths ?? Array.Empty<string>()).Select(
                                dependency => (ResourceUrl: r.Path, DependencyResourceUrl: dependency))))
                .Where(x => !string.IsNullOrWhiteSpace(x.DependencyResourceUrl))
                .GroupBy(x => x.ResourceUrl, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlySet<string>)new HashSet<string>(
                        g.Select(x => x.DependencyResourceUrl),
                        StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase);

            var missingDependencyResolver = new MissingDependencyResolver(
                dependencyResourceUrlsByResourceUrl,
                _excludeOnlyResourcePaths,
                _recoveryWarningIssuedByKey,
                _logger);

            var authorizationRetryPipelineResourcePaths = createBlocksRequest.AuthorizationRetryPipelineResourcePaths;

            var postResourceBlock = new TransformManyBlock<PostItemMessage, ErrorItemMessage>(
                HandleAndReportOutcomeAsync,
                new ExecutionDataflowBlockOptions
                {
                    MaxDegreeOfParallelism = options.MaxDegreeOfParallelismForPostResourceItem,

                    // Bound the input buffer so a slow target exerts backpressure on source page streaming
                    // instead of buffering parsed source items in memory without limit (see APIPUB-112).
                    // This applies to authorization-retry ("#Retry") pipelines too: since APIPUB-133 they are
                    // fed exclusively by their own page streaming (no synchronous Post feed remains).
                    BoundedCapacity = options.ResolvedProcessingBlockBoundedCapacity,
                });

            return (postResourceBlock, postResourceBlock);

            // Every terminal outcome for a document leaves through HandlePostItemMessage, so this is the one
            // place a checkpoint can learn that the document is done with, and whether the target took it.
            // A document whose handling threw is lost as surely as one the target rejected. One that never
            // gets here at all leaves its page short and stops that partition's mark, which is exactly what
            // a run killed mid-flight should do. See APIPUB-142.
            async Task<IEnumerable<ErrorItemMessage>> HandleAndReportOutcomeAsync(PostItemMessage msg)
            {
                IEnumerable<ErrorItemMessage> errors = null;
                bool handled = false;

                try
                {
                    errors = await HandlePostItemMessage(
                        ignoredResourceByUrl,
                        msg,
                        options,
                        javaScriptModuleFactory,
                        targetEdFiApiClient,
                        knownUnremediatedRequests,
                        missingDependencyResolver,
                        authorizationRetryPipelineResourcePaths,
                        createBlocksRequest.ErrorHandlingBlock);

                    handled = true;

                    return errors;
                }
                finally
                {
                    // Cancellation is counted as loss: HandlePostItemMessage abandons a cancelled POST and
                    // returns no errors, which would otherwise read as a clean outcome and let the page settle
                    // on documents the target never received.
                    _pageCheckpointCoordinator.ItemCompleted(
                        msg.SourcePageReference,
                        lost: !handled || errors?.Any() == true || msg.CancellationToken.IsCancellationRequested);
                }
            }
        }

        private async Task<IEnumerable<ErrorItemMessage>> HandlePostItemMessage(
            ConcurrentDictionary<string, bool> ignoredResourceByUrl,
            PostItemMessage postItemMessage,
            Options options,
            Func<string> javaScriptModuleFactory,
            EdFiApiClient targetEdFiApiClient,
            ConcurrentDictionary<(string resourceUrl, HttpStatusCode statusCode), byte> knownUnremediatedRequests,
            MissingDependencyResolver missingDependencyResolver,
            IReadOnlySet<string> authorizationRetryPipelineResourcePaths,
            ITargetBlock<ErrorItemMessage> errorHandlingBlock,
            MissingDependencyDetails resolvedDependency = null,
            DependencyPostOutcome dependencyPostOutcome = null)
        {
            // Set when this item was retrieved from the source to resolve a missing reference of another item
            bool isDependencyPost = resolvedDependency != null;

            if (ignoredResourceByUrl.ContainsKey(postItemMessage.ResourceUrl))
            {
                dependencyPostOutcome?.NotPublished(
                    $"{postItemMessage.ResourceUrl} is ignored after an authorization failure (treatForbiddenPostAsWarning)");

                // Abandoned by an operator's own choice (treatForbiddenPostAsWarning), so it is not an error,
                // but it is counted so that the run summary cannot report it as published (APIPUB-120).
                _runSummaryCollector.AddSkippedItems(
                    PublishingStage.Upserts,
                    postItemMessage.ResourceUrl,
                    1,
                    SkipReasons.ResourceIgnoredAfterAuthorizationFailure,
                    postItemMessage.IsAuthorizationRetryPass);

                return Enumerable.Empty<ErrorItemMessage>();
            }

            // Item is released (set to null) once a message has been processed so the JObject can be GC'd.
            // Guard against a message re-entering processing after that point rather than letting the
            // block fault on a null dereference (which would abandon the remaining items).
            if (postItemMessage.Item is null)
            {
                _logger.Error(
                    "{ResourceUrl} (source id: {Id}): Source item at {SourcePage}, index {SourceItemIndex} is no longer available for processing and the item cannot be published.",
                    postItemMessage.ResourceUrl, postItemMessage.Id ?? "unknown", postItemMessage.SourcePage ?? "unknown page", postItemMessage.SourceItemIndex);

                return new[]
                {
                    new ErrorItemMessage
                    {
                        Method = HttpMethod.Post.ToString(),
                        ResourceUrl = postItemMessage.ResourceUrl,
                        Id = postItemMessage.Id,
                        SourcePage = postItemMessage.SourcePage,
                        SourceItemIndex = postItemMessage.SourceItemIndex,
                        IsAuthorizationRetryPass = postItemMessage.IsAuthorizationRetryPass,
                    }
                };
            }

            var idToken = postItemMessage.Item["id"];
            string id = idToken.SafeValue();

            // A source item without a valid id cannot be published -- report it as a controlled error
            // rather than letting the processing block fault (which would abandon the remaining items)
            if (string.IsNullOrWhiteSpace(id))
            {
                // Name the shape actually found (the token type is safe to log; its contents are not) and
                // locate the document within the source so the operator can find it without a Debug-level re-run.
                string idProblem = idToken switch
                {
                    null => "has no 'id' property",
                    JValue { Type: JTokenType.Null } => "has a null 'id'",
                    JValue => "has an empty 'id'",
                    _ => $"has an 'id' of JSON type {idToken.Type} (a string was expected)",
                };

                _logger.Error(
                    "{ResourceUrl}: Source item at {SourcePage}, index {SourceItemIndex} {IdProblem} and will not be published.",
                    postItemMessage.ResourceUrl, postItemMessage.SourcePage ?? "unknown page", postItemMessage.SourceItemIndex, idProblem);

                // Unlike an ordinary POST failure, there is no target response to correlate the source
                // payload against, so it is not retained in the error record (avoids logging potentially
                // sensitive source data for a class of error that previously never reached this far).
                // The same applies to the id itself: a scalar reaching this point can only be null, empty or
                // whitespace, but an object or array could carry arbitrary nested source data, so only its
                // token type is recorded -- never its contents.
                var invalidIdError = new ErrorItemMessage
                {
                    Method = HttpMethod.Post.ToString(),
                    ResourceUrl = postItemMessage.ResourceUrl,
                    IsAuthorizationRetryPass = postItemMessage.IsAuthorizationRetryPass,
                    Id = idToken switch
                    {
                        null => null,
                        JValue => idToken.ToString(Newtonsoft.Json.Formatting.None),
                        _ => $"<invalid id: {idToken.Type}>",
                    },
                    Body = null,
                    SourcePage = postItemMessage.SourcePage,
                    SourceItemIndex = postItemMessage.SourceItemIndex,
                };

                postItemMessage.Item = null;

                return new[] { invalidIdError };
            }

            // Preserve the id independently of Item so it remains available for identifying this message
            // after Item has been released by the finally block below (see the Item-is-null guard above).
            postItemMessage.Id = id;

            try
            {
                if (_logger.IsEnabled(LogEventLevel.Debug))
                {
                    _logger.Debug("{ResourceUrl} (source id: {Id}): Processing PostItemMessage (with up to {MaxRetryAttempts} retries).",
                        postItemMessage.ResourceUrl, id, options.MaxRetryAttempts);
                }

                // Remove attributes not usable between API instances
                postItemMessage.Item.Remove("id");
                postItemMessage.Item.Remove("_etag");
                postItemMessage.Item.Remove("_lastModifiedDate");

                // For descriptors, also strip the surrogate id
                if (postItemMessage.ResourceUrl.EndsWith("Descriptors"))
                {
                    string[] descriptorBaseNameSplit = postItemMessage.ResourceUrl.Split('/');
                    string descriptorBaseName = descriptorBaseNameSplit[descriptorBaseNameSplit.Length - 1].TrimEnd('s');
                    string descriptorIdPropertyName = $"{descriptorBaseName}Id";

                    postItemMessage.Item.Remove(descriptorIdPropertyName);
                }

                var delay = Backoff.ExponentialBackoff(
                    TimeSpan.FromMilliseconds(options.RetryStartingDelayMilliseconds),
                    options.MaxRetryAttempts);

                int attempts = 0;

                // Why the recovery of a missing reference failed, reported with the item's final error
                (string ReferencedResourceName, string Reason)? recoveryFailure = null;

                // Rate Limit
                bool isRateLimitingEnabled = options.EnableRateLimit;
                var retryPolicy = Policy.Handle<Exception>(EdFiApiAuthenticationException.IsNotRepresentedBy)
                    .OrResult<HttpResponseMessage>(
                        r =>
                            // Descriptor Conflicts are not to be retried 
                            (r.StatusCode == HttpStatusCode.Conflict
                                && !postItemMessage.ResourceUrl.EndsWith("Descriptors", StringComparison.OrdinalIgnoreCase))
                            || r.StatusCode.IsPotentiallyTransientFailure()
                            // Retried after the missing item has been posted, without depending on the generic
                            // retry of 409 responses
                            || missingDependencyResolver.IsUnresolvedReferenceOfConfiguredResource(
                                r.StatusCode,
                                postItemMessage.ResourceUrl,
                                () => ReadResponseContent(r))
                            || (!r.IsSuccessStatusCode
                                && javaScriptModuleFactory != null
                                && MayHaveRemediation(postItemMessage.ResourceUrl, r.StatusCode)))
                    .WaitAndRetryAsync(
                        delay,
                        async (result, ts, retryAttempt, ctx) =>
                        {
                            if (result.Exception != null)
                            {
                                _logger.Warning(result.Exception, "{ResourceUrl} (source id: {Id}): POST attempt #{Attempts} failed with an exception. Retrying... (retry #{RetryAttempt} of {MaxRetryAttempts} with {TotalSeconds:N1}s delay):{NewLine}{Exception}",
                                    postItemMessage.ResourceUrl, id, attempts, retryAttempt, options.MaxRetryAttempts, ts.TotalSeconds, Environment.NewLine, result.Exception);
                            }
                            else
                            {
                                if (javaScriptModuleFactory != null)
                                {
                                    var remediationResult = await TryRemediateFailureAsync(
                                        javaScriptModuleFactory,
                                        retryAttempt,
                                        targetEdFiApiClient,
                                        _sourceConnectionDetails.Name,
                                        postItemMessage.ResourceUrl,
                                        id,
                                        result.Result,
                                        postItemMessage.Item.ToString(),
                                        postItemMessage.CancellationToken);

                                    if (!remediationResult.FoundRemediation)
                                    {
                                        knownUnremediatedRequests.TryAdd((postItemMessage.ResourceUrl, result.Result.StatusCode), 0);

                                        return;
                                    }

                                    // Check for a modified request body, and save it to the context
                                    if (remediationResult.ModifiedRequestBody is JsonElement modifiedRequestBody
                                        && modifiedRequestBody.ValueKind != JsonValueKind.Null)
                                    {
                                        if (_logger.IsEnabled(LogEventLevel.Debug))
                                        {
                                            string modifiedRequestBodyJson = JsonSerializer.Serialize(
                                                remediationResult.ModifiedRequestBody,
                                                new JsonSerializerOptions { WriteIndented = true });

                                            _logger.Debug("{ResourceUrl} (source id: {Id}): Remediation plan provided a modified request body: {ModifiedRequestBodyJson}",
                                                postItemMessage.ResourceUrl,
                                                id,
                                                modifiedRequestBodyJson);
                                        }

                                        ctx["ModifiedRequestBody"] = remediationResult.ModifiedRequestBody;
                                    }
                                }
                                string responseContent = await result.Result.Content.ReadAsStringAsync(postItemMessage.CancellationToken).ConfigureAwait(false);

                                var message = $"{postItemMessage.ResourceUrl} (source id: {id}): POST attempt #{attempts} failed with status '{result.Result.StatusCode}'. Retrying... (retry #{retryAttempt} of {options.MaxRetryAttempts} with {ts.TotalSeconds:N1}s delay):{Environment.NewLine}{responseContent}";
                                _logger.Warning(message);
                            }
                        });
                IAsyncPolicy<HttpResponseMessage> policy = isRateLimitingEnabled ? Policy.WrapAsync(_rateLimiter?.GetRateLimitingPolicy(), retryPolicy) : retryPolicy;
                var apiResponse = await policy.ExecuteAsync(
                async (ctx, ct) =>
                {
                    attempts++;

                    // Only the response of the last attempt is reported, so only its recovery failure is
                    recoveryFailure = null;

                    if (_logger.IsEnabled(LogEventLevel.Debug))
                    {
                        if (attempts > 1)
                        {
                            _logger.Debug("{ResourceUrl} (source id: {Id}): POST attempt #{Attempts}.", postItemMessage.ResourceUrl, id, attempts);
                        }
                        else
                        {
                            _logger.Debug("{ResourceUrl} (source id: {Id}): Sending POST request.", postItemMessage.ResourceUrl, id);
                        }
                    }

                    // Prepare request body
                    string requestBodyJson;

                    if (ctx.TryGetValue("ModifiedRequestBody", out dynamic modifiedRequestBody))
                    {
                        _logger.Information("{ResourceUrl} (source id: {Id}): Applying modified request body from remediation plan...", postItemMessage.ResourceUrl, id);

                        requestBodyJson = JsonSerializer.Serialize(modifiedRequestBody);
                    }
                    else
                    {
                        // Serialized compactly: indented serialization roughly doubles the request bytes on
                        // the wire for no benefit to the target, and keeps parity with the key-change path
                        requestBodyJson = postItemMessage.Item.ToString(Newtonsoft.Json.Formatting.None);
                    }

                    var response = await RequestHelpers.SendPostRequestAsync(
                        targetEdFiApiClient,
                        postItemMessage.ResourceUrl,
                        $"{targetEdFiApiClient.DataManagementApiSegment}{postItemMessage.ResourceUrl}",
                        requestBodyJson,
                        ct);

                    // One level only: an item retrieved for another item does not retrieve its own missing references
                    // (a section's course offering, for example), and its response is not read for them; its
                    // failure is reported instead
                    var resolution = isDependencyPost
                        ? MissingDependencyResolution.None
                        : await TryGetMissingDependencyDetailsAsync(response, postItemMessage);

                    if (resolution.Details != null)
                    {
                        string reason = await TryRecoverMissingDependencyAsync(resolution.Details, ct);

                        if (reason != null)
                        {
                            recoveryFailure = (resolution.ReferencedResourceName, reason);
                        }
                    }
                    else if (resolution.NotRecoveredReason != null)
                    {
                        recoveryFailure = (resolution.ReferencedResourceName, resolution.NotRecoveredReason);
                    }

                    return response;
                },
                        new Context(),
                        postItemMessage.CancellationToken);

                // Failure
                if (!apiResponse.IsSuccessStatusCode)
                {
                    // Descriptor POSTs behave slightly different than other resources in
                    // that the DescriptorId must be used to update the descriptor value,
                    // while a POST with the values will result in a 409 Conflict if the values
                    // already exist. Thus, a Conflict response can be safely ignored as it
                    // indicates the data is already present and nothing more needs to be done.
                    if (postItemMessage.ResourceUrl.EndsWith("Descriptors") && apiResponse.StatusCode == HttpStatusCode.Conflict)
                    {
                        if (_logger.IsEnabled(LogEventLevel.Debug))
                        {
                            _logger.Debug("{ResourceUrl} (source id: {Id}): POST returned {Conflict}, but for descriptors this means the value is already present.",
                                postItemMessage.ResourceUrl, id, HttpStatusCode.Conflict);
                        }

                        // The target holds the value the document asked for, so the document is published: it
                        // took no write to get there. Left uncounted it would be a document the run read and
                        // never resolved, which holds back the last change version processed (see APIPUB-120).
                        _runSummaryCollector.AddPublishedItems(
                            PublishingStage.Upserts,
                            postItemMessage.ResourceUrl,
                            1,
                            postItemMessage.IsAuthorizationRetryPass);

                        return Enumerable.Empty<ErrorItemMessage>();
                    }

                    // Gracefully handle authorization errors when the resource has an authorization-retry
                    // ("#Retry") pipeline: the item is skipped without an error because the retry pipeline
                    // re-publishes the entire resource once its update prerequisites complete (see APIPUB-133).
                    if (apiResponse.StatusCode == HttpStatusCode.Forbidden
                        && postItemMessage.HasAuthorizationRetryPipeline)
                    {
                        if (isDependencyPost && _dependencyDeferralWarnedByResourceUrl.TryAdd(postItemMessage.ResourceUrl, 0))
                        {
                            // An item fetched by id to resolve a missing reference is not necessarily inside the change
                            // window that the retry pass re-streams (unlike a main-pass item, which always is), so the
                            // first such deferral per resource is surfaced at Warning level rather than Debug
                            _logger.Warning("{ResourceUrl} (source id: {Id}): Authorization failed on POST of an item retrieved to resolve a missing reference of {DependentResourceUrl} (source id: {DependentId}) -- the item will be re-published by the authorization retry pass after pertinent associations are processed, provided it lies within the current change window. If the reference remains unresolved, the failure of the item that references it will be reported. (Reported once per resource.)",
                                postItemMessage.ResourceUrl, id, resolvedDependency.DependentResourceUrl, resolvedDependency.DependentSourceId);
                        }
                        else if (_logger.IsEnabled(LogEventLevel.Debug))
                        {
                            _logger.Debug("{ResourceUrl} (source id: {Id}): Authorization failed -- the item will be re-published by the authorization retry pass after pertinent associations are processed.",
                                postItemMessage.ResourceUrl, id);
                        }

                        dependencyPostOutcome?.NotPublished(
                            $"the target refused the POST to {postItemMessage.ResourceUrl} (source id: {id}) with status '{HttpStatusCode.Forbidden}', so it is left to the authorization retry pass");

                        // Deferring to the retry pass - no errors to publish
                        return Enumerable.Empty<ErrorItemMessage>();
                    }

                    string responseContent = await apiResponse.Content.ReadAsStringAsync(postItemMessage.CancellationToken).ConfigureAwait(false);
                    var message = string.Empty;

                    // If the failure is Forbidden, and we should treat it as a warning
                    if (apiResponse.StatusCode == HttpStatusCode.Forbidden
                        && !postItemMessage.HasAuthorizationRetryPipeline
                        && targetEdFiApiClient.ConnectionDetails?.TreatForbiddenPostAsWarning == true)
                    {
                        // Warn and ignore all future data for this resource
                        message = $"{postItemMessage.ResourceUrl} (source id: {id}): Authorization failed on POST of resource with no authorization failure handling defined. Remaining resource items will be ignored. Response status: {apiResponse.StatusCode}{Environment.NewLine}{responseContent}";
                        _logger.Warning(message);

                        ignoredResourceByUrl.TryAdd(postItemMessage.ResourceUrl, true);

                        dependencyPostOutcome?.NotPublished(
                            $"the target refused the POST to {postItemMessage.ResourceUrl} (source id: {id}) with status '{HttpStatusCode.Forbidden}' (treatForbiddenPostAsWarning)");

                        _runSummaryCollector.AddSkippedItems(
                            PublishingStage.Upserts,
                            postItemMessage.ResourceUrl,
                            1,
                            SkipReasons.ResourceIgnoredAfterAuthorizationFailure,
                            postItemMessage.IsAuthorizationRetryPass);

                        return Enumerable.Empty<ErrorItemMessage>();
                    }

                    // Error is final, log it and indicate failure for processing
                    string recoveryFailureMessage = string.Empty;

                    if (recoveryFailure is var (referencedResourceName, recoveryFailureReason))
                    {
                        string missingReference = referencedResourceName == null ? "missing reference" : $"missing '{referencedResourceName}' reference";
                        recoveryFailureMessage = $" The {missingReference} was not recovered from the source: {recoveryFailureReason}.";
                    }

                    message = $"{postItemMessage.ResourceUrl} (source id: {id}): POST attempt #{attempts} failed with status '{apiResponse.StatusCode}':{recoveryFailureMessage}{Environment.NewLine}{responseContent}";
                    _logger.Error(message);

                    // Publish the failed data (serialized compactly so the queued error doesn't retain the parsed JObject graph)
                    var error = new ErrorItemMessage
                    {
                        Method = HttpMethod.Post.ToString(),
                        ResourceUrl = postItemMessage.ResourceUrl,
                        Id = id,
                        Body = new JRaw(postItemMessage.Item.ToString(Newtonsoft.Json.Formatting.None)),
                        ResponseStatus = apiResponse.StatusCode,
                        ResponseContent = responseContent,
                        IsAuthorizationRetryPass = postItemMessage.IsAuthorizationRetryPass,
                    };

                    return new[] { error };
                }

                // Success
                if (isDependencyPost)
                {
                    _logger.Information("{ResourceUrl} (source id: {Id}): Published the item retrieved from the source to resolve the missing '{ReferencedResourceName}' reference of {DependentResourceUrl} (source id: {DependentId}).",
                        postItemMessage.ResourceUrl, id, resolvedDependency.ReferencedResourceName, resolvedDependency.DependentResourceUrl, resolvedDependency.DependentSourceId);
                }

                if (attempts > 1)
                {
                    if (_logger.IsEnabled(LogEventLevel.Information))
                    {
                        _logger.Information("{ResourceUrl} (source id: {Id}): POST attempt #{Attempts} returned {StatusCode}.",
                            postItemMessage.ResourceUrl, id, attempts, apiResponse.StatusCode);
                    }
                }
                else
                {
                    // Ensure a log entry when POST succeeds on first attempt and DEBUG logging is enabled
                    if (_logger.IsEnabled(LogEventLevel.Debug))
                    {
                        _logger.Debug("{ResourceUrl} (source id: {Id}): POST attempt #{Attempts} returned {StatusCode}.",
                            postItemMessage.ResourceUrl, id, attempts, apiResponse.StatusCode);
                    }
                }

                // Counted where the target confirms it, so that the summary reports documents the target
                // accepted rather than a subtraction that cannot see an abandoned document (APIPUB-120)
                _runSummaryCollector.AddPublishedItems(
                    PublishingStage.Upserts,
                    postItemMessage.ResourceUrl,
                    1,
                    postItemMessage.IsAuthorizationRetryPass);

                return Enumerable.Empty<ErrorItemMessage>();
            }
#pragma warning disable S2139
            catch (RateLimitRejectedException ex)
            {
                _logger.Fatal(ex, "{ResourceUrl}: Rate limit exceeded. Please try again later.", postItemMessage.ResourceUrl);

                // Reported as an error rather than dropped: the rate limiter has already exhausted its own
                // retries, so the document was not published and the run must not report success (APIPUB-120).
                return new[]
                {
                    new ErrorItemMessage
                    {
                        Method = HttpMethod.Post.ToString(),
                        ResourceUrl = postItemMessage.ResourceUrl,
                        Id = id,
                        Body = null,
                        Exception = ex,
                        IsAuthorizationRetryPass = postItemMessage.IsAuthorizationRetryPass,
                    }
                };
            }
            catch (OperationCanceledException ex) when (postItemMessage.CancellationToken.IsCancellationRequested)
            {
                // Graceful cancellation of the resource's processing -- abandon the item without faulting the block
                _logger.Debug(ex, "{ResourceUrl} (source id: {Id}): POST abandoned because processing of the resource was cancelled.",
                    postItemMessage.ResourceUrl, id);

                return Enumerable.Empty<ErrorItemMessage>();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "{ResourceUrl} (source id: {Id}): An unhandled exception occurred in the PostResource block: {Ex}", postItemMessage.ResourceUrl, id, ex);
                throw;
            }
#pragma warning restore S2139
            finally
            {
                // Drop reference to JObject so it can be GC'd.
                postItemMessage.Item = null;
            }

            string ReadResponseContent(HttpResponseMessage response)
            {
                try
                {
                    return response.Content.ReadAsStringAsync(postItemMessage.CancellationToken).ConfigureAwait(false).GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // Unable to read response, unable to automatically recover
                    return null;
                }
            }

            bool MayHaveRemediation(string resourceUrl, HttpStatusCode statusCode)
            {
                return !knownUnremediatedRequests.ContainsKey((resourceUrl, statusCode));
            }

            // Retrieves the missing item from the source and posts it to the target. Returns why that failed, or
            // null when the item was posted (or deferred to the authorization retry pass).
            async Task<string> TryRecoverMissingDependencyAsync(MissingDependencyDetails details, CancellationToken ct)
            {
                string sourceItemUrl = details.SourceDependencyItemUrl;

                if (_recoveryFailureReasonBySourceItemUrl.TryGetValue(sourceItemUrl, out string previousReason))
                {
                    if (_logger.IsEnabled(LogEventLevel.Debug))
                    {
                        _logger.Debug("{ResourceUrl} (source id: {Id}): Missing '{ReferencedResourceName}' reference '{SourceItemUrl}' is not retrieved again: {Reason}.",
                            details.DependentResourceUrl, details.DependentSourceId, details.ReferencedResourceName, sourceItemUrl, previousReason);
                    }

                    return previousReason;
                }

                if (!_sourceCapabilities.SupportsGetItemById)
                {
                    const string NotSupported = "the source connection does not support retrieving items by id";

                    if (_recoveryFailureReasonBySourceItemUrl.TryAdd(sourceItemUrl, NotSupported))
                    {
                        _logger.Warning("{ResourceUrl} (source id: {Id}): Reference '{ReferenceName}' to resource '{ReferencedResourceName}' could not be automatically resolved because the source connection does not support retrieving items by id.",
                            details.DependentResourceUrl, details.DependentSourceId, details.ReferenceName, details.ReferencedResourceName);
                    }

                    return NotSupported;
                }

                if (_logger.IsEnabled(LogEventLevel.Debug))
                {
                    _logger.Debug("{ResourceUrl} (source id: {Id}): Attempting to retrieve missing '{ReferencedResourceName}' reference '{SourceItemUrl}' from the source.",
                        details.DependentResourceUrl, details.DependentSourceId, details.ReferencedResourceName, sourceItemUrl);
                }

                // The source lookup (and its retry delays) observes the item's token so cancelling the run
                // releases this handler instead of leaving it to ride out the source request and retries
                var (missingDependencyItemRetrieved, missingItemJson) = await _sourceResourceItemProvider.TryGetResourceItemAsync(
                    sourceItemUrl,
                    ct);

                if (!missingDependencyItemRetrieved)
                {
                    // The provider has logged the status the source returned
                    string notRetrieved = $"the source did not return '{sourceItemUrl}' (see the warning for that GET)";
                    _recoveryFailureReasonBySourceItemUrl.TryAdd(sourceItemUrl, notRetrieved);

                    return notRetrieved;
                }

                var missingItem = JObject.Parse(missingItemJson, JsonHelpers.NoLineInfoLoadSettings);

                var postDependencyItemMessage = new PostItemMessage
                {
                    ResourceUrl = details.DependencyResourceUrl,
                    Item = missingItem,
                    // Derived from the DEPENDENCY resource's own retry pipeline (not copied from the
                    // current item): a Forbidden response on this post can only be deferred if the
                    // dependency resource itself has a "#Retry" pass that will re-publish it.
                    HasAuthorizationRetryPipeline = authorizationRetryPipelineResourcePaths.Contains(details.DependencyResourceUrl),

                    // The dependency is published as part of the pass that needed it
                    IsAuthorizationRetryPass = postItemMessage.IsAuthorizationRetryPass,
                    CancellationToken = postItemMessage.CancellationToken,
                };

                // The retrieved item is a document of the dependency resource that this run read and handed to the
                // target, so it is counted like one: attempted here, then published, skipped or failed below.
                // Not when the dependency resource has an authorization retry pass: its row then reports that pass,
                // which does not include this item, and an attempt counted here would show as a document the run
                // never resolved (and fail the run). Attempts are only counted on the first pass.
                if (!postDependencyItemMessage.HasAuthorizationRetryPipeline && !postDependencyItemMessage.IsAuthorizationRetryPass)
                {
                    _runSummaryCollector.AddAttemptedItems(details.DependencyResourceUrl, 1);
                }

                var dependencyPostOutcome = new DependencyPostOutcome();

                var dependencyErrors = (await HandlePostItemMessage(
                    ignoredResourceByUrl,
                    postDependencyItemMessage,
                    options,
                    javaScriptModuleFactory,
                    targetEdFiApiClient,
                    knownUnremediatedRequests,
                    missingDependencyResolver,
                    authorizationRetryPipelineResourcePaths,
                    errorHandlingBlock,
                    resolvedDependency: details,
                    dependencyPostOutcome: dependencyPostOutcome)).ToList();

                if (dependencyErrors.Count == 0)
                {
                    // Posted, or skipped without an error (deferred to the authorization retry pass, or ignored).
                    // A skipped item is remembered like a failure, so it is not retrieved and posted again on
                    // every retry of every item that references it.
                    if (dependencyPostOutcome.NotPublishedReason is { } notPublished)
                    {
                        _recoveryFailureReasonBySourceItemUrl.TryAdd(sourceItemUrl, notPublished);
                    }

                    return dependencyPostOutcome.NotPublishedReason;
                }

                // The target rejected the retrieved item; it has been logged at Error level. Its error is published
                // like any other (and counted as a failure of its resource), and the item that needed it reports
                // why its reference is unresolved.
                foreach (var error in dependencyErrors)
                {
                    if (!await errorHandlingBlock.SendAsync(error, postItemMessage.CancellationToken))
                    {
                        _logger.Warning("{ResourceUrl} (source id: {Id}): The error of the item retrieved to resolve a missing reference could not be published.",
                            error.ResourceUrl, error.Id);
                    }
                }

                var dependencyError = dependencyErrors[0];

                string rejected = dependencyError.ResponseStatus is { } status
                    ? $"the target rejected the POST to {details.DependencyResourceUrl} (source id: {dependencyError.Id}) with status '{status}'"
                    : $"the POST to {details.DependencyResourceUrl} (source id: {dependencyError.Id}) failed";

                _recoveryFailureReasonBySourceItemUrl.TryAdd(sourceItemUrl, rejected);

                return rejected;
            }

            async Task<MissingDependencyResolution> TryGetMissingDependencyDetailsAsync(HttpResponseMessage postItemResponse, PostItemMessage msg)
            {
                if (!missingDependencyResolver.MayHaveMissingDependency(postItemResponse.StatusCode, msg.ResourceUrl))
                {
                    return MissingDependencyResolution.None;
                }

                string responseContent;

                try
                {
                    responseContent = await postItemResponse.Content.ReadAsStringAsync(postItemMessage.CancellationToken);
                }
                catch (Exception)
                {
                    // Unable to read response, unable to automatically recover
                    return MissingDependencyResolution.None;
                }

                return missingDependencyResolver.TryResolve(msg.ResourceUrl, msg.Id, msg.Item, responseContent);
            }
        }

        /// <summary>
        /// What became of an item posted to resolve a missing reference, when its POST returned no error.
        /// </summary>
        private sealed class DependencyPostOutcome
        {
            /// <summary>Why the item was not published (deferred or ignored), or null when it was.</summary>
            public string NotPublishedReason { get; private set; }

            public void NotPublished(string reason) => NotPublishedReason = reason;
        }

        public IEnumerable<PostItemMessage> CreateProcessDataMessages(
            StreamResourcePageMessage<PostItemMessage> message,
            TextReader jsonReader,
            Action<int> reportTopLevelItemCount)
        {
            // Describe the page once; every item message of the page shares the same string instance
            string sourcePage = message.DescribeSourcePage();

            // Taken here too, and for the same reason: a partition walk moves the page message forward, so
            // neither the locator nor the page's identity can be recovered from it later (see APIPUB-142)
            var sourcePageReference = message.CaptureSourcePageReference();

            int sourceItemIndex = -1;

            // Iterate through the page of items, materializing one element at a time (see APIPUB-134)
            foreach (var token in JsonHelpers.EnumerateTopLevelArrayItems(jsonReader, reportTopLevelItemCount))
            {
                // Every element occupies a position in the page array, whether or not it produces a message
                sourceItemIndex++;

                // Non-object elements are counted by the splitter but produce no message
                if (token is not JObject item)
                {
                    continue;
                }

                var itemMessage = CreateItemActionMessage(message, item, sourcePage, sourcePageReference, sourceItemIndex);

                // Stop processing individual items if cancellation has been requested
                if (message.CancellationSource.IsCancellationRequested)
                {
                    _logger.Debug("{ResourceUrl}: Cancellation requested during item '{NameofPostItemMessage}' creation.", message.ResourceUrl, nameof(PostItemMessage));

                    yield break;
                }

                // Add the item to the buffer for processing into the target API
                if (_logger.IsEnabled(LogEventLevel.Debug))
                {
                    _logger.Debug("{ResourceUrl}: Adding individual action message of type '{NameofPostItemMessage}' for item '{ItemId}'...",
                        message.ResourceUrl, nameof(PostItemMessage), item["id"].SafeValue() ?? "unknown");
                }

                yield return itemMessage;
            }

            PostItemMessage CreateItemActionMessage(
                StreamResourcePageMessage<PostItemMessage> msg,
                JObject j,
                string page,
                SourcePageReference pageReference,
                int index)
            {
                return new PostItemMessage
                {
                    Item = j,
                    ResourceUrl = msg.ResourceUrl,
                    HasAuthorizationRetryPipeline = msg.HasAuthorizationRetryPipeline,
                    IsAuthorizationRetryPass = msg.IsAuthorizationRetryPass,
                    CancellationToken = msg.CancellationSource.Token,
                    SourcePage = page,
                    SourcePageReference = pageReference,
                    SourceItemIndex = index,
                };
            }
        }

        private async Task<RemediationResult> TryRemediateFailureAsync(
            Func<string> javaScriptModuleFactory,
            int retryAttempt,
            EdFiApiClient targetEdFiApiClient,
            string sourceConnectionName,
            string resourceUrl,
            string sourceId,
            HttpResponseMessage responseMessage,
            string requestBody,
            CancellationToken cancellationToken)
        {
            string remediationFunctionName = $"{resourceUrl}/{(int)responseMessage.StatusCode}";

            try
            {
                var remediationPlanContent = await _nodeJsService.InvokeFromStringAsync<string>(
                    javaScriptModuleFactory,
                    "RemediationsModule",
                    remediationFunctionName,
                    new[]
                    {
                        new FailureContext()
                        {
                            resourceUrl = resourceUrl,
                            requestBody = requestBody,
                            responseBody = await responseMessage.Content.ReadAsStringAsync(cancellationToken),
                            responseStatusCode = (int)responseMessage.StatusCode,
                            targetConnectionName = targetEdFiApiClient.ConnectionDetails.Name,
                            sourceConnectionName = sourceConnectionName,
                        }
                    },
                    cancellationToken);

                var remediationPlan = JsonSerializer.Deserialize<RemediationPlan>(remediationPlanContent);

                var modifiedRequestBody = remediationPlan?.modifiedRequestBody;

                var remediationResult = modifiedRequestBody?.ValueKind == JsonValueKind.Null
                    ? RemediationResult.Found
                    : new RemediationResult(modifiedRequestBody);

                var remediationPlanAdditionalRequests =
                    remediationPlan?.additionalRequests ?? Array.Empty<RemediationPlan.RemediationRequest>();

                if (!remediationPlanAdditionalRequests.Any())
                {
                    if (_logger.IsEnabled(LogEventLevel.Debug))
                    {
                        _logger.Debug("{ResourceUrl} (source id: {SourceId}): Remediation plan for '{StatusCode}' did not return any additional remediation requests.",
                            resourceUrl, sourceId, responseMessage.StatusCode);
                    }

                    return remediationResult;
                }

                // Perform the additional remediation requests
                foreach (var remediationRequest in remediationPlanAdditionalRequests)
                {
                    var remediationRequestBodyJson = (string)remediationRequest.body.ToString();

                    if (_logger.IsEnabled(LogEventLevel.Debug))
                    {
                        var message = $"{resourceUrl} (source id: {sourceId}): Remediating request with POST request to '{remediationRequest.resource}' on target API: {remediationRequestBodyJson}";
                        _logger.Debug(message);
                    }

                    var remediationResponse = await RequestHelpers.SendPostRequestAsync(
                        targetEdFiApiClient,
                        remediationRequest.resource,
                        $"{targetEdFiApiClient.DataManagementApiSegment}{remediationRequest.resource}",
                        remediationRequestBodyJson,
                        cancellationToken);

                    if (remediationResponse.IsSuccessStatusCode)
                    {
                        _logger.Information("{ResourceUrl} (source id: {SourceId}): Remediation for retry attempt {RetryAttempt} with POST request to '{RemediationRequestResource}' on target API succeeded with status '{RemediationResponseStatusCode}'.",
                            resourceUrl, sourceId, retryAttempt, remediationRequest.resource, remediationResponse.StatusCode);
                    }
                    else
                    {
                        _logger.Warning("{ResourceUrl} (source id: {SourceId}): Remediation for retry attempt {RetryAttempt} with POST request to '{RemediationRequestResource}' on target API failed with status '{RemediationResponseStatusCode}'.",
                            resourceUrl, sourceId, retryAttempt, remediationRequest.resource, remediationResponse.StatusCode);
                    }
                }

                return remediationResult;
            }
            catch (InvocationException ex)
            {
                if (!ex.Message.Contains("has no export named"))
                {
                    _logger.Warning(ex, "{ResourceUrl} (source id: {SourceId}): Error occurred during remediation invocation: {Ex}", resourceUrl, sourceId, ex);
                }
                else
                {
                    _logger.Debug(ex, "{ResourceUrl} (source id: {SourceId}): No remediation found for status code '{ResponseMessageStatusCode}'.",
                        resourceUrl, sourceId, responseMessage.StatusCode);
                }

                return RemediationResult.NotFound;
            }
        }
    }

    public class RemediationResult
    {
        public static RemediationResult Found { get; set; } = new(true);
        public static RemediationResult NotFound { get; set; } = new(false);

        private RemediationResult(bool foundRemediation)
        {
            FoundRemediation = foundRemediation;
        }

        public RemediationResult(dynamic modifiedRequestBody)
        {
            FoundRemediation = true;
            ModifiedRequestBody = modifiedRequestBody;
        }

        public bool FoundRemediation { get; }

        public dynamic ModifiedRequestBody { get; }
    }

    public class FailureContext
    {
        public string resourceUrl { get; set; }

        public string requestBody { get; set; }

        public int responseStatusCode { get; set; }

        public string responseBody { get; set; }

        public string sourceConnectionName { get; set; }

        public string targetConnectionName { get; set; }
    }

    public class RemediationPlan
    {
        public dynamic modifiedRequestBody { get; set; }

        public RemediationRequest[] additionalRequests { get; set; }

        public class RemediationRequest
        {
            public string resource { get; set; }

            public dynamic body { get; set; }
        }
    }
}
