using Microsoft.Extensions.Caching.Memory;
using OpenDCP.Framework.Connections.Datasource.Snowflake.Models;
using OpenDCP.Framework.Exceptions;
using OpenDCP.Framework.HttpClient;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace OpenDCP.Framework.Connections.Datasource.Snowflake
{
    internal sealed class SnowflakeTokenProvider
    {
        private const string TokenCacheKey = "snowflakeTokenDetails";
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
        private readonly IMemoryCache _fallbackCache = new MemoryCache(new MemoryCacheOptions());
        private static readonly ConcurrentBag<WeakReference<IMemoryCache>> _activeCaches = new();

        private readonly DCPHttpClient _httpClient;
        private readonly IMemoryCache _memoryCache;

        public SnowflakeTokenProvider(DCPHttpClient httpClient, IMemoryCache? memoryCache = null)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _memoryCache = memoryCache ?? _fallbackCache;

            if (memoryCache != null)
            {
                _activeCaches.Add(new WeakReference<IMemoryCache>(memoryCache));
            }
        }

        public async Task<string> GetTokenAsync(JsonObject connectionString, CancellationToken cancellationToken = default)
        {
            if (TryGetValidToken(out var cachedToken))
            {
                return cachedToken;
            }

            var semaphore = _locks.GetOrAdd(TokenCacheKey, _ => new SemaphoreSlim(1, 1));
            await semaphore.WaitAsync(cancellationToken);
            try
            {
                // Double-check after acquiring lock so parallel callers reuse the newly fetched token
                if (TryGetValidToken(out cachedToken))
                {
                    return cachedToken;
                }

                var token = await FetchOAuthTokenAsync(connectionString);
                return token.OauthToken;
            }
            finally
            {
                semaphore.Release();
            }
        }

        internal void ClearCache()
        {
            foreach (var weakRef in _activeCaches)
            {
                if (weakRef.TryGetTarget(out var injectedCache))
                {
                    injectedCache.Remove(TokenCacheKey);
                }
            }

            if (_fallbackCache is MemoryCache cache)
            {
                cache.Clear();
            }
        }

        private bool TryGetValidToken(out string oauthToken)
        {
            if (_memoryCache.TryGetValue<SnowflakeTokenDetails>(TokenCacheKey, out var token)
                && token != null
                && token.ExpiresAt > DateTime.UtcNow)
            {
                oauthToken = token.OauthToken;
                return true;
            }

            oauthToken = string.Empty;
            return false;
        }

        private async Task<SnowflakeTokenDetails> FetchOAuthTokenAsync(JsonObject cs)
        {
            var roleValue = cs["Role"]?.ToString();
            var role = !string.IsNullOrEmpty(roleValue) ? $"role:{roleValue}" : "role-any";

            var payload = new Dictionary<string, string>
            {
                { "grant_type", "password" },
                { "scope", $"session:{role}" },
                { "username", GetMandatoryField(cs, "Username") },
                { "password", GetMandatoryField(cs, "Password") }
            };

            using var content = new FormUrlEncodedContent(payload);

            using var response = await _httpClient.PostAsync(
                GetMandatoryField(cs, "OAuthUrl"),
                content,
                h =>
                {
                    if (!string.IsNullOrEmpty(_httpClient.OriginHeader))
                    {
                        h.Add("Origin", _httpClient.OriginHeader);
                    }

                    h.Authorization = CreateBasicAuthHeader(cs);
                });

            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"OAuth token request failed: {response.StatusCode}. Response: {responseBody}");
            }

            using var json = JsonDocument.Parse(responseBody);
            var expiresIn = json.RootElement.GetProperty("expires_in").GetDouble();

            var token = new SnowflakeTokenDetails
            {
                OauthToken = json.RootElement.GetProperty("access_token").GetString()!,
                ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn - 60)
            };

            _memoryCache.Set(TokenCacheKey, token, token.ExpiresAt);

            return token;
        }

        private static string GetMandatoryField(JsonObject obj, string key) =>
            obj[key]?.ToString() ?? throw new DCPBadRequestException($"Missing field: {key}");

        private static AuthenticationHeaderValue CreateBasicAuthHeader(JsonObject cs)
        {
            var credentials = $"{GetMandatoryField(cs, "ClientId")}:{GetMandatoryField(cs, "ClientSecret")}";

            return new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        }
    }
}