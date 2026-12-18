// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using Serilog;
using System;
using System.Threading;

namespace EdFi.Tools.ApiPublisher.Core.Configuration
{
    public class ApiPublisherSettings
    {
        public Options Options { get; set; }

        public AuthorizationFailureHandling[] AuthorizationFailureHandling { get; set; }

        public string[] ResourcesWithUpdatableKeys { get; set; }

        /// <summary>
        /// Resources whose POST may retrieve a missing referenced item from the source, in addition to the
        /// "updatePrerequisitePaths" of <see cref="AuthorizationFailureHandling" /> (see APIPUB-173).
        /// </summary>
        public MissingReferenceRecovery[] MissingReferenceRecovery { get; set; }
    }

    public class AuthorizationFailureHandling
    {
        public string Path { get; set; }
        public string[] UpdatePrerequisitePaths { get; set; }
    }

    /// <summary>
    /// Lets a resource retrieve a referenced item from the source when the target reports it missing, then retry.
    /// Unlike <see cref="AuthorizationFailureHandling" />, it creates no authorization retry ("#Retry") pass.
    /// </summary>
    public class MissingReferenceRecovery
    {
        /// <summary>
        /// The resource whose POST may fail with an unresolved reference (e.g. "/ed-fi/studentSectionAssociations").
        /// </summary>
        public string Path { get; set; }

        /// <summary>
        /// The referenced resources that may be retrieved from the source for it (e.g. "/ed-fi/students").
        /// </summary>
        public string[] DependencyPaths { get; set; }
    }

    public class Options
    {
        /// <summary>
        /// Value of <see cref="TooManyRequestsRetryAttempts" /> meaning "use <see cref="MaxRetryAttempts" />".
        /// </summary>
        public const int FollowMaxRetryAttempts = -1;

        /// <summary>
        /// Multiplier applied to <see cref="MaxDegreeOfParallelismForPostResourceItem" /> when deriving the
        /// automatic processing-block capacity: enough buffered items to keep every POST worker busy through
        /// several rounds of refills without reintroducing meaningful memory retention (see APIPUB-112).
        /// </summary>
        public const int AutoCapacityPostParallelismMultiplier = 4;

        /// <summary>
        /// Multiplier applied to <see cref="MaxDegreeOfParallelismForStreamResourcePages" /> when deriving the
        /// page-streaming block's capacity floor: one page in flight per fetch worker plus one queued behind it,
        /// so page-fetch parallelism is never starved by the bound. At shipped defaults this floor -- not
        /// <see cref="ProcessingBlockBoundedCapacity" /> -- produces the dominant retention term
        /// (floor x <see cref="StreamingPageSize" /> items per resource), so the effective levers for reducing
        /// retention are <see cref="MaxDegreeOfParallelismForStreamResourcePages" /> and
        /// <see cref="StreamingPageSize" />, not this option (see API-Publisher-Configuration.md).
        /// </summary>
        public const int PagesCapacityStreamParallelismMultiplier = 2;

        /// <summary>
        /// Maximum number of already-formed error batches allowed to queue for publication behind the
        /// (bounded) error ingestion block. Total pending errors can therefore reach approximately
        /// <see cref="ResolvedErrorPublishingBoundedCapacity" /> plus this value x
        /// <see cref="ErrorPublishingBatchSize" />, plus another
        /// <see cref="ResolvedErrorPublishingBoundedCapacity" /> for the active stage's error tally block
        /// (200 at shipped defaults), not the ingestion bound alone.
        /// </summary>
        public const int MaxQueuedErrorBatches = 4;

        private readonly ILogger _logger = Log.Logger;

        public int BearerTokenRefreshMinutes { get; set; } = 12;

        public int RetryStartingDelayMilliseconds { get; set; } = 250;

        public int MaxRetryAttempts { get; set; } = 5;

        public int MaxDegreeOfParallelismForResourceProcessing { get; set; } = 10;

        private int _maxDegreeOfParallelismForPostResourceItem = 20;

        public int MaxDegreeOfParallelismForPostResourceItem
        {
            get => _maxDegreeOfParallelismForPostResourceItem;
            set
            {
                if (value <= 0)
                {
                    _logger.Warning($"Attempted max parallelism of '{value}' for posting resources is invalid. Setting has been adjusted to '1'.");
                    _maxDegreeOfParallelismForPostResourceItem = 1;

                    return;
                }

                // Limit setting to the number of threads available
                ThreadPool.GetMaxThreads(out int workerThreadCount, out int completionPortThreadCount);

                // Cap the maximum parallelization at a reasonable level of 200
                // (GetMaxThreads could return a number as high as 32,767 depending on the environment)
                int practicalMaxParallelization = Math.Min(200, workerThreadCount);

                _maxDegreeOfParallelismForPostResourceItem = Math.Min(value, practicalMaxParallelization);

                if (value > _maxDegreeOfParallelismForPostResourceItem)
                {
                    _logger.Warning($"Attempted max parallelism of '{value}' for posting resources is too large. Setting has been adjusted to '{_maxDegreeOfParallelismForPostResourceItem}'.");
                }
            }
        }

        public int MaxDegreeOfParallelismForStreamResourcePages { get; set; } = 5;

        /// <summary>
        /// Caps the number of requests the publisher will have in flight against the source API at any one time,
        /// across every resource and every pipeline block. Zero, the default, leaves the source API uncapped, so
        /// the parallelism options alone govern how many requests it is asked to serve at once.
        /// </summary>
        public int MaxConcurrentSourceRequests { get; set; } = 0;

        /// <summary>
        /// The number of times a source read the API rejected with 429 Too Many Requests is retried. A value of
        /// -1 (the default) follows <see cref="MaxRetryAttempts" />; 0 reports the rejection on the first
        /// response, which is how the publisher behaved before that handling existed; any positive number is used
        /// as given. It is separate from <see cref="MaxRetryAttempts" /> so that the 429 handling can be turned
        /// off on its own, without also disabling the retries that cover every other transient failure.
        /// </summary>
        public int TooManyRequestsRetryAttempts { get; set; } = FollowMaxRetryAttempts;

        /// <summary>
        /// Gets the number of 429 retries actually applied to source reads, resolving the "follow
        /// <see cref="MaxRetryAttempts" />" default.
        /// </summary>
        public int ResolvedTooManyRequestsRetryAttempts =>
            TooManyRequestsRetryAttempts < 0 ? MaxRetryAttempts : TooManyRequestsRetryAttempts;

        /// <summary>
        /// Caps the number of items that each resource-processing Dataflow block will buffer so that a slow
        /// target exerts backpressure on source page streaming, rather than buffering source items in memory
        /// without limit (see APIPUB-112). A value of 0 (the default) derives the capacity automatically from
        /// <see cref="StreamingPageSize" /> and <see cref="MaxDegreeOfParallelismForPostResourceItem" />;
        /// -1 disables the bound entirely (restoring the pre-APIPUB-112 behavior). Values below -1 are invalid:
        /// they are rejected by CLI options validation, and the resolved capacity properties throw if one is
        /// ever used directly.
        /// </summary>
        public int ProcessingBlockBoundedCapacity { get; set; }

        /// <summary>
        /// Gets the effective bounded capacity to apply to resource-processing Dataflow blocks. Returns -1
        /// (equivalent to <c>DataflowBlockOptions.Unbounded</c>) when bounding has been explicitly disabled.
        /// An explicit capacity is never allowed below <see cref="MaxDegreeOfParallelismForPostResourceItem" />
        /// so that item-level parallelism cannot be starved by the bound.
        /// </summary>
        public int ResolvedProcessingBlockBoundedCapacity
            => ProcessingBlockBoundedCapacity switch
            {
                < -1 => throw new InvalidOperationException(
                    $"Processing block bounded capacity of '{ProcessingBlockBoundedCapacity}' is invalid. Valid values are -1 (unbounded), 0 (automatic), or a positive capacity."),
                -1 => -1,
                0 => Math.Max(StreamingPageSize, AutoCapacityPostParallelismMultiplier * MaxDegreeOfParallelismForPostResourceItem),
                _ => Math.Max(ProcessingBlockBoundedCapacity, MaxDegreeOfParallelismForPostResourceItem),
            };

        /// <summary>
        /// Gets the effective bounded capacity for the block that fetches pages of source items. Bounds how many
        /// page messages wait for (or are in) handling. Since APIPUB-139 the item buffer between page handling
        /// and processing (<see cref="ResolvedProcessingBlockBoundedCapacity" />) is what bounds memory; this
        /// value keeps page-fetch parallelism from being starved. Returns -1 when bounding is disabled.
        /// </summary>
        public int ResolvedStreamResourcePagesBlockBoundedCapacity
            => ResolvedProcessingBlockBoundedCapacity == -1
                ? -1
                : Math.Max(
                    PagesCapacityStreamParallelismMultiplier * MaxDegreeOfParallelismForStreamResourcePages,
                    ResolvedProcessingBlockBoundedCapacity / Math.Max(1, StreamingPageSize));

        /// <summary>
        /// Gets the effective bounded capacity for the error publishing ingestion block. Errors awaiting
        /// publication would otherwise queue without limit when they are produced faster than they can be
        /// published (e.g. during a sustained authorization-failure storm -- see APIPUB-112). The capacity
        /// is denominated in error messages and is kept at twice <see cref="ErrorPublishingBatchSize" /> so
        /// batches can always form. Returns -1 when bounding is disabled via
        /// <see cref="ProcessingBlockBoundedCapacity" />.
        /// </summary>
        public int ResolvedErrorPublishingBoundedCapacity
            => ResolvedProcessingBlockBoundedCapacity == -1
                ? -1
                : 2 * Math.Max(1, ErrorPublishingBatchSize);

        public int StreamingPagesWaitDurationSeconds { get; set; } = 10;

        public int StreamingPageSize { get; set; } = 75;

        public bool IncludeDescriptors { get; set; } = false;

        public bool WhatIf { get; set; } = false;

        public int ErrorPublishingBatchSize { get; set; } = 25;

        /// <summary>
        /// The number of documents that may fail to publish before the run itself is reported as a failure.
        /// The default of 0 fails a run that lost any document at all; -1 tolerates any number of them
        /// (best-effort publishing), leaving the loss visible in the run summary and the published errors.
        /// Values below -1 are invalid and are rejected by CLI options validation.
        /// </summary>
        /// <remarks>
        /// A tolerated run still does not advance the last change version processed: the documents that
        /// failed are inside the change window, so re-publishing the window is what gives them another
        /// chance. Advancing it would make them unrecoverable without a full re-publish (see APIPUB-120).
        /// </remarks>
        public int ToleratedItemErrorCount { get; set; }

        public bool IgnoreSSLErrors { get; set; } = false;

        public string RemediationsScriptFile { get; set; }

        public bool UseSourceDependencyMetadata { get; set; }

        public bool UseChangeVersionPaging { get; set; }

        public int ChangeVersionPagingWindowSize { get; set; }

        public bool EnableRateLimit { get; set; } = false;

        public int RateLimitNumberExecutions { get; set; } = 30;

        public double RateLimitTimeSeconds { get; set; } = 1;

        public int RateLimitMaxRetries { get; set; } = 5;

        public bool UseReversePaging { get; set; } = false;

        /// <summary>
        /// Maximum number of partitions the Ed-Fi ODS API accepts on <c>GET /{resource}/partitions</c>
        /// (<c>number</c> must be 1..200, verified on ODS/API 7.3.2 -- see APIPUB-136).
        /// </summary>
        public const int MaxCursorPagingPartitionCount = 200;

        /// <summary>
        /// When <b>false</b> (the default), main resources are read from an ODS/API 7.3+ source with partitioned
        /// cursor paging (<c>/partitions</c> + <c>pageToken</c>/<c>pageSize</c>) whenever the source supports
        /// it, falling back to offset/limit paging otherwise; <b>true</b> forces offset/limit paging for every
        /// resource (the pre-APIPUB-139 behavior). Deletes and key changes always use offset/limit paging.
        /// </summary>
        public bool DisableCursorPaging { get; set; } = false;

        /// <summary>
        /// Number of partitions requested per resource when cursor paging is in use (1..200). When not set,
        /// <see cref="MaxDegreeOfParallelismForStreamResourcePages" /> is used (capped at the API maximum),
        /// so each page-fetch worker walks one partition. The source may return fewer partitions than requested
        /// for small resources; that is normal.
        /// </summary>
        public int? CursorPagingPartitionCount { get; set; }

        /// <summary>
        /// Gets the effective partition count for cursor paging (see <see cref="CursorPagingPartitionCount" />).
        /// Throws when an explicit value is outside 1..<see cref="MaxCursorPagingPartitionCount" /> (also rejected
        /// by CLI options validation).
        /// </summary>
        public int ResolvedCursorPagingPartitionCount
            => CursorPagingPartitionCount switch
            {
                null => Math.Clamp(MaxDegreeOfParallelismForStreamResourcePages, 1, MaxCursorPagingPartitionCount),
                < 1 or > MaxCursorPagingPartitionCount => throw new InvalidOperationException(
                    $"Cursor paging partition count of '{CursorPagingPartitionCount}' is invalid. Valid values are 1 to {MaxCursorPagingPartitionCount}."),
                _ => CursorPagingPartitionCount.Value,
            };

        /// <summary>
        /// When <b>true</b>, the run continues where the last one left off instead of starting over: the
        /// change window recorded by that run is replayed rather than recomputed (see APIPUB-142). A stored
        /// state written for a different source, a different target or a different publisher build is
        /// refused with a Warning and the run starts from the beginning.
        /// </summary>
        public bool ResumeLastRun { get; set; } = false;

        /// <summary>
        /// Where the run state a resume needs is kept. A directory takes the default file name inside it, so
        /// a containerised run can point this at a mounted volume without naming the file. When not set, the
        /// file sits in the working directory.
        /// </summary>
        public string RunStatePath { get; set; }

        public string LastChangeVersionProcessedNamespace { get; set; }

        public bool ProcessDeletesAndKeyChangesOnFullPublish { get; set; } = false;
    }
}
