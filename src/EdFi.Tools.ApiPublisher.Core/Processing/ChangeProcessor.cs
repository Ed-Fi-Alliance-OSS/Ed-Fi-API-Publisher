// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;
using Autofac.Features.Indexed;
using EdFi.Tools.ApiPublisher.Core.Capabilities;
using EdFi.Tools.ApiPublisher.Core.Configuration;
using EdFi.Tools.ApiPublisher.Core.Dependencies;
using EdFi.Tools.ApiPublisher.Core.Extensions;
using EdFi.Tools.ApiPublisher.Core.Finalization;
using EdFi.Tools.ApiPublisher.Core.Helpers;
using EdFi.Tools.ApiPublisher.Core.Isolation;
using EdFi.Tools.ApiPublisher.Core.Metadata;
using EdFi.Tools.ApiPublisher.Core.Processing.Blocks;
using EdFi.Tools.ApiPublisher.Core.Processing.Messages;
using EdFi.Tools.ApiPublisher.Core.Processing.RunState;
using EdFi.Tools.ApiPublisher.Core.Versioning;
using Newtonsoft.Json;
using Polly.RateLimit;
using Serilog;
using Serilog.Events;

namespace EdFi.Tools.ApiPublisher.Core.Processing
{
    public enum PublishingStage
    {
        KeyChanges,
        Upserts,
        Deletes
    }

    public class ChangeProcessor
    {
        private ILogger _logger = Log.ForContext(typeof(ChangeProcessor));

        private readonly IResourceDependencyProvider _resourceDependencyProvider;
        private readonly IChangeVersionProcessedWriter _changeVersionProcessedWriter;
        private readonly IErrorPublisher _errorPublisher;
        private readonly IEdFiVersionsChecker _edFiVersionsChecker;
        private readonly ISourceCurrentChangeVersionProvider _sourceCurrentChangeVersionProvider;
        private readonly ISourceConnectionDetails _sourceConnectionDetails;
        private readonly ITargetConnectionDetails _targetConnectionDetails;
        private readonly ISourceIsolationApplicator _sourceIsolationApplicator;
        private readonly ISourceCapabilities _sourceCapabilities;
        private readonly PublishErrorsBlocksFactory _publishErrorsBlocksFactory;
        private readonly IRunSummaryCollector _runSummaryCollector;
        private readonly IIndex<PublishingStage, IPublishingStageInitiator> _publishingStageInitiatorByStage;
        private readonly IFinalizationActivity[] _finalizationActivities;
        private readonly IPublishRunStateStore _publishRunStateStore;
        private readonly IPageCheckpointCoordinator _pageCheckpointCoordinator;
        private string _lcvpTargetName;

        public ChangeProcessor(
            IResourceDependencyProvider resourceDependencyProvider,
            IChangeVersionProcessedWriter changeVersionProcessedWriter,
            IErrorPublisher errorPublisher,
            IEdFiVersionsChecker edFiVersionsChecker,
            ISourceCurrentChangeVersionProvider sourceCurrentChangeVersionProvider,
            ISourceConnectionDetails sourceConnectionDetails,
            ITargetConnectionDetails targetConnectionDetails,
            ISourceIsolationApplicator sourceIsolationApplicator,
            ISourceCapabilities sourceCapabilities,
            PublishErrorsBlocksFactory publishErrorsBlocksFactory,
            IRunSummaryCollector runSummaryCollector,
            IIndex<PublishingStage, IPublishingStageInitiator> publishingStageInitiatorByStage,
            IFinalizationActivity[] finalizationActivities,
            IPublishRunStateStore publishRunStateStore,
            IPageCheckpointCoordinator pageCheckpointCoordinator)
        {
            _resourceDependencyProvider = resourceDependencyProvider;
            _changeVersionProcessedWriter = changeVersionProcessedWriter;
            _errorPublisher = errorPublisher;
            _edFiVersionsChecker = edFiVersionsChecker;
            _sourceCurrentChangeVersionProvider = sourceCurrentChangeVersionProvider;
            _sourceConnectionDetails = sourceConnectionDetails;
            _targetConnectionDetails = targetConnectionDetails;
            _sourceIsolationApplicator = sourceIsolationApplicator;
            _sourceCapabilities = sourceCapabilities;
            _publishErrorsBlocksFactory = publishErrorsBlocksFactory;
            _runSummaryCollector = runSummaryCollector;
            _publishingStageInitiatorByStage = publishingStageInitiatorByStage;
            _finalizationActivities = finalizationActivities;
            _publishRunStateStore = publishRunStateStore;
            _pageCheckpointCoordinator = pageCheckpointCoordinator;
        }

        public async Task ProcessChangesAsync(ChangeProcessorConfiguration configuration, CancellationToken cancellationToken)
        {
            var processStopwatch = new Stopwatch();
            processStopwatch.Start();

            var authorizationFailureHandling = configuration.AuthorizationFailureHandling;
            var options = configuration.Options;
            var javascriptModuleFactory = configuration.JavascriptModuleFactory;

            _logger.Debug($"Options for processing:{Environment.NewLine}{JsonConvert.SerializeObject(options, Formatting.Indented)}");

            try
            {
                // Surface the effective backpressure configuration at Information level so operators (and support)
                // can tell from the log whether a run is bounded, and that paused page fetching is intentional.
                // Kept inside the try because the resolved properties throw for invalid (< -1) values when a
                // library consumer bypasses CLI options validation.
                if (options.ProcessingBlockBoundedCapacity == -1)
                {
                    _logger.Information(
                        "Processing block bounding is disabled (processingBlockBoundedCapacity is -1); pipeline buffers may grow without limit while the target is slower than the source.");
                }
                else
                {
                    _logger.Information(
                        "Processing block bounding is active (processingBlockBoundedCapacity setting: {ConfiguredCapacity}): up to {ItemCapacity} items per resource-processing block, {PageCapacity} page messages per page-streaming block, and roughly {ErrorCapacity} pending errors (the active stage's error tally, the ingestion queue, plus queued publishing batches) will be buffered. When buffers are full, source page fetching pauses until the target catches up -- slower or paused page fetching under a slow target is the bound working, not a hang.",
                        options.ProcessingBlockBoundedCapacity,
                        options.ResolvedProcessingBlockBoundedCapacity,
                        options.ResolvedStreamResourcePagesBlockBoundedCapacity,
                        (2 * options.ResolvedErrorPublishingBoundedCapacity)
                            + (Options.MaxQueuedErrorBatches * Math.Max(1, options.ErrorPublishingBatchSize)));
                }

                // Reported in both directions for the same reason as the bounding above: a capped run looks like a
                // slow one, and support reading a log needs to be able to tell which it is without asking.
                if (options.MaxConcurrentSourceRequests > 0)
                {
                    _logger.Information(
                        "Source requests are capped at {MaxConcurrentSourceRequests} concurrent (maxConcurrentSourceRequests setting). Reads waiting for a slot are the cap working, not a hang.",
                        options.MaxConcurrentSourceRequests);
                }
                else
                {
                    _logger.Information(
                        "Source requests are not capped (maxConcurrentSourceRequests setting: 0); the parallelism settings alone govern how much the source API is asked to serve at once.");
                }

                // Check Ed-Fi API and Standard versions for compatibility
                await _edFiVersionsChecker.CheckApiVersionsAsync(configuration).ConfigureAwait(false);

                // Look for and apply snapshots if flag was not provided
                if (!(_sourceConnectionDetails.IgnoreIsolation ?? false))
                {
                    // Determine if source API provides a snapshot, and apply the HTTP header to the client 
                    await _sourceIsolationApplicator.ApplySourceSnapshotIdentifierAsync(configuration.SourceApiVersion)
                        .ConfigureAwait(false);
                }

                // Pick up where a previous run left off, if asked to and if what it left behind describes this
                // same work (see APIPUB-142). Anything else starts from the beginning, with the reason logged.
                var resumedRunState = await TryResumeRunStateAsync(options, cancellationToken).ConfigureAwait(false);

                // Establish the change window we're processing, if any.
                ChangeWindow changeWindow = null;

                // Only named (managed) connections can use a Change Window for processing.
                if ((!string.IsNullOrWhiteSpace(_sourceConnectionDetails.Name)
                    && !string.IsNullOrWhiteSpace(_targetConnectionDetails.Name))
                    || options.UseChangeVersionPaging)
                {
                    _lcvpTargetName = _targetConnectionDetails.Name;
                    if (!string.IsNullOrEmpty(options.LastChangeVersionProcessedNamespace))
                    {
                        _lcvpTargetName = $"{options.LastChangeVersionProcessedNamespace}:{_targetConnectionDetails.Name}";
                    }

                    // A resumed run replays the window the original run pinned instead of recomputing it, so
                    // that it reads the window that was in force when that run started rather than a wider one
                    // ending at the source's current change version.
                    changeWindow = resumedRunState is null
                        ? await EstablishChangeWindowAsync().ConfigureAwait(false)
                        : resumedRunState.GetPinnedChangeWindow();
                }

                // The state of the run in progress: the resumed one when resuming, a new one otherwise.
                var runState = resumedRunState
                    ?? PublishRunState.StartNew(
                        _sourceConnectionDetails.Name,
                        _targetConnectionDetails.Name,
                        changeWindow,
                        options.LastChangeVersionProcessedNamespace);

                // Have all changes already been processed?
                if (changeWindow?.MinChangeVersion > changeWindow?.MaxChangeVersion)
                {
                    _logger.Information($"Last change version processed of '{GetLastChangeVersionProcessed()}' for target '{_lcvpTargetName}' indicates that all available changes have already been published.");
                    return;
                }

                var dependencyKeysByResourceKey = await PrepareResourceDependenciesAsync(
                        options,
                        authorizationFailureHandling)
                    .ConfigureAwait(false);

                // If we just wanted to know what resources are to be published, quit now.
                if (options.WhatIf)
                {
                    return;
                }

                // Written before the first document moves, and only once the run is certain to publish, so that
                // a run which fails early is still resumable and a --whatIf run leaves nothing behind.
                // The store reports a failed write rather than throwing, and warns once when it does. A run
                // that cannot write its state still publishes correctly, it just cannot be resumed.
                await _publishRunStateStore.SaveAsync(runState, cancellationToken).ConfigureAwait(false);

                // Said once, up front: a run that dies later cannot report where it left its state, and an
                // operator reading the log afterwards has no other way to find it (see APIPUB-142).
                _logger.Information(
                    "Run state for this run is kept at '{Location}'. A run that does not finish cleanly can be continued from it with --resumeLastRun=true.",
                    _publishRunStateStore.Location);

                // From here on the pipeline reports what it gets through, and the coordinator writes it
                _pageCheckpointCoordinator.Begin(runState);

                // Create the shared error processing block
                var (publishErrorsIngestionBlock, publishErrorsCompletionBlock) = _publishErrorsBlocksFactory.CreateBlocks(options);

                // Process all the key changes first
                var keyChangeOutcomes = await ProcessKeyChangesToCompletionAsync(
                    changeWindow,
                    dependencyKeysByResourceKey,
                    configuration.ResourcesWithUpdatableKeys,
                    options,
                    authorizationFailureHandling,
                    publishErrorsIngestionBlock,
                    cancellationToken)
                    .ConfigureAwait(false);

                // Process all the "Upserts"
                var postOutcomes = ProcessUpsertsToCompletion(
                    configuration.MissingReferenceRecovery,
                    dependencyKeysByResourceKey,
                    options,
                    authorizationFailureHandling,
                    changeWindow,
                    publishErrorsIngestionBlock,
                    javascriptModuleFactory,
                    cancellationToken);

                // Process all the deletions
                var deleteOutcomes = await ProcessDeletesToCompletionAsync(
                    changeWindow,
                    dependencyKeysByResourceKey,
                    options,
                    authorizationFailureHandling,
                    publishErrorsIngestionBlock,
                    cancellationToken)
                    .ConfigureAwait(false);

                // Indicate to the error handling that we're done feeding it errors.
                publishErrorsIngestionBlock.Complete();

                // Wait for all errors to be published.
                _logger.Debug($"Waiting for all errors to be published.");
                publishErrorsCompletionBlock.Completion.Wait();

                // A failing error publisher no longer faults the pipeline (a faulted sink would sever its
                // links and strand producers, hanging the run); surface the recorded failure here instead --
                // the same point where a publisher fault surfaced before bounding was introduced -- so the
                // run still fails with a non-zero exit rather than reporting success with unpublished errors.
                if (_publishErrorsBlocksFactory.FirstPublishingException is not null)
                {
                    throw new PublishingFailedException(
                        "Error publishing failed, so the published error information is incomplete.",
                        PublishingFailureReason.IncompleteProcessing,
                        innerException: _publishErrorsBlocksFactory.FirstPublishingException);
                }

                EnsureProcessingWasSuccessful(keyChangeOutcomes, postOutcomes, deleteOutcomes, options);

                // Perform processing finalization activities
                var finalizationTasks = _finalizationActivities.Select(f => f.Execute()).ToArray();

                try
                {
                    await Task.WhenAll(finalizationTasks);
                }
                catch (Exception)
                {
                    _logger.Error("A finalization task failed. The last processed ChangeVersion will not be updated.");
                    throw;
                }

                // Written before the run's outcome is acted on, so that removing the state below is the last
                // word on it: stopping after the removal would write the state back (see APIPUB-142).
                await _pageCheckpointCoordinator.StopAsync().ConfigureAwait(false);

                // A document that failed is inside the change window, so the window is what gives it another
                // chance: the last change version processed is advanced only by a run that lost nothing, even
                // when the loss was tolerated by configuration (see APIPUB-120).
                if (!RunLostDocuments())
                {
                    // The same condition governs the run state: there is nothing left to resume, and leaving it
                    // behind would offer a resume of a run that lost nothing (see APIPUB-142). Removed before
                    // the change version advances so that a process dying between the two leaves the harmless
                    // half done: the next run recomputes its window from the change version it still has,
                    // rather than being offered a resume of a window that was already committed.
                    await _publishRunStateStore.DeleteAsync(cancellationToken).ConfigureAwait(false);

                    await UpdateChangeVersionAsync(configuration, changeWindow)
                        .ConfigureAwait(false);
                }
                else
                {
                    // The run the operator reads about the next morning. Naming the file and the flag here is
                    // what makes the state discoverable at all.
                    _logger.Information(
                        "This run did not finish without losing documents, so its state has been kept at '{Location}'. Re-run with --resumeLastRun=true to continue from where it got to.",
                        _publishRunStateStore.Location);
                }
            }
            catch (RateLimitRejectedException ex)
            {
                _logger.Fatal(ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                _logger.Fatal($"An unhandled exception occurred during processing: {ex}");
                throw;
            }
            finally
            {
                // Covers the paths that never reached the stop above: a run that broke partway is exactly
                // the run whose progress is worth keeping (see APIPUB-142). Stopping twice is a no-op.
                await _pageCheckpointCoordinator.StopAsync().ConfigureAwait(false);

                // Reported from the finally so that a run which failed still accounts for what it published:
                // the outcome of a partial run is exactly when an operator needs the counts (APIPUB-120).
                ReportRunSummary();

                _logger.Information($"Processing finished in {processStopwatch.Elapsed.TotalSeconds:N0} seconds.");
            }
        }

        /// <summary>
        /// Whether any document the run read is missing from the target: rejected, or read and left without an
        /// answer because the run stopped, or behind a page the source never returned. Documents abandoned by
        /// the operator's own configuration (treatForbiddenPostAsWarning) are excluded, because abandoning
        /// them was the configured intent.
        /// </summary>
        private bool RunLostDocuments()
        {
            var summary = _runSummaryCollector.GetSummary();

            return summary.SourceReadErrorCount > 0
                || summary.Resources.Any(
                    resource => resource.FailedItemCount > 0 || resource.UnresolvedItemCount > 0);
        }

        private void ReportRunSummary()
        {
            try
            {
                string summary = RunSummaryFormatter.Format(_runSummaryCollector.GetSummary());

                if (string.IsNullOrEmpty(summary))
                {
                    return;
                }

                _logger.Information("{RunSummary:l}", $"{Environment.NewLine}{summary}");
            }
            catch (Exception ex)
            {
                // Reported from a finally, so a throw here would replace the exception the run's outcome and
                // exit code are derived from. The summary is never worth that.
                _logger.Warning(ex, "The run summary could not be reported.");
            }
        }

        private async Task UpdateChangeVersionAsync(
            ChangeProcessorConfiguration configuration,
            ChangeWindow changeWindow)
        {
            var sourceDetails = _sourceConnectionDetails;
            var sinkDetails = _targetConnectionDetails;

            var configurationStoreSection = configuration.ConfigurationStoreSection;

            // If we have a name for source and target connections, write the change version
            if (!string.IsNullOrEmpty(sourceDetails.Name)
                && !string.IsNullOrEmpty(sinkDetails.Name))
            {
                if (changeWindow == null)
                {
                    _logger.Warning(
                        $"No change window was defined, so last processed change version for source connection '{sourceDetails.Name}' cannot be updated.");
                }
                else if (GetLastChangeVersionProcessed() != changeWindow.MaxChangeVersion)
                {
                    _logger.Information(
                        $"Updating last processed change version from '{GetLastChangeVersionProcessed()}' to '{changeWindow.MaxChangeVersion}' for target connection '{_lcvpTargetName}'.");

                    // Record the successful completion of the change window
                    await _changeVersionProcessedWriter.SetProcessedChangeVersionAsync(
                        sourceDetails.Name,
                        _lcvpTargetName,
                        changeWindow.MaxChangeVersion,
                        configurationStoreSection)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                if (changeWindow?.MaxChangeVersion != null && changeWindow.MaxChangeVersion != default)
                {
                    if (string.IsNullOrEmpty(sourceDetails.Name))
                    {
                        _logger.Information($"Unable to update the last change version processed because no name was provided for the source.");
                    }
                    else
                    {
                        _logger.Information($"Unable to update the last change version processed because no name was provided for the target.");
                    }

                    _logger.Information($"Last Change Version Processed for source to target: {changeWindow.MaxChangeVersion}");
                }
            }
        }

        private async Task<IDictionary<string, string[]>> PrepareResourceDependenciesAsync(
            Options options,
            AuthorizationFailureHandling[] authorizationFailureHandling)
        {
            // Get the dependencies
            var postDependencyKeysByResourceKey =
                await _resourceDependencyProvider.GetDependenciesByResourcePathAsync(options.IncludeDescriptors)
                .ConfigureAwait(false);

            // Ensure the Publishing extension is not present in dependencies -- we don't want to publish snapshots as a resource
            // NOTE: This logic is unnecessary starting with Ed-Fi ODS API v5.2
            postDependencyKeysByResourceKey.Remove("/publishing/snapshots");

            AdjustDependenciesForConfiguredAuthorizationConcerns();

            // Filter resources down to just those requested, if an explicit inclusion list provided
            if (!string.IsNullOrWhiteSpace(_sourceConnectionDetails.Include) || !string.IsNullOrWhiteSpace(_sourceConnectionDetails.IncludeOnly))
            {
                _logger.Information("Applying resource inclusions...");
                _logger.Debug($"Filtering processing to the following configured inclusion of source API resources:{Environment.NewLine}    Included (with dependencies):    {_sourceConnectionDetails.Include}{Environment.NewLine}    Included (without dependencies): {_sourceConnectionDetails.IncludeOnly}");

                var includeResourcePaths = ResourcePathHelper.ParseResourcesCsvToResourcePathArray(_sourceConnectionDetails.Include);
                var includeOnlyResourcePaths = ResourcePathHelper.ParseResourcesCsvToResourcePathArray(_sourceConnectionDetails.IncludeOnly);

                // Evaluate whether any of the included resources have a "retry" dependency
                var retryDependenciesForIncludeResourcePaths = includeResourcePaths
                    .Where(p => postDependencyKeysByResourceKey.ContainsKey($"{p}{Conventions.RetryKeySuffix}"))
                    .Select(p => $"{p}{Conventions.RetryKeySuffix}")
                    .ToArray();

                var retryDependenciesForIncludeOnlyResourcePaths = includeOnlyResourcePaths
                    .Where(p => postDependencyKeysByResourceKey.ContainsKey($"{p}{Conventions.RetryKeySuffix}"))
                    .Select(p => $"{p}{Conventions.RetryKeySuffix}")
                    .ToArray();

                postDependencyKeysByResourceKey = ApplyResourceInclusionsToDependencies(
                    postDependencyKeysByResourceKey,
                    includeResourcePaths.Concat(retryDependenciesForIncludeResourcePaths).ToArray(),
                    includeOnlyResourcePaths.Concat(retryDependenciesForIncludeOnlyResourcePaths).ToArray());

                // _logger.Information($"{postDependencyKeysByResourceKey.Count} resources to be processed after applying configuration for source API resource inclusion."); //"adding Ed-Fi dependencies.");
                //
                // var reportableResources = GetReportableResources();
                //
                // var resourceListMessage = $"The following resources are to be published:{Environment.NewLine}{string.Join(Environment.NewLine, reportableResources.Select(kvp => kvp.Key + string.Join(string.Empty, kvp.Value.Dependencies.Select(x => Environment.NewLine + "\t" + x))))}";
                //
                // if (options.WhatIf)
                // {
                //     _logger.Information(resourceListMessage);
                // }
                // else
                // {
                //     _logger.Debug(resourceListMessage);
                // }
            }

            if (!string.IsNullOrWhiteSpace(_sourceConnectionDetails.Exclude) || !string.IsNullOrWhiteSpace(_sourceConnectionDetails.ExcludeOnly))
            {
                _logger.Information("Applying resource exclusions...");
                _logger.Debug($"Filtering processing to the following configured exclusion of source API resources:{Environment.NewLine}    Excluded (along with dependents): {_sourceConnectionDetails.Exclude}{Environment.NewLine}    Excluded (dependents unaffected): {_sourceConnectionDetails.ExcludeOnly}");

                var excludeResourcePaths = ResourcePathHelper.ParseResourcesCsvToResourcePathArray(_sourceConnectionDetails.Exclude);
                var excludeOnlyResourcePaths = ResourcePathHelper.ParseResourcesCsvToResourcePathArray(_sourceConnectionDetails.ExcludeOnly);

                // Evaluate whether any of the included resources have a "retry" dependency
                var retryDependenciesForExcludeResourcePaths = excludeResourcePaths
                    .Where(p => postDependencyKeysByResourceKey.ContainsKey($"{p}{Conventions.RetryKeySuffix}"))
                    .Select(p => $"{p}{Conventions.RetryKeySuffix}")
                    .ToArray();

                var retryDependenciesForExcludeOnlyResourcePaths = excludeOnlyResourcePaths
                    .Where(p => postDependencyKeysByResourceKey.ContainsKey($"{p}{Conventions.RetryKeySuffix}"))
                    .Select(p => $"{p}{Conventions.RetryKeySuffix}")
                    .ToArray();

                postDependencyKeysByResourceKey = ApplyResourceExclusionsToDependencies(
                    postDependencyKeysByResourceKey,
                    excludeResourcePaths.Concat(retryDependenciesForExcludeResourcePaths).ToArray(),
                    excludeOnlyResourcePaths.Concat(retryDependenciesForExcludeOnlyResourcePaths).ToArray());

                // _logger.Information(
                //     $"{postDependencyKeysByResourceKey.Count} resources to be processed after removing dependent Ed-Fi resources.");
                //
                // var reportableResources = GetReportableResources();
                //
                // var resourceListMessage = $"The following resources are to be published:{Environment.NewLine}{string.Join(Environment.NewLine, reportableResources.Select(kvp => kvp.Key + string.Join(string.Empty, kvp.Value.Dependencies.Select(x => Environment.NewLine + "\t" + x))))}";
                //
                // if (options.WhatIf)
                // {
                //     _logger.Information(resourceListMessage);
                // }
                // else
                // {
                //     _logger.Debug(resourceListMessage);
                // }
            }

            // else
            // {
            //     // Was non-filtered list of resources to be published requested?
            //     if (options.WhatIf)
            //     {
            //         var reportableResources = GetReportableResources();
            //         var resourceListMessage = $"The following resources are to be published:{Environment.NewLine}{string.Join(Environment.NewLine, reportableResources.Select(kvp => kvp.Key + string.Join(string.Empty, kvp.Value.Dependencies.Select(x => Environment.NewLine + "\t" + x))))}";
            //         _logger.Information(resourceListMessage);
            //     }
            // }

            // Remove any #retry entries if they have no dependencies.
            var retryKeys = postDependencyKeysByResourceKey.Keys.Where(k => k.EndsWith(Conventions.RetryKeySuffix)).ToArray();

            foreach (string retryKey in retryKeys)
            {
                if (postDependencyKeysByResourceKey[retryKey].Length == 0)
                {
                    _logger.Debug($"Removing entry for '{retryKey}' since it has no dependencies.");
                    postDependencyKeysByResourceKey.Remove(retryKey);
                }
            }

            _logger.Information($"{postDependencyKeysByResourceKey.Count} resources to be processed after applying configuration for source API resource inclusions and/or exclusions.");

            var reportableResources = GetReportableResources();

            var resourceListMessage = $"The following resources are to be published:{Environment.NewLine}{string.Join(Environment.NewLine, reportableResources.Select(kvp => kvp.Key + string.Join(string.Empty, kvp.Value.Select(x => Environment.NewLine + "\t" + x))))}";

            // if (options.WhatIf)
            // {
            _logger.Information(resourceListMessage);
            // }
            // else
            // {
            // _logger.Debug(resourceListMessage);
            // }

            return postDependencyKeysByResourceKey;

            void AdjustDependenciesForConfiguredAuthorizationConcerns()
            {
                // Skip entries that reference resources unknown to the source's dependency graph (e.g. a
                // "/ed-fi/parents" entry against a Data Standard 5.x source, where the resource is
                // "/ed-fi/contacts"). Registering such an entry used to crash the run with a
                // KeyNotFoundException when the retry node's prerequisite was looked up for streaming.
                var applicableAuthorizationFailureHandling = authorizationFailureHandling
                    .Where(
                        x =>
                        {
                            var missingPaths = new[] { x.Path }
                                .Concat(x.UpdatePrerequisitePaths)
                                .Where(path => !postDependencyKeysByResourceKey.ContainsKey(path))
                                .ToArray();

                            if (missingPaths.Length > 0)
                            {
                                _logger.Warning(
                                    "The authorizationFailureHandling entry for '{Path}' will be ignored because the following resource path(s) do not exist in the source API's dependency graph (the entry may target a different Data Standard version): {MissingPaths}",
                                    x.Path,
                                    string.Join(", ", missingPaths));

                                return false;
                            }

                            return true;
                        })
                    .ToArray();

                // Adjust dependencies for authorization failure handling metadata
                var dependencyAdjustments = applicableAuthorizationFailureHandling
                    .Select(x => new
                    {
                        RetryResourceKey = $"{x.Path}{Conventions.RetryKeySuffix}",
                        UpdatePrerequisiteResourceKeys = x.UpdatePrerequisitePaths,
                        AffectedDependencyEntryKeys =
                            postDependencyKeysByResourceKey
                                .Where(kvp => kvp.Value.Contains(x.Path)
                                    && !x.UpdatePrerequisitePaths.Any(preReq => kvp.Key.Equals(preReq, StringComparison.Ordinal)))
                                .Select(kvp => kvp.Key)
                                .ToList()
                    })
                    .ToList();

                // Apply dependency adjustments
                foreach (var dependencyAdjustment in dependencyAdjustments)
                {
                    foreach (var dependencyEntryKey in dependencyAdjustment.AffectedDependencyEntryKeys)
                    {
                        postDependencyKeysByResourceKey[dependencyEntryKey] =
                            postDependencyKeysByResourceKey[dependencyEntryKey]
                                .Concat(new[] { dependencyAdjustment.RetryResourceKey })
                                .ToArray();
                    }

                    // Add retry dependencies to primary resource
                    postDependencyKeysByResourceKey[dependencyAdjustment.RetryResourceKey] =
                        dependencyAdjustment.UpdatePrerequisiteResourceKeys;
                }
            }

            IDictionary<string, string[]> ApplyResourceExclusionsToDependencies(
                IDictionary<string, string[]> dependenciesByResourcePath,
                string[] excludeResourcePaths,
                string[] excludeOnlyResourcePaths)
            {
                var resourcesToInclude = new HashSet<string>(dependenciesByResourcePath.Keys, StringComparer.OrdinalIgnoreCase);
                var allExclusionTraceEntries = new List<string>();

                foreach (string excludedResourcePath in excludeResourcePaths)
                {
                    allExclusionTraceEntries.Add(
                        $"Excluding resource '{excludedResourcePath}' and its dependents...");

                    var exclusionTraceEntries = new List<string>();

                    RemoveDependentResources(excludedResourcePath, exclusionTraceEntries);

                    allExclusionTraceEntries.AddRange(exclusionTraceEntries.Distinct());
                }

                foreach (string excludeOnlyResourcePath in excludeOnlyResourcePaths)
                {
                    allExclusionTraceEntries.Add(
                        $"Excluding resource '{excludeOnlyResourcePath}' leaving dependents intact...");

                    resourcesToInclude.Remove(excludeOnlyResourcePath);
                }

                var filteredResources = new Dictionary<string, string[]>(
                    dependenciesByResourcePath.Where(kvp => resourcesToInclude.Contains(kvp.Key)),
                    StringComparer.OrdinalIgnoreCase);

                // Remove dependencies on items that have not been included in publishing
                foreach (var resourceItem in filteredResources.ToArray())
                {
                    filteredResources[resourceItem.Key] =
                        resourceItem.Value.Where(dp => filteredResources.ContainsKey(dp)).ToArray();
                }

                if (_logger.IsEnabled(LogEventLevel.Debug))
                {
                    if (allExclusionTraceEntries.Any())
                    {
                        _logger.Debug(
                            $"Resources exclusions were processed, as follows:{Environment.NewLine}{string.Join(Environment.NewLine, allExclusionTraceEntries)}");
                    }
                    else
                    {
                        _logger.Debug("No resources exclusions were applied.");
                    }
                }

                return filteredResources;

                void RemoveDependentResources(string resourcePath, List<string> exclusionTraceEntries)
                {
                    resourcesToInclude.Remove(resourcePath);

                    var dependentResourcePaths = dependenciesByResourcePath
                        .Where(kvp => kvp.Value.Contains(resourcePath))
                        .Select(kvp => kvp.Key);

                    foreach (string dependentResourcePath in dependentResourcePaths)
                    {
                        if (!dependentResourcePath.EndsWith("Descriptors"))
                        {
                            exclusionTraceEntries.Add(
                                $"   Removing dependent '{dependentResourcePath}' of '{resourcePath}'...");
                        }

                        RemoveDependentResources(dependentResourcePath, exclusionTraceEntries);
                    }
                }
            }

            IDictionary<string, string[]> ApplyResourceInclusionsToDependencies(
                IDictionary<string, string[]> dependenciesByResourcePath,
                string[] includeResourcePaths, string[] includeOnlyResourcePaths)
            {
                var resourcesToInclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var allInclusionTraceEntries = new List<string>();

                foreach (string includeResourcePath in includeResourcePaths)
                {
                    allInclusionTraceEntries.Add(
                        $"Including resource '{includeResourcePath}' and its dependencies...");

                    var inclusionTraceEntries = new List<string>();

                    AddDependencyResources(includeResourcePath, inclusionTraceEntries);

                    allInclusionTraceEntries.AddRange(inclusionTraceEntries.Distinct());
                }

                // Ensure the resources (without any additional dependencies) entries are also preserved
                foreach (string includeOnlyResourcePath in includeOnlyResourcePaths)
                {
                    allInclusionTraceEntries.Add($"Including resource '{includeOnlyResourcePath}' without its dependencies...");

                    resourcesToInclude.Add(includeOnlyResourcePath);
                }

                var filteredResources = new Dictionary<string, string[]>(
                    dependenciesByResourcePath.Where(kvp => resourcesToInclude.Contains(kvp.Key)),
                        StringComparer.OrdinalIgnoreCase);

                // Remove dependencies on items that have not been included in publishing
                foreach (var resourceItem in filteredResources.ToArray())
                {
                    filteredResources[resourceItem.Key] =
                        resourceItem.Value.Where(dp => filteredResources.ContainsKey(dp)).ToArray();
                }

                if (_logger.IsEnabled(LogEventLevel.Debug))
                {
                    if (allInclusionTraceEntries.Count > 0)
                    {
                        _logger.Debug(
                            $"Dependency resources were included, as follows:{Environment.NewLine}{string.Join(Environment.NewLine, allInclusionTraceEntries)}");
                    }
                    else
                    {
                        _logger.Debug("No dependency resources were included.");
                    }
                }

                return filteredResources;

                void AddDependencyResources(string resourcePath, List<string> inclusionTraceEntries)
                {
                    resourcesToInclude.Add(resourcePath);

                    foreach (string dependencyResourcePath in dependenciesByResourcePath[resourcePath])
                    {
                        if (!dependencyResourcePath.EndsWith("Descriptors"))
                        {
                            inclusionTraceEntries.Add(
                                $"   Adding dependency '{dependencyResourcePath}' of '{resourcePath}'...");
                        }

                        AddDependencyResources(dependencyResourcePath, inclusionTraceEntries);
                    }
                }
            }

            List<KeyValuePair<string, string[]>> GetReportableResources()
            {
                return postDependencyKeysByResourceKey
                    .Where(e => !e.Key.EndsWith("Descriptors") && !e.Key.EndsWith(Conventions.RetryKeySuffix))
                    .OrderBy(e => e.Key)
                    .ToList();
            }
        }

        /// <summary>
        /// Loads what a previous run left behind, when a resume was asked for and what was left behind
        /// describes this same work. Returns null when the run should start from the beginning. Every refusal
        /// is reported at Warning: an operator who asked to resume needs to be told they did not (APIPUB-142).
        /// </summary>
        private async Task<PublishRunState> TryResumeRunStateAsync(Options options, CancellationToken cancellationToken)
        {
            if (!options.ResumeLastRun)
            {
                return null;
            }

            var storedState = await _publishRunStateStore.TryLoadAsync(cancellationToken).ConfigureAwait(false);

            if (storedState is null)
            {
                _logger.Warning(
                    "A resume was requested but no run state was found at '{Location}'. The run will start from the beginning.",
                    _publishRunStateStore.Location);

                return null;
            }

            if (!storedState.Matches(
                    _sourceConnectionDetails.Name,
                    _targetConnectionDetails.Name,
                    options.LastChangeVersionProcessedNamespace,
                    out string mismatchReason))
            {
                _logger.Warning(
                    "The run state at '{Location}' cannot be resumed because {MismatchReason:l}. The run will start from the beginning.",
                    _publishRunStateStore.Location, mismatchReason);

                return null;
            }

            // What the resume is actually going to save. Without it the operator is told a resume happened and
            // nothing about what it skipped, which is half of what the feature is for.
            var recordedPartitions = storedState.Resources
                .SelectMany(resource => resource.Partitions)
                .ToArray();

            var confirmedPartitions = recordedPartitions
                .Where(partition => !string.IsNullOrEmpty(partition.LastCompletedPageToken))
                .ToArray();

            _logger.Information(
                "Resuming: {ResourceCount} resource(s) carry recorded positions, {ConfirmedPartitionCount} of {PartitionCount} partition(s) restart at a confirmed page (the furthest at page {FurthestPage}); that page is read a second time and the pages before it are not. Everything else is read in full.",
                storedState.Resources.Count,
                confirmedPartitions.Length,
                recordedPartitions.Length,
                confirmedPartitions.Length == 0 ? 0 : confirmedPartitions.Max(partition => partition.LastCompletedPageNumber));

            if (storedState.GetPinnedChangeWindow() is { } pinnedChangeWindow)
            {
                _logger.Information(
                    "Resuming run '{RunId}' started at {StartedAt:u}, replaying its change window of {MinChangeVersion} to {MaxChangeVersion}.",
                    storedState.RunId, storedState.StartedAt, pinnedChangeWindow.MinChangeVersion, pinnedChangeWindow.MaxChangeVersion);
            }
            else
            {
                _logger.Information(
                    "Resuming run '{RunId}' started at {StartedAt:u}. It had no change window, so the whole source is in scope as it was for that run.",
                    storedState.RunId, storedState.StartedAt);
            }

            return storedState;
        }

        private async Task<ChangeWindow> EstablishChangeWindowAsync()
        {
            // Get the current change version of the source database (or snapshot database)
            long? currentSourceChangeVersion =
                await _sourceCurrentChangeVersionProvider.GetCurrentChangeVersionAsync().ConfigureAwait(false);

            // Establish change window
            ChangeWindow changeWindow = null;

            if (currentSourceChangeVersion.HasValue)
            {
                changeWindow = new ChangeWindow
                {
                    MinChangeVersion = 1 + GetLastChangeVersionProcessed(),
                    MaxChangeVersion = currentSourceChangeVersion.Value
                };
            }

            return changeWindow;
        }

        private long GetLastChangeVersionProcessed()
        {
            // If an explicit value was provided, use that first
            if (_sourceConnectionDetails.LastChangeVersionProcessed.HasValue)
            {
                return _sourceConnectionDetails.LastChangeVersionProcessed.Value;
            }

            // Fall back to using the pre-configured change version
            return _sourceConnectionDetails
                .LastChangeVersionProcessedByTargetName
                .GetValueOrDefault(_lcvpTargetName);
        }

        private ResourceStreamingOutcome[] ProcessUpsertsToCompletion(
            MissingReferenceRecovery[] missingReferenceRecovery,
            IDictionary<string, string[]> postDependenciesByResourcePath,
            Options options,
            AuthorizationFailureHandling[] authorizationFailureHandling,
            ChangeWindow changeWindow,
            ITargetBlock<ErrorItemMessage> errorPublishingBlock,
            Func<string> javascriptModuleFactory,
            CancellationToken cancellationToken)
        {
            using var processingSemaphore = new SemaphoreSlim(
                options.MaxDegreeOfParallelismForResourceProcessing,
                options.MaxDegreeOfParallelismForResourceProcessing);

            var initiator = _publishingStageInitiatorByStage[PublishingStage.Upserts];

            // Errors are routed through the stage's own tally block so that each one is counted against the
            // stage it happened in before reaching the shared error publishing path (see APIPUB-120).
            var stageErrorsBlock = _publishErrorsBlocksFactory.CreateStageErrorTallyBlock(
                PublishingStage.Upserts,
                errorPublishingBlock,
                options);

            var processingContext = new ProcessingContext(
                changeWindow,
                postDependenciesByResourcePath,
                stageErrorsBlock,
                processingSemaphore,
                options,
                authorizationFailureHandling,
                Array.Empty<string>(),
                javascriptModuleFactory,
                null)
            {
                MissingReferenceRecovery = missingReferenceRecovery,
            };

            // Start processing resources in dependency order
            var streamingPagesOfPostsByResourcePath = initiator.Start(processingContext, cancellationToken);

            // Wait for all upsert publishing to finish
            var postOutcomes = WaitForResourceStreamingToComplete(
                "upserts",
                streamingPagesOfPostsByResourcePath,
                processingSemaphore,
                options);

            // Every producer of this stage has finished, so the stage's errors can be drained and counted
            stageErrorsBlock.Complete();
            stageErrorsBlock.Completion.Wait();

            return postOutcomes;
        }

        private async Task<ResourceStreamingOutcome[]> ProcessDeletesToCompletionAsync(
            ChangeWindow changeWindow,
            IDictionary<string, string[]> postDependenciesByResourcePath,
            Options options,
            AuthorizationFailureHandling[] authorizationFailureHandling,
            ITargetBlock<ErrorItemMessage> errorPublishingBlock,
            CancellationToken cancellationToken)
        {
            // Only process deletes if we are using a specific Change Window
            if (changeWindow == null)
            {
                _logger.Information($"No change window was defined, so no delete processing will be performed.");
                return Array.Empty<ResourceStreamingOutcome>();
            }

            if (changeWindow.MinChangeVersion <= 1 && !options.ProcessDeletesAndKeyChangesOnFullPublish)
            {
                _logger.Information($"Change window starting value indicates all values are being published, and so there is no need to perform delete processing.");
                return Array.Empty<ResourceStreamingOutcome>();
            }

            ResourceStreamingOutcome[] deleteOutcomes = Array.Empty<ResourceStreamingOutcome>();

            // Invert the dependencies for use in deletion, excluding descriptors (if present) and the special #Retry nodes
            var deleteDependenciesByResourcePath = InvertDependencies(postDependenciesByResourcePath,
                path => path.EndsWith("Descriptors") || path.EndsWith(Conventions.RetryKeySuffix));

            if (deleteDependenciesByResourcePath.Any())
            {
                // Probe for deletes support
                string probeResourceKey = deleteDependenciesByResourcePath.First().Key;
                var supportsDeletes = await _sourceCapabilities.SupportsDeletesAsync(probeResourceKey);

                if (supportsDeletes)
                {
                    // _logger.Debug($"Probe response status was '{probeResponse.StatusCode}'. Initiating delete processing.");

                    using var processingSemaphore = new SemaphoreSlim(
                        options.MaxDegreeOfParallelismForResourceProcessing,
                        options.MaxDegreeOfParallelismForResourceProcessing);

                    var stageErrorsBlock = _publishErrorsBlocksFactory.CreateStageErrorTallyBlock(
                        PublishingStage.Deletes,
                        errorPublishingBlock,
                        options);

                    var processingContext = new ProcessingContext(
                        changeWindow,
                        deleteDependenciesByResourcePath,
                        stageErrorsBlock,
                        processingSemaphore,
                        options,
                        authorizationFailureHandling,
                        Array.Empty<string>(),
                        null,
                        EdFiApiConstants.DeletesPathSuffix);

                    var initiator = _publishingStageInitiatorByStage[PublishingStage.Deletes];

                    var streamingPagesOfDeletesByResourcePath = initiator.Start(processingContext, cancellationToken);

                    // Wait for everything to finish
                    deleteOutcomes = WaitForResourceStreamingToComplete(
                        "deletes",
                        streamingPagesOfDeletesByResourcePath,
                        processingSemaphore,
                        options);

                    stageErrorsBlock.Complete();
                    await stageErrorsBlock.Completion.ConfigureAwait(false);
                }
                else
                {
                    _logger.Warning($"Source indicated a lack of support for deletes. Delete processing cannot be performed.");
                }
            }

            return deleteOutcomes;
        }

        private async Task<ResourceStreamingOutcome[]> ProcessKeyChangesToCompletionAsync(
            ChangeWindow changeWindow,
            IDictionary<string, string[]> dependencyKeysByResourceKey,
            string[] resourcesWithUpdatableKeys,
            Options options,
            AuthorizationFailureHandling[] authorizationFailureHandling,
            ITargetBlock<ErrorItemMessage> errorPublishingBlock,
            CancellationToken cancellationToken)
        {
            // Only process key changes if we are using a specific Change Window
            if (changeWindow == null)
            {
                _logger.Information($"No change window was defined, so no key change processing will be performed.");
                return Array.Empty<ResourceStreamingOutcome>();
            }

            if (changeWindow.MinChangeVersion <= 1 && !options.ProcessDeletesAndKeyChangesOnFullPublish)
            {
                _logger.Information($"Change window starting value indicates all values are being published, and so there is no need to perform key change processing.");
                return Array.Empty<ResourceStreamingOutcome>();
            }

            ResourceStreamingOutcome[] keyChangeOutcomes = Array.Empty<ResourceStreamingOutcome>();

            if (resourcesWithUpdatableKeys.Any())
            {
                var keyChangeDependenciesByResourcePath = GetKeyChangeDependencies(dependencyKeysByResourceKey, resourcesWithUpdatableKeys);

                // Probe for key changes support (using first by name sorted alphabetically for deterministic behavior)
                string probeResourceKey = keyChangeDependenciesByResourcePath.Keys.MinBy(x => x);

                if (probeResourceKey == null)
                {
                    _logger.Information($"None of the API resources configured to allow key changes were found in the resources to be processed (based on the resource dependency metadata).");

                    return Array.Empty<ResourceStreamingOutcome>();
                }

                var supportsKeyChanges = await _sourceCapabilities.SupportsKeyChangesAsync(probeResourceKey);

                if (supportsKeyChanges)
                {
                    _logger.Debug($"Source supports key changes. Initiating key changes processing.");

                    using var processingSemaphore = new SemaphoreSlim(
                        options.MaxDegreeOfParallelismForResourceProcessing,
                        options.MaxDegreeOfParallelismForResourceProcessing);

                    var stageErrorsBlock = _publishErrorsBlocksFactory.CreateStageErrorTallyBlock(
                        PublishingStage.KeyChanges,
                        errorPublishingBlock,
                        options);

                    var processingContext = new ProcessingContext(
                        changeWindow,
                        keyChangeDependenciesByResourcePath,
                        stageErrorsBlock,
                        processingSemaphore,
                        options,
                        authorizationFailureHandling,
                        resourcesWithUpdatableKeys,
                        null,
                        EdFiApiConstants.KeyChangesPathSuffix
                    );

                    var initiator = _publishingStageInitiatorByStage[PublishingStage.KeyChanges];

                    var streamingPagesOfKeyChangesByResourcePath = initiator.Start(processingContext, cancellationToken);

                    // Wait for everything to finish
                    keyChangeOutcomes = WaitForResourceStreamingToComplete(
                        "key changes",
                        streamingPagesOfKeyChangesByResourcePath,
                        processingSemaphore,
                        options);

                    stageErrorsBlock.Complete();
                    await stageErrorsBlock.Completion.ConfigureAwait(false);
                }
                else
                {
                    _logger.Warning($"Source indicated a lack of support for key changes. Key change processing cannot be performed.");
                }
            }

            return keyChangeOutcomes;
        }

        /// <summary>
        /// Gets a new dictionary of dependencies for processing that are limited to just the resources that can have their keys updated.
        /// </summary>
        /// <param name="postDependenciesByResourcePath"></param>
        /// <param name="resourcesWithUpdatableKeys"></param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        private IDictionary<string, string[]> GetKeyChangeDependencies(IDictionary<string, string[]> postDependenciesByResourcePath, string[] resourcesWithUpdatableKeys)
        {
            // Copy the dependencies before modifying them
            var keyChangeDependenciesByResourcePath = new Dictionary<string, string[]>(postDependenciesByResourcePath);

            int infiniteLoopProtectionThreshold = keyChangeDependenciesByResourcePath.Count();
            int i = 0;

            while (i < infiniteLoopProtectionThreshold)
            {
                // Identify all resources that have no more dependencies (except retained dependencies)
                // (Retained dependencies are resources that have updatable keys and must be retained in the graph through flattening operations)
                var resourcesWithoutRetainedDependencies = keyChangeDependenciesByResourcePath
                    .Where(kvp => !kvp.Value.Except(resourcesWithUpdatableKeys).Any())
                    .Select(kvp => kvp.Key)
                    .Except(resourcesWithUpdatableKeys)
                    .ToArray();

                // Exit processing if there are no more resources that can be removed from the dependency graph
                if (!resourcesWithoutRetainedDependencies.Any())
                {
                    break;
                }

                var retainedDependenciesByResourcePath = new Dictionary<string, string[]>();

                // Iterate through all the resources that have no more dependencies (except retain dependencies)
                foreach (var resourcePathToBeRemoved in resourcesWithoutRetainedDependencies)
                {
                    var dependenciesWithUpdatableKeys = keyChangeDependenciesByResourcePath[resourcePathToBeRemoved]
                        .Intersect(resourcesWithUpdatableKeys)
                        .ToArray();

                    if (dependenciesWithUpdatableKeys.Any())
                    {
                        // Capture the dependencies of this resource that must be retained (used in place of dependencies on the resource being removed)
                        retainedDependenciesByResourcePath.Add(resourcePathToBeRemoved, dependenciesWithUpdatableKeys);
                    }

                    // Remove the resource from the graph
                    keyChangeDependenciesByResourcePath.Remove(resourcePathToBeRemoved);
                }

                // Iterate through the remaining graph resources
                foreach (var kvp in keyChangeDependenciesByResourcePath.ToArray())
                {
                    // Skip if the current resource doesn't have any dependencies on the resource that was just removed
                    if (!kvp.Value.Intersect(resourcesWithoutRetainedDependencies).Any())
                    {
                        continue;
                    }

                    // Identify dependencies of the current resource on any of the resources that were just removed that have retained dependencies (dependencies with updatable keys)
                    var dependenciesNeedingFlattening = retainedDependenciesByResourcePath.Keys.Intersect(kvp.Value).ToArray();

                    foreach (var dependencyToFlatten in dependenciesNeedingFlattening)
                    {
                        // Rebuild the array of dependencies...
                        keyChangeDependenciesByResourcePath[kvp.Key] =
                            // Starting with all the current dependencies
                            kvp.Value
                            // Exclude the dependency for the resource that was removed from the graph
                            .Except(new[] { dependencyToFlatten })
                            // Add in that resource's retained dependencies here (flattening/simplifying the dependency graph for processing)
                            .Concat(retainedDependenciesByResourcePath[dependencyToFlatten])
                            .ToArray();
                    }

                    // Ensure all the dependencies for resources being removed have been removed
                    keyChangeDependenciesByResourcePath[kvp.Key] = kvp.Value.Except(resourcesWithoutRetainedDependencies).ToArray();
                }

                i++;
            }

            if (i == infiniteLoopProtectionThreshold && i != 1)
            {
                // This should never happen
                throw new Exception(
                    "Unable to reduce resource dependencies for processing key changes as expected (the infinite loop threshold was exceeded during processing).");
            }

            return keyChangeDependenciesByResourcePath;
        }

        private void EnsureProcessingWasSuccessful(
            ResourceStreamingOutcome[] keyChangeOutcomes,
            ResourceStreamingOutcome[] postOutcomes,
            ResourceStreamingOutcome[] deleteOutcomes,
            Options options)
        {
            long publishedErrorCount = _errorPublisher.GetPublishedErrorCount();

            if (publishedErrorCount > 0)
            {
                _logger.Error($"{publishedErrorCount} unrecoverable errors occurred during resource item processing -- last change version will not be updated for this connection.");
            }

            var incompleteKeyChanges = GetIncomplete(keyChangeOutcomes, "key change");
            var incompletePosts = GetIncomplete(postOutcomes, "upsert");
            var incompleteDeletes = GetIncomplete(deleteOutcomes, "delete");

            var incompleteOutcomes = incompleteKeyChanges
                .Concat(incompletePosts)
                .Concat(incompleteDeletes)
                .ToArray();

            // A run that broke is reported separately from one that finished with rejected documents: the
            // first says nothing about what was published, while the second accounts for every document.
            if (incompleteOutcomes.Length > 0)
            {
                var faultExceptions = incompleteOutcomes
                    .Where(outcome => outcome.Exception is not null)
                    .Select(outcome => (Exception)outcome.Exception)
                    .ToArray();

                throw new PublishingFailedException(
                    $"Processing did not complete successfully: {incompleteOutcomes.Length} resource(s) did not run to completion ({DescribeIncompleteResources(incompleteOutcomes)}).",
                    PublishingFailureReason.IncompleteProcessing,
                    publishedErrorCount,
                    incompleteOutcomes.Length,
                    faultExceptions.Length switch
                    {
                        0 => null,
                        1 => faultExceptions[0],
                        _ => new AggregateException(faultExceptions),
                    });
            }

            if (publishedErrorCount == 0)
            {
                return;
            }

            var summary = _runSummaryCollector.GetSummary();

            // A source that could not be read is never tolerable, whatever the threshold says: the documents
            // behind a failed page or item count were never attempted and their number is not known, so a run
            // that swallowed one would be reporting success over an unknown loss -- the very defect this work
            // is about (see APIPUB-120).
            if (summary.SourceReadErrorCount > 0)
            {
                throw new PublishingFailedException(
                    $"Processing completed, but {summary.SourceReadErrorCount} source read error(s) mean an unknown number of documents was never attempted (of {publishedErrorCount} error(s) in total).",
                    PublishingFailureReason.IncompleteProcessing,
                    publishedErrorCount);
            }

            // Counted in documents rather than in error records, because a resource republished by the
            // authorization retry pass reports an error for each pass, and the operator's threshold is about
            // documents the target does not have.
            long rejectedDocumentCount = summary.Resources.Sum(resource => resource.FailedItemCount);

            if (rejectedDocumentCount == 0)
            {
                return;
            }

            // Best-effort publishing is opt-in, and the threshold is explicit rather than implied: without
            // it, a single rejected document and a run that lost 150,000 of them are indistinguishable to
            // an unattended caller.
            if (options.ToleratedItemErrorCount == -1 || rejectedDocumentCount <= options.ToleratedItemErrorCount)
            {
                _logger.Warning(
                    "{RejectedDocumentCount} document(s) were rejected by the target, which is within the configured tolerance ({ToleratedItemErrorCount}, where -1 tolerates any number), so the run is reported as successful. The last change version processed was not advanced, so the next run republishes this change window, including the documents that failed.",
                    rejectedDocumentCount,
                    options.ToleratedItemErrorCount);

                return;
            }

            throw new PublishingFailedException(
                $"Processing completed, but {rejectedDocumentCount} document(s) were not published.",
                PublishingFailureReason.ItemErrors,
                rejectedDocumentCount);

            static string DescribeIncompleteResources(ResourceStreamingOutcome[] outcomes)
            {
                const int MaxNamedResources = 10;

                string named = string.Join(
                    ", ",
                    outcomes.Take(MaxNamedResources).Select(outcome => $"{outcome.ResourcePath} [{outcome.Status}]"));

                return outcomes.Length <= MaxNamedResources
                    ? named
                    : $"{named}, and {outcomes.Length - MaxNamedResources} more";
            }

            ResourceStreamingOutcome[] GetIncomplete(ResourceStreamingOutcome[] outcomes, string activityDescription)
            {
                var incomplete = outcomes.Where(outcome => !outcome.RanToCompletion).ToArray();

                if (incomplete.Length > 0)
                {
                    _logger.Error($"{incomplete.Length} resource {activityDescription} tasks did not run to completion successfully -- last change version processed will not be updated for this connection.");
                }

                return incomplete;
            }
        }

        /// <summary>
        /// Inverts the dependencies so that delete operations can be performed in the correct order.
        /// </summary>
        /// <param name="postDependenciesByResourcePath">The dependencies used for the POST operations.</param>
        /// <param name="excludeResourcePath">A delegate indicating whether a particular resource path should be excluded
        /// from the delete processing.</param>
        /// <returns>The dependencies for performing the delete operations.</returns>
        private IDictionary<string, string[]> InvertDependencies(
            IDictionary<string, string[]> postDependenciesByResourcePath,
            Func<string, bool> excludeResourcePath)
        {
            var reverseDependencyTuples =
                postDependenciesByResourcePath
                    .SelectMany(kvp => kvp.Value.Select(x => (x, kvp.Key)))
                    .Where(tuple => !excludeResourcePath(tuple.Key) && !excludeResourcePath(tuple.x));

            var allResourceTuples =
                postDependenciesByResourcePath
                    .Select(kvp => (kvp.Key, null as string))
                    .Where(tuple => !excludeResourcePath(tuple.Key));

            var deleteDependenciesByResourcePath =
                reverseDependencyTuples
                    .Concat(allResourceTuples)
                    .GroupBy(x => x.Item1)
                    .ToDictionary(
                        g => g.Key,
                        g => g
                            .Where(x => !string.IsNullOrEmpty(x.Item2))
                            .Select(x => x.Item2)
                            .ToArray(),
                        StringComparer.OrdinalIgnoreCase);

            return deleteDependenciesByResourcePath;
        }


        private ResourceStreamingOutcome[] WaitForResourceStreamingToComplete(
            string activityDescription,
            IDictionary<string, StreamingPagesItem> streamingPagesByResourcePath,
            SemaphoreSlim processingSemaphore,
            Options options)
        {
            var completedStreamingPagesByResourcePath = new Dictionary<string, ResourceStreamingOutcome>(StringComparer.OrdinalIgnoreCase);

            _logger.Information($"Waiting for {streamingPagesByResourcePath.Count} {activityDescription} streaming sources to complete...");

            var lastProgressUpdate = DateTime.Now;

            while (streamingPagesByResourcePath.Any())
            {
                string[] resourcePaths = streamingPagesByResourcePath.Keys.OrderBy(x => x).ToArray();

                if (DateTime.Now - lastProgressUpdate > TimeSpan.FromSeconds(options.StreamingPagesWaitDurationSeconds))
                {
                    int paddedDisplayLength = resourcePaths.Max(x => x.Length) + 2;

                    var remainingResources = resourcePaths.Select(rp => new
                    {
                        ResourcePath = rp,
                        DependentItems = streamingPagesByResourcePath[rp].DependencyPaths.Where(streamingPagesByResourcePath.ContainsKey).ToArray()
                    })
                        .Select(x => new
                        {
                            ResourcePath = x.ResourcePath,
                            DependentItems = x.DependentItems,
                            Count = x.DependentItems.Length
                        }).ToArray();

                    var resourcesBeingProcessed = remainingResources
                        .Where(x => x.Count == 0)
                        .OrderBy(x => x.ResourcePath)
                        .ToArray();

                    var itemsMessage = new StringBuilder();

                    itemsMessage.AppendLine($"The following {resourcesBeingProcessed.Length} resources are processing (or ready for processing):");

                    foreach (var resource in resourcesBeingProcessed)
                    {
                        itemsMessage.Append("    ");
                        itemsMessage.AppendLine($"{GetResourcePathDisplayText(resource.ResourcePath)}");
                    }

                    var resourcesWaiting = remainingResources
                        .Where(x => x.Count > 0)
                        .OrderBy(x => x.ResourcePath)
                        .ToArray();

                    if (resourcesWaiting.Length > 0)
                    {
                        itemsMessage.AppendLine();
                        itemsMessage.AppendLine($"The following {resourcesWaiting.Length} resources are waiting for dependencies to complete:");

                        foreach (var resource in resourcesWaiting)
                        {
                            itemsMessage.Append("    ");
                            itemsMessage.AppendLine($"{GetResourcePathDisplayText(resource.ResourcePath, paddedDisplayLength)} ({resource.DependentItems.Length} dependencies remaining --> {Truncate(string.Join(", ", resource.DependentItems.Select(x => GetResourcePathDisplayText(x))), 50)})");
                        }
                    }

                    string Truncate(string text, int length)
                    {
                        if (text.Length <= length)
                        {
                            return text;
                        }

                        return text.Substring(0, length) + "...";
                    }

                    string GetResourcePathDisplayText(string resourcePath, int padToLength = 0)
                    {
                        string[] parts = resourcePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

                        string displayName;

                        if (parts[0] == "ed-fi")
                        {
                            displayName = parts[1];
                        }
                        else
                        {
                            displayName = $"{parts[1]} ({parts[0]})";
                        }

                        if (padToLength == 0)
                        {
                            return displayName;
                        }

                        return $"{displayName}{new string(' ', (padToLength + 2) - displayName.Length)}";
                    }

                    string logMessage = $"Waiting for the {activityDescription} streaming of {resourcePaths.Length} resources to complete...{Environment.NewLine}{itemsMessage}";

                    if (_logger.IsEnabled(LogEventLevel.Debug))
                    {
                        _logger.Debug(logMessage);
                    }
                    else
                    {
                        _logger.Information(logMessage);
                    }

                    lastProgressUpdate = DateTime.Now;
                }

                int completedIndex = Task.WaitAny(
                    resourcePaths.Select(k => streamingPagesByResourcePath[k].CompletionBlock.Completion).ToArray(),
                    TimeSpan.FromSeconds(options.StreamingPagesWaitDurationSeconds));

                if (completedIndex >= 0)
                {
                    // Check for unhandled task failure
                    var resourcePath = resourcePaths.ElementAt(completedIndex);
                    var streamingPagesItem = streamingPagesByResourcePath[resourcePath];

                    var blockCompletion = streamingPagesItem.CompletionBlock.Completion;

                    if (blockCompletion.IsFaulted)
                    {
                        _logger.Fatal($"Streaming task failure for {resourcePath}: {blockCompletion.Exception}");
                    }

                    // The exception is retained alongside the status because it is the only record of why
                    // the resource failed, and a failed run has to be able to name its cause (APIPUB-120).
                    completedStreamingPagesByResourcePath.Add(
                        resourcePath,
                        new ResourceStreamingOutcome(resourcePath, blockCompletion.Status, blockCompletion.Exception));

                    streamingPagesItem.CompletionBlock = null;

                    streamingPagesByResourcePath.Remove(resourcePaths[completedIndex]);

                    if (_logger.IsEnabled(LogEventLevel.Debug))
                    {
                        _logger.Debug($"Streaming of '{resourcePaths[completedIndex]}' completed. Releasing a processing slot ({processingSemaphore.CurrentCount} slots currently available)...");
                    }

                    _logger.Information($"Streaming of '{resourcePaths[completedIndex]}' completed. {streamingPagesByResourcePath.Count} resource(s) remaining. {processingSemaphore.CurrentCount + 1} processing slot(s) soon to be available.");

                    try
                    {
                        processingSemaphore.Release();
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning($"Attempt to release the semaphore resulted in an exception: {ex}");
                    }
                }
            }

            return completedStreamingPagesByResourcePath
                .Select(kvp => kvp.Value)
                .ToArray();
        }
    }

    public record ProcessingContext(
        ChangeWindow ChangeWindow,
        IDictionary<string, string[]> DependencyKeysByResourceKey,
        ITargetBlock<ErrorItemMessage> StageErrorsBlock,
        SemaphoreSlim Semaphore,
        Options Options,
        AuthorizationFailureHandling[] AuthorizationFailureHandling,
        string[] ResourcesWithUpdatableKeys,
        Func<string> JavaScriptModuleFactory,
        string ResourceUrlPathSuffix)
    {
        /// <summary>
        /// Resources whose POST may retrieve a missing referenced item from the source (see APIPUB-173).
        /// </summary>
        public MissingReferenceRecovery[] MissingReferenceRecovery { get; init; } = Array.Empty<MissingReferenceRecovery>();

        public override string ToString()
        {
            return
                $"{{ ChangeWindow = {ChangeWindow}, DependencyKeysByResourceKey = {DependencyKeysByResourceKey}, StageErrorsBlock = {StageErrorsBlock}, Semaphore = {Semaphore}, ResourceUrlPathSuffix = {ResourceUrlPathSuffix}, Options = {Options}, AuthorizationFailureHandling = {AuthorizationFailureHandling}, ResourcesWithUpdatableKeys = {ResourcesWithUpdatableKeys} }}";
        }
    }
}
