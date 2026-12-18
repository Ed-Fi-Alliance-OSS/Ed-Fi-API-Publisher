// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.Tools.ApiPublisher.Connections.Api.ApiClientManagement;
using EdFi.Tools.ApiPublisher.Connections.Api.DependencyResolution;
using EdFi.Tools.ApiPublisher.Connections.Api.Processing.Target.Blocks;
using EdFi.Tools.ApiPublisher.Connections.Api.Processing.Target.Messages;
using EdFi.Tools.ApiPublisher.Core.Capabilities;
using EdFi.Tools.ApiPublisher.Core.Configuration;
using EdFi.Tools.ApiPublisher.Core.Metadata;
using EdFi.Tools.ApiPublisher.Core.Processing;
using EdFi.Tools.ApiPublisher.Core.Processing.Blocks;
using EdFi.Tools.ApiPublisher.Core.Processing.Messages;
using EdFi.Tools.ApiPublisher.Tests.Helpers;
using FakeItEasy;
using Jering.Javascript.NodeJS;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Serilog.Events;
using Serilog.Sinks.TestCorrelator;
using Shouldly;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Dataflow;

namespace EdFi.Tools.ApiPublisher.Tests.Processing
{
    /// <summary>
    /// Covers the missing-dependency resolution path of the POST processing block: when a "primary
    /// relationship" resource fails with an unresolved reference, the referenced item is fetched from the
    /// source and posted to the target before the original item is retried. Verifies that the source lookup
    /// honors the item's cancellation token and that a Forbidden response on the dependency post is deferred
    /// (or not) based on the DEPENDENCY resource's own authorization-retry pipeline rather than the current
    /// item's (see PR #152 review).
    /// </summary>
    [TestFixture]
    public class MissingDependencyResolutionTests
    {
        private const string StudentSchoolAssociations = "/ed-fi/studentSchoolAssociations";
        private const string Students = "/ed-fi/students";
        private const string MissingStudentHref = "/ed-fi/students/abc123";
        private const string SchoolHref = "/ed-fi/schools/def456";

        [Test]
        public async Task Source_lookup_for_the_missing_dependency_should_observe_the_items_cancellation_token()
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(studentPostStatus: HttpStatusCode.OK);

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();

            using var cancellationSource = new CancellationTokenSource();

            var message = CreateStudentSchoolAssociationMessage(cancellationSource.Token, hasAuthorizationRetryPipeline: false);

            var errors = await ProcessAsync(
                message,
                fakeTargetRequestHandler,
                sourceResourceItemProvider,
                authorizationRetryPipelineResourcePaths: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            errors.ShouldBeEmpty();

            // The lookup must receive the item's own token (not CancellationToken.None) so cancelling the run
            // also releases a handler blocked on the source GET or its retry delays
            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(MissingStudentHref, cancellationSource.Token))
                .MustHaveHappenedOnceExactly();
        }

        // The current item's marker is deliberately the OPPOSITE of the dependency's in both cases: copying it
        // to the dependency post (the previous behavior) is wrong in either direction
        [TestCase(true, false)]  // dependency has its own retry pass -> Forbidden deferred, no error published
        [TestCase(false, true)]  // dependency has no retry pass      -> Forbidden must surface as an error
        public async Task Forbidden_dependency_post_should_be_deferred_only_when_the_dependency_resource_has_a_retry_pipeline(
            bool dependencyHasRetryPipeline,
            bool currentItemHasRetryPipeline)
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(studentPostStatus: HttpStatusCode.Forbidden);

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();

            var message = CreateStudentSchoolAssociationMessage(CancellationToken.None, currentItemHasRetryPipeline);

            var retryPipelineResourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                dependencyHasRetryPipeline ? Students : StudentSchoolAssociations
            };

            // The dependency post's outcome is only observable through the log: its handler runs nested inside
            // the current item's retry policy and its error messages are not propagated to the error stream
            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                await ProcessAsync(message, fakeTargetRequestHandler, sourceResourceItemProvider, retryPipelineResourcePaths);

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            // The dependency was fetched and posted exactly once, and the original item was retried afterwards
            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedOnceExactly();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(StudentSchoolAssociations), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedTwiceExactly();

            var studentForbiddenErrors = logEvents
                .Where(e => e.Level == LogEventLevel.Error)
                .Select(e => e.RenderMessage())
                .Where(m => m.Contains(Students) && m.Contains(nameof(HttpStatusCode.Forbidden)))
                .ToList();

            var studentDeferrals = logEvents
                .Select(e => e.RenderMessage())
                .Where(m => m.Contains(Students) && m.Contains("re-published by the authorization retry pass"))
                .ToList();

            var studentDeferralWarnings = logEvents
                .Where(e => e.Level == LogEventLevel.Warning)
                .Select(e => e.RenderMessage())
                .Where(m => m.Contains(Students) && m.Contains("re-published by the authorization retry pass"))
                .ToList();

            if (dependencyHasRetryPipeline)
            {
                // Deferred to the students "#Retry" pass -- nothing to report as an error...
                studentForbiddenErrors.ShouldBeEmpty();
                studentDeferrals.ShouldHaveSingleItem();

                // ...but unlike a main-pass deferral, an item fetched by id to satisfy a reference is not guaranteed
                // to be inside the change window the retry pass re-streams, so the deferral is surfaced as a Warning
                studentDeferralWarnings.ShouldHaveSingleItem();
                studentDeferralWarnings[0].ShouldContain("change window");
            }
            else
            {
                // No retry pass will ever re-publish the student, so the failure must not be silently discarded
                studentForbiddenErrors.ShouldHaveSingleItem();
                studentDeferrals.ShouldBeEmpty();
                studentDeferralWarnings.ShouldBeEmpty();
            }
        }

        // ODS/API 5.x reports an unresolved reference as a 400 with a "message"; ODS/API 7.2+ as a 409 problem
        // details document with a "detail" and the unresolved-reference type (EDFI-2957, body as captured from 7.3.2)
        private const string Ods5UnresolvedStudentReference =
            "{ \"message\": \"Validation of 'StudentSchoolAssociation' failed.\\r\\n\\tStudent reference could not be resolved.\\n\" }";

        private const string Ods7UnresolvedStudentReference =
            "{ \"detail\": \"The referenced 'Student' item does not exist.\", \"type\": \"urn:ed-fi:api:data-conflict:unresolved-reference\", \"title\": \"Unresolved Reference\", \"status\": 409, \"correlationId\": \"c0ffee\" }";

        // ODS/API 6.x to 7.1 report a missing person as a 409 with a "message" (RESTError) instead
        private const string Ods71UnresolvedStudentReference =
            "{ \"code\": 409, \"type\": \"Conflict\", \"message\": \"Access to the resource item could not be authorized because the 'Student' was not found.\" }";

        // A gateway or a customized API may add a "message" of its own next to the problem details
        private const string Ods7UnresolvedStudentReferenceWithMessage =
            "{ \"message\": \"The request conflicts with the current state of the resource.\", \"detail\": \"The referenced 'Student' item does not exist.\", \"type\": \"urn:ed-fi:api:data-conflict:unresolved-reference\", \"status\": 409 }";

        [TestCase(HttpStatusCode.BadRequest, Ods5UnresolvedStudentReference, TestName = "ODS/API 5.x unresolved reference (400) is resolved from the source")]
        [TestCase(HttpStatusCode.Conflict, Ods71UnresolvedStudentReference, TestName = "ODS/API 7.1 missing person (409 message) is resolved from the source")]
        [TestCase(HttpStatusCode.Conflict, Ods7UnresolvedStudentReference, TestName = "ODS/API 7.2+ unresolved reference (409) is resolved from the source")]
        [TestCase(HttpStatusCode.Conflict, Ods7UnresolvedStudentReferenceWithMessage, TestName = "Unresolved reference in 'detail' is found when 'message' is also present")]
        public async Task Unresolved_reference_should_be_resolved_by_fetching_the_missing_item_from_the_source(
            HttpStatusCode unresolvedReferenceStatus,
            string unresolvedReferenceBody)
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.OK,
                unresolvedReference: (unresolvedReferenceStatus, JObject.Parse(unresolvedReferenceBody)));

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();

            var errors = await ProcessAsync(
                CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false),
                fakeTargetRequestHandler,
                sourceResourceItemProvider,
                authorizationRetryPipelineResourcePaths: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(MissingStudentHref, A<CancellationToken>.Ignored))
                .MustHaveHappenedOnceExactly();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedOnceExactly();

            // The original attempt, then the retry that succeeds once the student is on the target
            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(StudentSchoolAssociations), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedTwiceExactly();

            // The student is posted between the failed attempt and the retry
            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(StudentSchoolAssociations), A<HttpRequestMessage>.Ignored))
                .MustHaveHappened()
                .Then(A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                    .MustHaveHappened())
                .Then(A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(StudentSchoolAssociations), A<HttpRequestMessage>.Ignored))
                    .MustHaveHappened());

            errors.ShouldBeEmpty();
        }

        // ODS/API 7.2+ reports every missing reference as an unresolved reference, not only a missing person
        private const string Ods7UnresolvedSchoolReference =
            "{ \"detail\": \"The referenced 'School' item does not exist.\", \"type\": \"urn:ed-fi:api:data-conflict:unresolved-reference\", \"title\": \"Unresolved Reference\", \"status\": 409 }";

        // ODS/API 7.2+ when it cannot map the failed constraint to a resource
        private const string Ods7UnresolvedUnnamedReference =
            "{ \"detail\": \"A referenced item does not exist.\", \"type\": \"urn:ed-fi:api:data-conflict:unresolved-reference\", \"title\": \"Unresolved Reference\", \"status\": 409 }";

        private const string Ods7NonUniqueValues =
            "{ \"detail\": \"The identifying value(s) of the item are the same as another item that already exists.\", \"type\": \"urn:ed-fi:api:conflict:non-unique-values\", \"title\": \"Non-Unique Values\", \"status\": 409 }";

        [TestCase(Ods7UnresolvedSchoolReference, TestName = "A missing school is not fetched (only configured authorizationFailureHandling paths are)")]
        [TestCase(Ods7UnresolvedUnnamedReference, TestName = "An unresolved reference that names no resource is not fetched")]
        [TestCase(Ods7NonUniqueValues, TestName = "A 409 that is not an unresolved reference is not fetched")]
        public async Task Conflict_should_not_fetch_from_the_source_unless_it_is_a_missing_configured_dependency(string conflictBody)
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.OK,
                unresolvedReference: (HttpStatusCode.Conflict, JObject.Parse(conflictBody)));

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();

            // The fake's second POST of the association succeeds through the generic retry of 409 responses
            var errors = await ProcessAsync(
                CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false),
                fakeTargetRequestHandler,
                sourceResourceItemProvider,
                authorizationRetryPipelineResourcePaths: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(A<string>.Ignored, A<CancellationToken>.Ignored))
                .MustNotHaveHappened();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustNotHaveHappened();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith("/ed-fi/schools"), A<HttpRequestMessage>.Ignored))
                .MustNotHaveHappened();

            errors.ShouldBeEmpty();
        }

        [Test]
        public async Task Unresolved_reference_on_a_resource_that_is_not_a_configured_prerequisite_should_not_be_fetched_from_the_source()
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = TestHelpers.GetFakeBaselineTargetApiRequestHandler();

            // The same missing student, but on a resource that is not in "updatePrerequisitePaths"
            fakeTargetRequestHandler.PostResource(
                $"{EdFiApiConstants.DataManagementApiSegment}{StudentSectionAssociations}",
                (HttpStatusCode.Conflict, JObject.Parse(Ods7UnresolvedStudentReference)),
                (HttpStatusCode.OK, (JObject)null));

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();

            var message = CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false);
            message.ResourceUrl = StudentSectionAssociations;

            await ProcessAsync(
                message,
                fakeTargetRequestHandler,
                sourceResourceItemProvider,
                authorizationRetryPipelineResourcePaths: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(A<string>.Ignored, A<CancellationToken>.Ignored))
                .MustNotHaveHappened();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustNotHaveHappened();
        }

        [Test]
        public async Task Unresolved_reference_that_never_resolves_should_fail_once_and_warn_once()
        {
            TestHelpers.InitializeLogging();

            // Every attempt reports an unresolved reference that names no resource, so nothing can be fetched
            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.OK,
                unresolvedReferenceResponses: 10,
                unresolvedReference: (HttpStatusCode.Conflict, JObject.Parse(Ods7UnresolvedUnnamedReference)));

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();

            IReadOnlyCollection<ErrorItemMessage> errors;
            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                errors = await ProcessAsync(
                    CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false),
                    fakeTargetRequestHandler,
                    sourceResourceItemProvider,
                    authorizationRetryPipelineResourcePaths: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(A<string>.Ignored, A<CancellationToken>.Ignored))
                .MustNotHaveHappened();

            errors.ShouldHaveSingleItem().ResponseStatus.ShouldBe(HttpStatusCode.Conflict);

            // Logged on every attempt, but only the first one at Warning level
            var unnamedReferenceLogs = logEvents
                .Where(e => e.RenderMessage().Contains("without naming the referenced resource"))
                .ToList();

            unnamedReferenceLogs.Count.ShouldBeGreaterThan(1);
            unnamedReferenceLogs.Count(e => e.Level == LogEventLevel.Warning).ShouldBe(1);
        }

        [TestCase("students")]
        [TestCase("ed-fi/Students")]
        public async Task Missing_dependency_excluded_with_excludeOnly_should_not_be_fetched_from_the_source(string excludeOnly)
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.OK,
                unresolvedReference: (HttpStatusCode.Conflict, JObject.Parse(Ods7UnresolvedStudentReference)));

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();

            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                await ProcessAsync(
                    new[] { CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false) },
                    fakeTargetRequestHandler,
                    sourceResourceItemProvider,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    excludeOnly);

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(A<string>.Ignored, A<CancellationToken>.Ignored))
                .MustNotHaveHappened();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustNotHaveHappened();

            logEvents
                .Where(e => e.Level == LogEventLevel.Warning)
                .Select(e => e.RenderMessage())
                .Where(m => m.Contains("excludeOnly"))
                .ShouldHaveSingleItem();
        }

        [Test]
        public async Task Deferral_warning_for_a_dependency_post_should_be_reported_once_per_dependency_resource()
        {
            TestHelpers.InitializeLogging();

            // Every attempt of both associations (3 each) reports the missing student, so that each deferred
            // student is posted once whatever order the attempts run in
            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.Forbidden,
                unresolvedReferenceResponses: 6);

            // Two associations referencing two missing students; both dependency posts are Forbidden and deferred
            var secondAssociation = CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false);
            secondAssociation.Item["studentReference"]["link"]["href"] = "/ed-fi/students/def789";

            var messages = new[]
            {
                CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false),
                secondAssociation,
            };

            var retryPipelineResourcePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Students };

            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                await ProcessAsync(messages, fakeTargetRequestHandler, CreateProviderReturningMissingStudent(), retryPipelineResourcePaths);

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedTwiceExactly();

            var renderedByLevel = logEvents
                .Select(e => (e.Level, Message: e.RenderMessage()))
                .Where(e => e.Message.Contains(Students) && e.Message.Contains("re-published by the authorization retry pass"))
                .ToList();

            // Both deferrals are logged, but only the first one at Warning level -- the rest stay at Debug so a
            // large batch of associations referencing deferred students does not flood the log
            renderedByLevel.Count.ShouldBe(2);
            renderedByLevel.Count(e => e.Level == LogEventLevel.Warning).ShouldBe(1);
            renderedByLevel.Count(e => e.Level == LogEventLevel.Debug).ShouldBe(1);
        }

        [Test]
        public async Task Recovered_item_should_be_counted_as_attempted_and_published_and_logged_with_the_item_that_needed_it()
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.OK,
                unresolvedReference: (HttpStatusCode.Conflict, JObject.Parse(Ods7UnresolvedStudentReference)));

            var runSummaryCollector = A.Fake<IRunSummaryCollector>();
            var message = CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false);
            string associationId = message.Item["id"].Value<string>();

            IReadOnlyCollection<ErrorItemMessage> errors;
            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                errors = await ProcessAsync(
                    new[] { message },
                    fakeTargetRequestHandler,
                    CreateProviderReturningMissingStudent(),
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    runSummaryCollector: runSummaryCollector);

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            errors.ShouldBeEmpty();

            A.CallTo(() => runSummaryCollector.AddAttemptedItems(Students, 1)).MustHaveHappenedOnceExactly();

            A.CallTo(() => runSummaryCollector.AddPublishedItems(PublishingStage.Upserts, Students, 1, false))
                .MustHaveHappenedOnceExactly();

            logEvents
                .Where(e => e.Level == LogEventLevel.Information)
                .Select(e => e.RenderMessage())
                .Where(m => m.Contains("Published the item retrieved from the source"))
                .ShouldHaveSingleItem()
                .ShouldSatisfyAllConditions(
                    m => m.ShouldContain(StudentSchoolAssociations),
                    m => m.ShouldContain(associationId));
        }

        [Test]
        public async Task Recovered_item_of_a_resource_with_an_authorization_retry_pass_should_not_be_counted_as_attempted()
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.OK,
                unresolvedReference: (HttpStatusCode.Conflict, JObject.Parse(Ods7UnresolvedStudentReference)));

            var runSummaryCollector = A.Fake<IRunSummaryCollector>();

            // Students has a "#Retry" pass, whose outcome its summary row reports; that pass does not include the
            // recovered student, so an attempt counted for it would show as a document the run never resolved
            var errors = await ProcessAsync(
                new[] { CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false) },
                fakeTargetRequestHandler,
                CreateProviderReturningMissingStudent(),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Students },
                runSummaryCollector: runSummaryCollector);

            errors.ShouldBeEmpty();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedOnceExactly();

            A.CallTo(() => runSummaryCollector.AddAttemptedItems(A<string>.Ignored, A<long>.Ignored)).MustNotHaveHappened();
        }

        [Test]
        public async Task Missing_item_the_source_does_not_return_should_be_requested_once_per_run()
        {
            TestHelpers.InitializeLogging();

            // Every POST of the associations reports the missing student
            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.OK,
                unresolvedReferenceResponses: 20,
                unresolvedReference: (HttpStatusCode.Conflict, JObject.Parse(Ods7UnresolvedStudentReference)));

            // The source refuses the GET (for example, a 403 from its own authorization)
            var sourceResourceItemProvider = A.Fake<ISourceResourceItemProvider>();

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(A<string>.Ignored, A<CancellationToken>.Ignored))
                .Returns((false, (string)null));

            // Two associations of the same missing student
            var messages = new[]
            {
                CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false),
                CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false),
            };

            IReadOnlyCollection<ErrorItemMessage> errors;
            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                errors = await ProcessAsync(messages, fakeTargetRequestHandler, sourceResourceItemProvider, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            // Not repeated on the retries of either association
            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(MissingStudentHref, A<CancellationToken>.Ignored))
                .MustHaveHappenedOnceExactly();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustNotHaveHappened();

            errors.Count.ShouldBe(2);
            errors.ShouldAllBe(e => e.ResourceUrl == StudentSchoolAssociations && e.ResponseStatus == HttpStatusCode.Conflict);

            // Each association's final error says why the reference stayed unresolved
            logEvents
                .Where(e => e.Level == LogEventLevel.Error)
                .Select(e => e.RenderMessage())
                .Count(m => m.Contains(StudentSchoolAssociations) && m.Contains("The missing 'Student' reference was not recovered from the source: the source did not return"))
                .ShouldBe(2);
        }

        [Test]
        public async Task Missing_item_deferred_to_the_authorization_retry_pass_should_be_requested_once_and_explain_the_failure()
        {
            TestHelpers.InitializeLogging();

            // Every POST of the association reports the missing student; the student's POST is Forbidden
            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.Forbidden,
                unresolvedReferenceResponses: 10,
                unresolvedReference: (HttpStatusCode.Conflict, JObject.Parse(Ods7UnresolvedStudentReference)));

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();

            IReadOnlyCollection<ErrorItemMessage> errors;
            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                errors = await ProcessAsync(
                    new[] { CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false) },
                    fakeTargetRequestHandler,
                    sourceResourceItemProvider,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Students });

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            // Deferred once, not fetched and posted again on every retry of the association
            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(MissingStudentHref, A<CancellationToken>.Ignored))
                .MustHaveHappenedOnceExactly();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedOnceExactly();

            errors.ShouldHaveSingleItem().ResourceUrl.ShouldBe(StudentSchoolAssociations);

            logEvents
                .Where(e => e.Level == LogEventLevel.Error)
                .Select(e => e.RenderMessage())
                .Where(m => m.Contains(StudentSchoolAssociations))
                .ShouldHaveSingleItem()
                .ShouldContain("the target refused the POST to /ed-fi/students (source id: abc123) with status 'Forbidden', so it is left to the authorization retry pass");
        }

        [Test]
        public async Task Missing_reference_without_a_link_should_not_be_fetched_and_should_explain_the_failure()
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.OK,
                unresolvedReferenceResponses: 10,
                unresolvedReference: (HttpStatusCode.Conflict, JObject.Parse(Ods7UnresolvedStudentReference)));

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();

            // The source did not include links (FeatureManagement:ResourceLinks off)
            var message = CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false);
            ((JObject)message.Item["studentReference"]).Remove("link");

            IReadOnlyCollection<ErrorItemMessage> errors;
            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                errors = await ProcessAsync(
                    new[] { message },
                    fakeTargetRequestHandler,
                    sourceResourceItemProvider,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(A<string>.Ignored, A<CancellationToken>.Ignored))
                .MustNotHaveHappened();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustNotHaveHappened();

            errors.ShouldHaveSingleItem().ResourceUrl.ShouldBe(StudentSchoolAssociations);

            logEvents
                .Where(e => e.Level == LogEventLevel.Error)
                .Select(e => e.RenderMessage())
                .ShouldHaveSingleItem()
                .ShouldContain("The missing 'Student' reference was not recovered from the source: the item has no link for 'studentReference'");
        }

        [Test]
        public async Task Recovered_item_the_target_rejects_should_be_counted_as_failed_and_not_posted_again()
        {
            TestHelpers.InitializeLogging();

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedStudentReference(
                studentPostStatus: HttpStatusCode.BadRequest,
                unresolvedReferenceResponses: 10,
                unresolvedReference: (HttpStatusCode.Conflict, JObject.Parse(Ods7UnresolvedStudentReference)));

            var sourceResourceItemProvider = CreateProviderReturningMissingStudent();
            var runSummaryCollector = A.Fake<IRunSummaryCollector>();
            var stageErrors = new BufferBlock<ErrorItemMessage>();

            IReadOnlyCollection<ErrorItemMessage> errors;
            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                errors = await ProcessAsync(
                    new[] { CreateStudentSchoolAssociationMessage(CancellationToken.None, hasAuthorizationRetryPipeline: false) },
                    fakeTargetRequestHandler,
                    sourceResourceItemProvider,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    runSummaryCollector: runSummaryCollector,
                    errorHandlingBlock: stageErrors);

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(MissingStudentHref, A<CancellationToken>.Ignored))
                .MustHaveHappenedOnceExactly();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(Students), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedOnceExactly();

            // The student is a document of its own resource: attempted, then failed. Its error is published to
            // the stage's errors like any other, which counts it, rather than only counted.
            A.CallTo(() => runSummaryCollector.AddAttemptedItems(Students, 1)).MustHaveHappenedOnceExactly();

            stageErrors.TryReceiveAll(out var publishedErrors).ShouldBeTrue();
            publishedErrors.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
                e => e.ResourceUrl.ShouldBe(Students),
                e => e.ResponseStatus.ShouldBe(HttpStatusCode.BadRequest));

            A.CallTo(() => runSummaryCollector.AddError(A<PublishingStage>.Ignored, A<ErrorItemMessage>.Ignored)).MustNotHaveHappened();

            // The association fails once, and says why
            errors.ShouldHaveSingleItem().ResourceUrl.ShouldBe(StudentSchoolAssociations);

            logEvents
                .Where(e => e.Level == LogEventLevel.Error)
                .Select(e => e.RenderMessage())
                .Where(m => m.Contains(StudentSchoolAssociations))
                .ShouldHaveSingleItem()
                .ShouldContain("the target rejected the POST to /ed-fi/students (source id: abc123) with status 'BadRequest'");
        }

        private const string StudentSectionAssociations = "/ed-fi/studentSectionAssociations";
        private const string StaffSectionAssociations = "/ed-fi/staffSectionAssociations";
        private const string Staffs = "/ed-fi/staffs";
        private const string Sections = "/ed-fi/sections";

        // Section associations as they could be configured in "missingReferenceRecovery"
        private static readonly MissingReferenceRecovery[] SectionAssociationRecovery =
        {
            new() { Path = StudentSectionAssociations, DependencyPaths = new[] { Students, Sections } },
            new() { Path = StaffSectionAssociations, DependencyPaths = new[] { Staffs } },
        };

        [TestCase(StudentSectionAssociations, "Student", Students, TestName = "Student section association recovers its missing student")]
        [TestCase(StudentSectionAssociations, "Section", Sections, TestName = "Student section association recovers its missing section")]
        [TestCase(StaffSectionAssociations, "Staff", Staffs, TestName = "Staff section association recovers its missing staff")]
        public async Task Resource_configured_in_missingReferenceRecovery_should_recover_its_configured_dependency(
            string resourceUrl,
            string referencedResourceName,
            string dependencyResourceUrl)
        {
            TestHelpers.InitializeLogging();

            string dependencyItemHref = $"{dependencyResourceUrl}/0123456789abcdef";

            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedReference(resourceUrl, referencedResourceName, dependencyResourceUrl);
            var sourceResourceItemProvider = CreateProviderReturning("{ \"id\": \"0123456789abcdef\" }");

            var errors = await ProcessAsync(
                new[] { CreateMessageReferencing(resourceUrl, referencedResourceName, dependencyItemHref) },
                fakeTargetRequestHandler,
                sourceResourceItemProvider,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                missingReferenceRecovery: SectionAssociationRecovery);

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(dependencyItemHref, A<CancellationToken>.Ignored))
                .MustHaveHappenedOnceExactly();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(dependencyResourceUrl), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedOnceExactly();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(resourceUrl), A<HttpRequestMessage>.Ignored))
                .MustHaveHappenedTwiceExactly();

            errors.ShouldBeEmpty();
        }

        [TestCase(StaffSectionAssociations, "Section", Sections, TestName = "A dependency configured only for another resource is not recovered")]
        [TestCase(StudentSectionAssociations, "Staff", Staffs, TestName = "A dependency not configured for the resource is not recovered")]
        public async Task Dependency_not_configured_for_the_resource_should_not_be_fetched_from_the_source(
            string resourceUrl,
            string referencedResourceName,
            string dependencyResourceUrl)
        {
            TestHelpers.InitializeLogging();

            string dependencyItemHref = $"{dependencyResourceUrl}/0123456789abcdef";

            // Every attempt reports the missing item, so the association fails
            var fakeTargetRequestHandler = CreateTargetHandlerWithUnresolvedReference(
                resourceUrl,
                referencedResourceName,
                dependencyResourceUrl,
                unresolvedReferenceResponses: 10);

            var sourceResourceItemProvider = CreateProviderReturning("{ \"id\": \"0123456789abcdef\" }");

            IReadOnlyCollection<ErrorItemMessage> errors;
            IReadOnlyList<LogEvent> logEvents;

            using (TestCorrelator.CreateContext())
            {
                errors = await ProcessAsync(
                    new[] { CreateMessageReferencing(resourceUrl, referencedResourceName, dependencyItemHref) },
                    fakeTargetRequestHandler,
                    sourceResourceItemProvider,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    missingReferenceRecovery: SectionAssociationRecovery);

                logEvents = TestCorrelator.GetLogEventsFromCurrentContext().ToList();
            }

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(A<string>.Ignored, A<CancellationToken>.Ignored))
                .MustNotHaveHappened();

            A.CallTo(() => fakeTargetRequestHandler.Post(A<string>.That.EndsWith(dependencyResourceUrl), A<HttpRequestMessage>.Ignored))
                .MustNotHaveHappened();

            // The resolver was reached: the association's error says the dependency is not configured for it
            errors.ShouldHaveSingleItem().ResourceUrl.ShouldBe(resourceUrl);

            logEvents
                .Where(e => e.Level == LogEventLevel.Error)
                .Select(e => e.RenderMessage())
                .ShouldHaveSingleItem()
                .ShouldContain($"'{dependencyResourceUrl}' is not configured for {resourceUrl} in 'authorizationFailureHandling' or 'missingReferenceRecovery'");
        }

        [Test]
        public async Task Recovered_item_with_a_missing_reference_of_its_own_should_not_recover_it()
        {
            TestHelpers.InitializeLogging();

            const string SectionHref = Sections + "/0123456789abcdef";
            const string CourseOfferingHref = "/ed-fi/courseOfferings/fedcba9876543210";

            var fakeTargetRequestHandler = TestHelpers.GetFakeBaselineTargetApiRequestHandler();

            fakeTargetRequestHandler.PostResource(
                $"{EdFiApiConstants.DataManagementApiSegment}{StudentSectionAssociations}",
                Enumerable.Repeat((HttpStatusCode.Conflict, UnresolvedReferenceBody("Section")), 10).ToArray());

            // The retrieved section is itself missing its course offering
            fakeTargetRequestHandler.PostResource(
                $"{EdFiApiConstants.DataManagementApiSegment}{Sections}",
                Enumerable.Repeat((HttpStatusCode.Conflict, UnresolvedReferenceBody("CourseOffering")), 10).ToArray());

            var sourceResourceItemProvider = CreateProviderReturning(
                $"{{ \"id\": \"0123456789abcdef\", \"courseOfferingReference\": {{ \"link\": {{ \"rel\": \"CourseOffering\", \"href\": \"{CourseOfferingHref}\" }} }} }}");

            // Even when course offerings are configured for sections, the recovery stops at one level
            var recovery = SectionAssociationRecovery
                .Append(new MissingReferenceRecovery { Path = Sections, DependencyPaths = new[] { "/ed-fi/courseOfferings" } })
                .ToArray();

            var errors = await ProcessAsync(
                new[] { CreateMessageReferencing(StudentSectionAssociations, "Section", SectionHref) },
                fakeTargetRequestHandler,
                sourceResourceItemProvider,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                missingReferenceRecovery: recovery);

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(SectionHref, A<CancellationToken>.Ignored))
                .MustHaveHappenedOnceExactly();

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(CourseOfferingHref, A<CancellationToken>.Ignored))
                .MustNotHaveHappened();

            errors.ShouldHaveSingleItem().ResourceUrl.ShouldBe(StudentSectionAssociations);
        }

        private static JObject UnresolvedReferenceBody(string referencedResourceName)
        {
            return JObject.Parse(
                $"{{ \"detail\": \"The referenced '{referencedResourceName}' item does not exist.\", \"type\": \"urn:ed-fi:api:data-conflict:unresolved-reference\", \"status\": 409 }}");
        }

        private static IFakeHttpRequestHandler CreateTargetHandlerWithUnresolvedReference(
            string resourceUrl,
            string referencedResourceName,
            string dependencyResourceUrl,
            int unresolvedReferenceResponses = 1)
        {
            var fakeTargetRequestHandler = TestHelpers.GetFakeBaselineTargetApiRequestHandler();

            // The first POST(s) report the missing item; the retry after that succeeds
            fakeTargetRequestHandler.PostResource(
                $"{EdFiApiConstants.DataManagementApiSegment}{resourceUrl}",
                Enumerable.Repeat((HttpStatusCode.Conflict, UnresolvedReferenceBody(referencedResourceName)), unresolvedReferenceResponses)
                    .Append((HttpStatusCode.OK, (JObject)null))
                    .ToArray());

            fakeTargetRequestHandler.PostResource(
                $"{EdFiApiConstants.DataManagementApiSegment}{dependencyResourceUrl}",
                HttpStatusCode.OK);

            return fakeTargetRequestHandler;
        }

        private static ISourceResourceItemProvider CreateProviderReturning(string itemJson)
        {
            var sourceResourceItemProvider = A.Fake<ISourceResourceItemProvider>();

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(A<string>.Ignored, A<CancellationToken>.Ignored))
                .Returns((true, itemJson));

            return sourceResourceItemProvider;
        }

        private static PostItemMessage CreateMessageReferencing(string resourceUrl, string referencedResourceName, string dependencyItemHref)
        {
            string referenceName = char.ToLowerInvariant(referencedResourceName[0]) + referencedResourceName[1..] + "Reference";

            return new PostItemMessage
            {
                ResourceUrl = resourceUrl,
                Item = new JObject
                {
                    ["id"] = Guid.NewGuid().ToString("n"),
                    [referenceName] = new JObject
                    {
                        ["link"] = new JObject
                        {
                            ["rel"] = referencedResourceName,
                            ["href"] = dependencyItemHref,
                        },
                    },
                },
            };
        }

        private static IFakeHttpRequestHandler CreateTargetHandlerWithUnresolvedStudentReference(
            HttpStatusCode studentPostStatus,
            int unresolvedReferenceResponses = 1,
            (HttpStatusCode Status, JObject Body)? unresolvedReference = null)
        {
            var fakeTargetRequestHandler = TestHelpers.GetFakeBaselineTargetApiRequestHandler();

            // The first POST(s) of the association report the unresolved student reference; subsequent POSTs (the
            // retries after the dependency has been posted) succeed
            var unresolvedReferenceResponse = unresolvedReference ?? (HttpStatusCode.BadRequest, JObject.Parse(Ods5UnresolvedStudentReference));

            fakeTargetRequestHandler.PostResource(
                $"{EdFiApiConstants.DataManagementApiSegment}{StudentSchoolAssociations}",
                Enumerable.Repeat(unresolvedReferenceResponse, unresolvedReferenceResponses)
                    .Append((HttpStatusCode.OK, (JObject)null))
                    .ToArray());

            // Every dependency post of the student gets the same status (a single registered response would only
            // be served once, after which the fake falls back to its default)
            fakeTargetRequestHandler.PostResource(
                $"{EdFiApiConstants.DataManagementApiSegment}{Students}",
                Enumerable.Repeat(studentPostStatus, 2).ToArray());

            return fakeTargetRequestHandler;
        }

        private static ISourceResourceItemProvider CreateProviderReturningMissingStudent()
        {
            var sourceResourceItemProvider = A.Fake<ISourceResourceItemProvider>();

            A.CallTo(() => sourceResourceItemProvider.TryGetResourceItemAsync(A<string>.Ignored, A<CancellationToken>.Ignored))
                .Returns((true, "{ \"id\": \"abc123\", \"studentUniqueId\": \"S-1\", \"firstName\": \"Bob\", \"lastSurname\": \"Jones\", \"_etag\": \"etag\" }"));

            return sourceResourceItemProvider;
        }

        private static PostItemMessage CreateStudentSchoolAssociationMessage(CancellationToken cancellationToken, bool hasAuthorizationRetryPipeline)
        {
            return new PostItemMessage
            {
                ResourceUrl = StudentSchoolAssociations,
                Item = new JObject
                {
                    ["id"] = Guid.NewGuid().ToString("n"),
                    ["studentReference"] = new JObject
                    {
                        ["studentUniqueId"] = "S-1",
                        ["link"] = new JObject
                        {
                            ["rel"] = "Student",
                            ["href"] = MissingStudentHref,
                        },
                    },
                    ["schoolReference"] = new JObject
                    {
                        ["schoolId"] = 255901,
                        ["link"] = new JObject
                        {
                            ["rel"] = "School",
                            ["href"] = SchoolHref,
                        },
                    },
                    ["entryDate"] = "2024-08-01",
                },
                HasAuthorizationRetryPipeline = hasAuthorizationRetryPipeline,
                CancellationToken = cancellationToken,
            };
        }

        private static Task<IReadOnlyCollection<ErrorItemMessage>> ProcessAsync(
            PostItemMessage message,
            IFakeHttpRequestHandler fakeTargetRequestHandler,
            ISourceResourceItemProvider sourceResourceItemProvider,
            IReadOnlySet<string> authorizationRetryPipelineResourcePaths)
        {
            return ProcessAsync(new[] { message }, fakeTargetRequestHandler, sourceResourceItemProvider, authorizationRetryPipelineResourcePaths);
        }

        private static async Task<IReadOnlyCollection<ErrorItemMessage>> ProcessAsync(
            IReadOnlyCollection<PostItemMessage> messages,
            IFakeHttpRequestHandler fakeTargetRequestHandler,
            ISourceResourceItemProvider sourceResourceItemProvider,
            IReadOnlySet<string> authorizationRetryPipelineResourcePaths,
            string excludeOnly = null,
            IRunSummaryCollector runSummaryCollector = null,
            ITargetBlock<ErrorItemMessage> errorHandlingBlock = null,
            MissingReferenceRecovery[] missingReferenceRecovery = null)
        {
            var targetApiConnectionDetails = TestHelpers.GetTargetApiConnectionDetails();

            // A Forbidden response that is NOT deferred must surface as an error rather than a warning
            targetApiConnectionDetails.TreatForbiddenPostAsWarning = false;

            EdFiApiClient TargetApiClientFactory() =>
                new EdFiApiClient(
                    "TestTarget",
                    targetApiConnectionDetails,
                    bearerTokenRefreshMinutes: 27,
                    ignoreSslErrors: true,
                    httpClientHandler: new HttpClientHandlerFakeBridge(fakeTargetRequestHandler));

            var sourceConnectionDetails = TestHelpers.GetSourceApiConnectionDetails();
            sourceConnectionDetails.ExcludeOnly = excludeOnly;

            var sourceCapabilities = A.Fake<ISourceCapabilities>();
            A.CallTo(() => sourceCapabilities.SupportsGetItemById).Returns(true);

            var factory = new PostResourceProcessingBlocksFactory(
                A.Fake<INodeJSService>(),
                new EdFiApiClientProvider(new Lazy<EdFiApiClient>(TargetApiClientFactory)),
                sourceConnectionDetails,
                sourceCapabilities,
                sourceResourceItemProvider,
                runSummaryCollector ?? A.Fake<IRunSummaryCollector>(),
                NullPageCheckpointCoordinator.Instance);

            var authorizationFailureHandling = new[]
            {
                new AuthorizationFailureHandling
                {
                    Path = Students,
                    UpdatePrerequisitePaths = new[] { StudentSchoolAssociations }
                }
            };

            var createBlocksRequest = new CreateBlocksRequest(
                TestHelpers.GetOptions(),
                authorizationFailureHandling,
                errorHandlingBlock ?? new BufferBlock<ErrorItemMessage>(),
                javaScriptModuleFactory: null,
                authorizationRetryPipelineResourcePaths)
            {
                MissingReferenceRecovery = missingReferenceRecovery ?? Array.Empty<MissingReferenceRecovery>(),
            };

            var (inputBlock, outputBlock) = factory.CreateProcessingBlocks(createBlocksRequest);

            var errors = new ConcurrentQueue<ErrorItemMessage>();
            var errorSink = new ActionBlock<ErrorItemMessage>(errors.Enqueue);
            outputBlock.LinkTo(errorSink, new DataflowLinkOptions { PropagateCompletion = true });

            foreach (var message in messages)
            {
                (await inputBlock.SendAsync(message)).ShouldBeTrue();
            }

            inputBlock.Complete();

            await errorSink.Completion.WaitAsync(TimeSpan.FromSeconds(30));

            return errors;
        }
    }
}
