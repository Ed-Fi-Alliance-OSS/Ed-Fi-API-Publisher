// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using EdFi.Tools.ApiPublisher.Connections.Api.ApiClientManagement;
using EdFi.Tools.ApiPublisher.Connections.Api.Helpers;
using EdFi.Tools.ApiPublisher.Core.Configuration;
using EdFi.Tools.ApiPublisher.Core.Extensions;
using Polly;
using Polly.Contrib.WaitAndRetry;
using Polly.RateLimit;
using Polly.RateLimiting;
using Serilog;
using Serilog.Events;
using System.Net;

namespace EdFi.Tools.ApiPublisher.Connections.Api.DependencyResolution;

public class ApiSourceResourceItemProvider : ISourceResourceItemProvider
{
    private readonly ISourceEdFiApiClientProvider _sourceEdFiApiClientProvider;
    private readonly IRateLimiting<HttpResponseMessage> _rateLimiter;
    private readonly Options _options;

    private readonly ILogger _logger = Log.ForContext(typeof(ApiSourceResourceItemProvider));

    public ApiSourceResourceItemProvider(ISourceEdFiApiClientProvider sourceEdFiApiClientProvider, Options options, IRateLimiting<HttpResponseMessage> rateLimiter = null)
    {
        _sourceEdFiApiClientProvider = sourceEdFiApiClientProvider;
        _options = options;
        _rateLimiter = rateLimiter;
    }

    public async Task<(bool success, string itemJson)> TryGetResourceItemAsync(string resourceItemUrl, CancellationToken cancellationToken = default)
    {
        var sourceEdFiApiClient = _sourceEdFiApiClientProvider.GetApiClient();

        // The collection the item belongs to (e.g. "/ed-fi/students"), which names the Profile content type
        int lastSeparator = resourceItemUrl.LastIndexOf('/');
        string resourceUrl = lastSeparator > 0 ? resourceItemUrl[..lastSeparator] : resourceItemUrl;

        //----------------------------------------------------------------------------------------------
        // Reference resolution
        //----------------------------------------------------------------------------------------------
        var getByIdDelay = Backoff.ExponentialBackoff(
            TimeSpan.FromMilliseconds(_options.RetryStartingDelayMilliseconds),
            _options.MaxRetryAttempts);

        int getByIdAttempts = 0;
        // Rate Limit
        bool isRateLimitingEnabled = _options.EnableRateLimit;
        var retryPolicy = Policy
            .HandleResult<HttpResponseMessage>(r => r.StatusCode.IsPotentiallyTransientFailure())
            .WaitAndRetryAsync(
                getByIdDelay,
                (result, ts, retryAttempt, ctx) =>
                {
                    _logger.Warning("Retrying GET for resource item '{ResourceItemUrl}' from source failed with status '{StatusCode}'. Retrying... (retry #{RetryAttempt} of {MaxRetryAttempts} with {TotalSeconds:N1}s delay)",
                        resourceItemUrl, result.Result.StatusCode, retryAttempt, _options.MaxRetryAttempts, ts.TotalSeconds);
                });
        IAsyncPolicy<HttpResponseMessage> policy = isRateLimitingEnabled ? Policy.WrapAsync(_rateLimiter?.GetRateLimitingPolicy(), retryPolicy) : retryPolicy;
        try
        {
            var getByIdResponse = await policy.ExecuteAsync(
                    (ctx, ct) =>
                    {
                        getByIdAttempts++;

                        if (getByIdAttempts > 1 && _logger.IsEnabled(LogEventLevel.Debug))
                        {
                            _logger.Debug("GET for missing dependency '{ResourceItemUrl}' reference from source attempt #{GetByIdAttempts}.",
                                resourceItemUrl, getByIdAttempts);
                        }

                        // Read through the source Profile, like every other source read, so that the item
                        // carries only what "sourceProfileName" lets through (see APIPUB-174)
                        return RequestHelpers.SendGetRequestAsync(
                            sourceEdFiApiClient,
                            resourceUrl,
                            $"{sourceEdFiApiClient.DataManagementApiSegment}{resourceItemUrl}",
                            ct);
                    },
                    new Context(),
                    cancellationToken);

            // Detect null content and provide a better error message (which happens only during unit testing if mocked requests aren't properly defined)
            if (getByIdResponse.Content == null)
            {
                throw new NullReferenceException(
                    $"Content of response for '{sourceEdFiApiClient.HttpClient.BaseAddress}{sourceEdFiApiClient.DataManagementApiSegment}{resourceItemUrl}' was null.");
            }

            string responseContent = await getByIdResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            // Did we successfully retrieve the missing dependency?
            if (getByIdResponse.StatusCode == HttpStatusCode.OK)
            {
                return (true, responseContent);
            }
            else
            {
                var message = $"GET request from source API for '{resourceItemUrl}' reference failed with status '{getByIdResponse.StatusCode}': {responseContent}";
                _logger.Warning(message);

                return (false, null);
            }
        }
        catch (RateLimitRejectedException ex)
        {
            var message = $"{sourceEdFiApiClient.DataManagementApiSegment}{resourceItemUrl}: Rate limit exceeded. Please try again later.";
            _logger.Fatal(ex, message);
            return (false, null);
        }
        catch (HttpRequestException ex)
        {
            // A connection failure is reported as an item the source did not return, so that the item that needs
            // it fails with that reason instead of faulting the resource's processing
            _logger.Warning(ex, "GET request from source API for '{ResourceItemUrl}' reference failed: {Message}", resourceItemUrl, ex.Message);
            return (false, null);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient's own timeout (not a cancellation of the run)
            _logger.Warning(ex, "GET request from source API for '{ResourceItemUrl}' reference timed out.", resourceItemUrl);
            return (false, null);
        }
        //----------------------------------------------------------------------------------------------
    }
}
