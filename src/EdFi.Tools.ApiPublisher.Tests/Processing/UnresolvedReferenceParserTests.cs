// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.Tools.ApiPublisher.Connections.Api.DependencyResolution;
using NUnit.Framework;
using Shouldly;
using System.Net;

namespace EdFi.Tools.ApiPublisher.Tests.Processing
{
    [TestFixture]
    public class UnresolvedReferenceParserTests
    {
        [TestCase("{ \"message\": \"Validation of 'StudentSchoolAssociation' failed.\\n\\tStudent reference could not be resolved.\\n\" }", "Student", TestName = "ODS/API 5.x to 7.0 (400 message)")]
        [TestCase("{ \"message\": \"Access to the resource item could not be authorized because the 'Staff' was not found.\" }", "Staff", TestName = "ODS/API 6.x to 7.1 (409 message)")]
        [TestCase("{ \"detail\": \"The referenced 'Contact' item does not exist.\", \"type\": \"urn:ed-fi:api:data-conflict:unresolved-reference\" }", "Contact", TestName = "ODS/API 7.2+ (409 detail)")]
        [TestCase("{ \"message\": \"Something else.\", \"detail\": \"The referenced 'Student' item does not exist.\" }", "Student", TestName = "Detail is read when message does not match")]
        public void Should_read_the_referenced_resource_name(string body, string expectedResourceName)
        {
            var result = UnresolvedReferenceParser.Parse(body);

            result.IsUnresolvedReference.ShouldBeTrue();
            result.ReferencedResourceName.ShouldBe(expectedResourceName);
        }

        [Test]
        public void Unresolved_reference_type_without_a_name_should_be_recognized_without_a_name()
        {
            var result = UnresolvedReferenceParser.Parse(
                "{ \"detail\": \"A referenced item does not exist.\", \"type\": \"urn:ed-fi:api:data-conflict:unresolved-reference\" }");

            result.IsUnresolvedReference.ShouldBeTrue();
            result.ReferencedResourceName.ShouldBeNull();
        }

        [TestCase(null, TestName = "No body")]
        [TestCase("", TestName = "Empty body")]
        [TestCase("not json", TestName = "Body that is not JSON")]
        [TestCase("{ \"detail\": \"The identifying value(s) of the item are the same as another item that already exists.\", \"type\": \"urn:ed-fi:api:conflict:non-unique-values\" }", TestName = "Another kind of conflict")]
        [TestCase("{ \"message\": 42 }", TestName = "Message that is not text")]
        public void Should_not_report_an_unresolved_reference(string body)
        {
            var result = UnresolvedReferenceParser.Parse(body);

            result.IsUnresolvedReference.ShouldBeFalse();
            result.ReferencedResourceName.ShouldBeNull();
        }

        [Test]
        public void Very_long_name_should_not_be_read_as_a_resource_name()
        {
            string longName = new string('a', 129);

            UnresolvedReferenceParser.Parse($"{{ \"message\": \"because the '{longName}' was not found.\" }}")
                .IsUnresolvedReference.ShouldBeFalse();
        }

        [TestCase(HttpStatusCode.BadRequest, true)]
        [TestCase(HttpStatusCode.Conflict, true)]
        [TestCase(HttpStatusCode.Forbidden, false)]
        [TestCase(HttpStatusCode.InternalServerError, false)]
        public void Only_400_and_409_can_report_an_unresolved_reference(HttpStatusCode statusCode, bool expected)
        {
            UnresolvedReferenceParser.IsUnresolvedReferenceStatus(statusCode).ShouldBe(expected);
        }
    }
}
