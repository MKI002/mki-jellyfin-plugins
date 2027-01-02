using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MediaHero.Services;

public class JellyseerrClient
{
	// Discover pages are a few kilobytes; anything far bigger is not Seerr.
	private const int MaxResponse = 4 * 1024 * 1024;

	// Its own client: no redirects (the API key would follow them to wherever they point) and no cookie jar.
	private static readonly HttpClient SharedHttp = new HttpClient(new SocketsHttpHandler
	{
		AllowAutoRedirect = false,
		UseCookies = false,
		PooledConnectionLifetime = TimeSpan.FromMinutes(5)
	})
	{
		Timeout = TimeSpan.FromSeconds(15L),
		MaxResponseContentBufferSize = MaxResponse
	};

	// Pages are the same for every user, so each one is fetched once for all of them.
	private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

	private readonly ConcurrentDictionary<string, (DateTime FetchedAt, IReadOnlyList<TrendEntry> Entries)> _pageCache = new ConcurrentDictionary<string, (DateTime, IReadOnlyList<TrendEntry>)>();

	private readonly ILogger<JellyseerrClient> _logger;

	public JellyseerrClient(ILogger<JellyseerrClient> logger)
	{
		_logger = logger;
	}

	// Null when Seerr could not be asked, an empty list when it has nothing (more) or is not set up.
	public async Task<IReadOnlyList<TrendEntry>> PageAsync(string baseUrl, string apiKey, string route, int page, CancellationToken ct)
	{
		if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey)
			|| !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out Uri baseUri) || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
		{
			return Array.Empty<TrendEntry>();
		}
		string text = (route.Contains('?', StringComparison.Ordinal) ? "&" : "?");
		string requestUri = baseUrl.Trim().TrimEnd('/') + route + text + "page=" + page.ToString(CultureInfo.InvariantCulture);
		if (_pageCache.TryGetValue(requestUri, out var cached) && DateTime.UtcNow - cached.FetchedAt < CacheLifetime)
		{
			return cached.Entries;
		}
		if (_pageCache.Count > 500)
		{
			_pageCache.Clear();
		}
		try
		{
			{
				using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, requestUri);
				request.Headers.Add("X-Api-Key", apiKey);
				using HttpResponseMessage response = await SharedHttp.SendAsync(request, ct).ConfigureAwait(continueOnCapturedContext: false);
				if (!response.IsSuccessStatusCode)
				{
					LoggerExtensions.LogWarning((ILogger)(object)_logger, "Seerr answered {Route} (page {Page}) with {Code}", new object[3]
					{
						route,
						page,
						(int)response.StatusCode
					});
					return null;
				}
				if (response.Content.Headers.ContentLength > MaxResponse)
				{
					LoggerExtensions.LogWarning((ILogger)(object)_logger, "Seerr answered {Route} (page {Page}) with an oversized response", new object[2] { route, page });
					return null;
				}
				IReadOnlyList<TrendEntry> result;
				// Already read in full by the client, which refuses anything above MaxResponseContentBufferSize.
				byte[] body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(continueOnCapturedContext: false);
				await using (Stream stream = new MemoryStream(body, writable: false))
				{
					using JsonDocument jsonDocument = await JsonDocument.ParseAsync(stream, default(JsonDocumentOptions), ct).ConfigureAwait(continueOnCapturedContext: false);
					if (!jsonDocument.RootElement.TryGetProperty("results", out var value) || value.ValueKind != JsonValueKind.Array)
					{
						result = Array.Empty<TrendEntry>();
					}
					else
					{
						List<TrendEntry> list = new List<TrendEntry>();
						foreach (JsonElement item in value.EnumerateArray())
						{
							string text2 = Text(item, "mediaType");
							if ((!(text2 != "movie") || !(text2 != "tv")) && item.TryGetProperty("id", out var value2) && value2.ValueKind == JsonValueKind.Number)
							{
								string text3 = Text(item, "title");
								if (string.IsNullOrEmpty(text3))
								{
									text3 = Text(item, "name");
								}
								double popularity = 0.0;
								if (item.TryGetProperty("popularity", out var value3) && value3.ValueKind == JsonValueKind.Number)
								{
									popularity = value3.GetDouble();
								}
								list.Add(new TrendEntry(value2.GetInt32(), text2, text3 ?? string.Empty, popularity));
							}
						}
						result = list;
					}
				}
				_pageCache[requestUri] = (DateTime.UtcNow, result);
				return result;
			}
		}
		catch (OperationCanceledException) when (ct.IsCancellationRequested)
		{
			throw;
		}
		catch (Exception ex2) when (ex2 is not OperationCanceledException || !ct.IsCancellationRequested)
		{
			LoggerExtensions.LogWarning((ILogger)(object)_logger, ex2, "Seerr ({Route}, page {Page}) unreachable", new object[2] { route, page });
			// Remembered for a minute, so an unreachable Seerr costs one timeout per minute, not one per user.
			_pageCache[requestUri] = (DateTime.UtcNow - CacheLifetime + TimeSpan.FromMinutes(1), null);
			return null;
		}
		throw null;
	}

	private static string? Text(JsonElement e, string name)
	{
		if (!e.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
		{
			return null;
		}
		return value.GetString();
	}
}
