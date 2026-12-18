// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.Tools.ApiPublisher.Core.Configuration;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Shouldly;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace EdFi.Tools.ApiPublisher.Tests.Configuration
{
    [TestFixture]
    public class MissingReferenceRecoverySettingsTests
    {
        private static ApiPublisherSettings Bind(string json)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

            return new ConfigurationBuilder()
                .AddJsonStream(stream)
                .Build()
                .Get<ApiPublisherSettings>();
        }

        [Test]
        public void Should_bind_the_resources_and_their_dependency_paths()
        {
            var settings = Bind(
                "{ \"missingReferenceRecovery\": ["
                + "{ \"path\": \"/ed-fi/studentSectionAssociations\", \"dependencyPaths\": [\"/ed-fi/students\", \"/ed-fi/sections\"] },"
                + "{ \"path\": \"/ed-fi/staffSectionAssociations\", \"dependencyPaths\": [\"/ed-fi/staffs\"] }"
                + "] }");

            settings.MissingReferenceRecovery.Length.ShouldBe(2);
            settings.MissingReferenceRecovery[0].Path.ShouldBe("/ed-fi/studentSectionAssociations");
            settings.MissingReferenceRecovery[0].DependencyPaths.ShouldBe(new[] { "/ed-fi/students", "/ed-fi/sections" });
            settings.MissingReferenceRecovery[1].Path.ShouldBe("/ed-fi/staffSectionAssociations");
            settings.MissingReferenceRecovery[1].DependencyPaths.ShouldBe(new[] { "/ed-fi/staffs" });
        }

        [TestCase("cli.apiPublisherSettings.json", TestName = "The CLI's settings configure the section and contact associations")]
        [TestCase("docker.apiPublisherSettings.template.json", TestName = "The Docker image's settings configure the section and contact associations")]
        public void Shipped_settings_should_configure_the_default_recovery(string fileName)
        {
            string json = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "ShippedSettings", fileName));

            // The Docker template holds unquoted "$VARIABLE" placeholders for its options, so only this section
            // is bound
            json = Regex.Replace(json, @"\$[A-Z_]+", "null");

            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

            var recovery = new ConfigurationBuilder()
                .AddJsonStream(stream)
                .Build()
                .GetSection("missingReferenceRecovery")
                .Get<MissingReferenceRecovery[]>();

            recovery.ShouldNotBeNull();

            recovery.ToDictionary(r => r.Path, r => string.Join(",", r.DependencyPaths), StringComparer.Ordinal)
                .ShouldBe(
                    new System.Collections.Generic.Dictionary<string, string>
                    {
                        ["/ed-fi/studentSectionAssociations"] = "/ed-fi/students",
                        ["/ed-fi/staffSectionAssociations"] = "/ed-fi/staffs",
                        ["/ed-fi/studentContactAssociations"] = "/ed-fi/students",
                    },
                    ignoreOrder: true);
        }

        [Test]
        public void Should_be_absent_when_not_configured()
        {
            Bind("{ \"resourcesWithUpdatableKeys\": [] }").MissingReferenceRecovery.ShouldBeNull();
        }
    }
}
