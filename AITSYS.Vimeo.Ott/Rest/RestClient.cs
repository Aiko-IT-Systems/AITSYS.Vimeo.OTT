// Copyright 2025 Aiko IT Systems. See https://github.com/Aiko-IT-Systems/AITSYS.Vimeo.OTT/blob/main/LICENSE.md for the license.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;

using AITSYS.Vimeo.Ott.Clients;
using AITSYS.Vimeo.Ott.Entities;
using AITSYS.Vimeo.Ott.Exceptions;
using AITSYS.Vimeo.Ott.Logging;
using AITSYS.Vimeo.Ott.Regexes;

using Microsoft.Extensions.Logging;

namespace AITSYS.Vimeo.Ott.Rest;

/// <summary>
///     Represents a client used to make REST requests.
/// </summary>
internal sealed class RestClient : IDisposable
{
	private static readonly SocketsHttpHandler DirectTransport = new()
	{
		UseCookies = false,
		UseProxy = false,
		AutomaticDecompression = DecompressionMethods.Deflate | DecompressionMethods.GZip,
		PooledConnectionLifetime = TimeSpan.FromMinutes(5)
	};

	private const int MaxRateLimitRetries = 2;
	private readonly CancellationTokenSource _shutdown = new();
	private readonly CancellationToken _shutdownToken;

	/// <summary>
	///     Gets the bucket cleanup delay.
	/// </summary>
	private readonly TimeSpan _bucketCleanupDelay = TimeSpan.FromSeconds(60);

	/// <summary>
	///     Gets the shared cooldown for this REST client.
	/// </summary>
	private long _globalRateLimitUntilUtcTicks;

	/// <summary>
	///     Gets the hashes to buckets.
	/// </summary>
	private readonly ConcurrentDictionary<string, RateLimitBucket> _hashesToBuckets;

	/// <summary>
	///     Gets the logger.
	/// </summary>
	private readonly ILogger _logger;

	/// <summary>
	///     Gets the request queue.
	/// </summary>
	private readonly ConcurrentDictionary<string, int> _requestQueue;

	/// <summary>
	///     Gets the routes to hashes.
	/// </summary>
	private readonly ConcurrentDictionary<string, string> _routesToHashes;

	/// <summary>
	///     Gets a value indicating whether use reset after.
	/// </summary>
	private readonly bool _useResetAfter;

	/// <summary>
	///     Gets the bucket cleaner token source.
	/// </summary>
	private readonly Lock _cleanerGate = new();

	/// <summary>
	///     Gets whether the bucket cleaner is running.
	/// </summary>
	private bool _cleanerRunning;

	/// <summary>
	///     Gets whether the client is disposed.
	/// </summary>
	private volatile bool _disposed;

	/// <summary>
	///     Initializes a new instance of the <see cref="RestClient" /> class.
	/// </summary>
	/// <param name="client">The client.</param>
	/// <param name="handler">An optional HTTP transport.</param>
	internal RestClient(VimeoOttClient client, HttpMessageHandler? handler = null)
	{
		this._shutdownToken = this._shutdown.Token;
		this.Debug = client.Configuration.MinimumLogLevel is LogLevel.Trace;
		this._logger = client.Logger;

		var disposeHandler = handler is not null || client.Configuration.Proxy is not null;
		handler ??= client.Configuration.Proxy is null
			? DirectTransport
			: new HttpClientHandler
			{
				UseCookies = false,
				AutomaticDecompression = DecompressionMethods.Deflate | DecompressionMethods.GZip,
				UseProxy = true,
				Proxy = client.Configuration.Proxy
			};

		this.HttpClient = new(handler, disposeHandler)
		{
			BaseAddress = new(Utilities.GetApiBaseUri()),
			Timeout = client.Configuration.HttpTimeout
		};

		this.HttpClient.DefaultRequestHeaders.TryAddWithoutValidation(CommonHeaders.AUTHORIZATION, Utilities.GetFormattedToken(client));
		this.HttpClient.DefaultRequestHeaders.TryAddWithoutValidation(CommonHeaders.USER_AGENT, Utilities.GetUserAgent(client));
		if (client.Configuration.VhxCustomer is not null)
			this.HttpClient.DefaultRequestHeaders.TryAddWithoutValidation("VHX-Customer", client.Configuration.VhxCustomer);
		if (client.Configuration.VhxClientIp is not null)
			this.HttpClient.DefaultRequestHeaders.TryAddWithoutValidation("VHX-Client-IP", client.Configuration.VhxClientIp);

		this._routesToHashes = new();
		this._hashesToBuckets = new();
		this._requestQueue = new();

		this._useResetAfter = client.Configuration.UseRelativeRatelimit;
	}

	/// <summary>
	///     Gets the http client.
	/// </summary>
	internal HttpClient HttpClient { get; }

	/// <summary>
	///     Gets a value indicating whether debug is enabled.
	/// </summary>
	internal bool Debug { get; set; } = false;

	/// <summary>
	///     Disposes the rest client.
	/// </summary>
	public void Dispose()
	{
		ObjectDisposedException.ThrowIf(this._disposed, this);

		this._disposed = true;

		this._shutdown.Cancel();
		this._shutdown.Dispose();

		this.HttpClient.Dispose();

		this._routesToHashes.Clear();
		this._hashesToBuckets.Clear();
		this._requestQueue.Clear();
		GC.SuppressFinalize(this);
	}

	/// <summary>
	///     Gets a ratelimit bucket.
	/// </summary>
	/// <param name="method">The method.</param>
	/// <param name="route">The route.</param>
	/// <param name="routeParams">The route parameters.</param>
	/// <param name="url">The url.</param>
	/// <returns>A ratelimit bucket.</returns>
	public RateLimitBucket GetBucket(RestRequestMethod method, string route, object routeParams, out string url)
		=> this.GetBucket(method, route, routeParams, null, out url);

	/// <summary>
	///     Gets a ratelimit bucket.
	/// </summary>
	/// <param name="method">The method.</param>
	/// <param name="route">The route.</param>
	/// <param name="routeParams">The route parameters.</param>
	/// <param name="customerHref">The customer href.</param>
	/// <param name="url">The url.</param>
	/// <returns>A ratelimit bucket.</returns>
	public RateLimitBucket GetBucket(RestRequestMethod method, string route, object routeParams, string? customerHref, out string url)
	{
		var rparamsProps = routeParams.GetType()
			.GetTypeInfo()
			.DeclaredProperties;
		var rparams = new Dictionary<string, string>();
		foreach (var xp in rparamsProps)
		{
			var val = xp.GetValue(routeParams);
#pragma warning disable CS8601, CS8602
			rparams[xp.Name] = val switch
			{
				string xs => xs,
				DateTime dt => dt.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
				DateTimeOffset dto => dto.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
				IFormattable xf => xf.ToString(null, CultureInfo.InvariantCulture),
				_ => val.ToString()
			};
#pragma warning restore CS8601, CS8602
		}

		customerHref ??= "unlimited";

		var hashKey = RateLimitBucket.GenerateHashKey(method, route);

		var hash = this._routesToHashes.GetOrAdd(hashKey, RateLimitBucket.GenerateUnlimitedHash(method, route));

		var bucketId = RateLimitBucket.GenerateBucketId(hash, customerHref);

		var bucket = this._hashesToBuckets.GetOrAdd(bucketId, new RateLimitBucket(hash, customerHref));

		bucket.LastAttemptAt = DateTimeOffset.UtcNow;

		if (!bucket.RouteHashes.Contains(bucketId))
			bucket.RouteHashes.Add(bucketId);

		this._requestQueue.AddOrUpdate(bucketId, 1, static (_, count) => count + 1);

		lock (this._cleanerGate)
			if (!this._cleanerRunning && !this._disposed)
			{
				this._cleanerRunning = true;
				Task.Run(this.CleanupBucketsAsync)
					.LogTaskFault(this._logger, LogLevel.Error, LoggerEvents.RestError, "Bucket cleanup failed");
			}

		url = CommonRegex.HttpRouteRegex().Replace(route, xm => rparams[xm.Groups[1].Value]);
		return bucket;
	}

	/// <summary>
	///     Executes the request.
	/// </summary>
	/// <param name="request">The request to be executed.</param>
	public async Task ExecuteRequestAsync(BaseRestRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(this._shutdownToken);
		deadline.CancelAfter(this.HttpClient.Timeout);
		var bucket = request.RateLimitBucket;
		var queuedBucketId = bucket.BucketId;
		TaskCompletionSource<bool>? probe = null;

		try
		{
			await this.WaitForGlobalRateLimitAsync(deadline.Token).ConfigureAwait(false);
			while (true)
			{
				probe = await WaitForInitialRateLimit(bucket, deadline.Token).ConfigureAwait(false);
				if (probe is not null)
					break;

				var now = DateTimeOffset.UtcNow;
				await bucket.TryResetLimitAsync(now).WaitAsync(deadline.Token).ConfigureAwait(false);
				if (Interlocked.Decrement(ref bucket.RemainingInternal) >= 0)
					break;

				var reset = this._useResetAfter ? bucket.ResetAfterOffset : bucket.Reset;
				var delay = reset - now;
				if (delay < -TimeSpan.FromMinutes(1))
					bucket.RemainingInternal = 1;
				if (delay <= TimeSpan.Zero)
					delay = TimeSpan.FromMilliseconds(100);

				this._logger.LogWarning(LoggerEvents.RatelimitPreemptive, "Rate limit reached; waiting until {Reset} ({Delay}).", reset, delay);
				await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
			}

			await this.SendRequestAsync(request, bucket, probe, deadline.Token).ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			var failure = ex is OperationCanceledException && !this._shutdownToken.IsCancellationRequested && deadline.IsCancellationRequested
				? new TimeoutException($"Vimeo OTT request exceeded the configured timeout of {this.HttpClient.Timeout}.", ex)
				: ex;
			this._logger.LogError(LoggerEvents.RestError, failure, "Vimeo OTT {Method} request on {Route} failed", request.Method, request.Route);
			if (probe is not null && ReferenceEquals(bucket.LimitTestFinished, probe.Task))
				this.FailInitialRateLimitTest(request, probe);
			_ = request.TrySetFaulted(failure);
		}
		finally
		{
			if (queuedBucketId is not null && this._requestQueue.TryGetValue(queuedBucketId, out _))
			{
				var count = this._requestQueue.AddOrUpdate(queuedBucketId, 0, static (_, queued) => queued - 1);
				if (count <= 0)
					this._requestQueue.TryRemove(new KeyValuePair<string, int>(queuedBucketId, count));
			}
		}
	}

	private async Task SendRequestAsync(BaseRestRequest request, RateLimitBucket bucket, TaskCompletionSource<bool>? ratelimitTcs, CancellationToken token)
	{
		for (var retry = 0; ; retry++)
		{
			await this.WaitForGlobalRateLimitAsync(token).ConfigureAwait(false);
			using var req = this.BuildRequest(request);

			if (this.Debug && req.Content is not null)
				this._logger.Log(LogLevel.Trace, LoggerEvents.RestTx, "Rest Request Content:\n{Content}", await req.Content.ReadAsStringAsync(token).ConfigureAwait(false));

			var response = new RestResponse();
			using (var res = await this.HttpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false))
			{
				var txt = await res.Content.ReadAsStringAsync(token).ConfigureAwait(false);
				if (this.Debug)
					this._logger.Log(LogLevel.Trace, LoggerEvents.RestRx, "Rest Response Content: {Content}", txt);

				response.Headers = res.Headers.ToDictionary(xh => xh.Key, xh => string.Join("\n", xh.Value), StringComparer.OrdinalIgnoreCase);
				response.Response = txt;
				response.ResponseCode = res.StatusCode;
			}

			if (response.ResponseCode is not HttpStatusCode.TooManyRequests)
				this.UpdateBucket(request, response, ratelimitTcs);

			Exception? ex = null;
			switch (response.ResponseCode)
			{
				case HttpStatusCode.BadRequest:
				case HttpStatusCode.MethodNotAllowed:
					ex = new BadRequestException(request, response);
					break;

				case HttpStatusCode.Unauthorized:
				case HttpStatusCode.Forbidden:
					ex = new UnauthorizedException(request, response);
					break;

				case HttpStatusCode.PaymentRequired:
					ex = new PaymentRequiredException(request, response);
					break;

				case HttpStatusCode.NotFound:
					ex = new NotFoundException(request, response);
					break;

				case HttpStatusCode.NotAcceptable:
					ex = new NotAcceptableException(request, response);
					break;

				case HttpStatusCode.UnprocessableEntity:
					ex = new UnprocessableEntityException(request, response);
					break;

				case HttpStatusCode.RequestEntityTooLarge:
					ex = new RequestSizeException(request, response);
					break;

				case HttpStatusCode.TooManyRequests:
					ex = new RateLimitException(request, response);

					if (TryGetRetryDelay(response, out var delay, out var global))
					{
						if (global)
						{
							bucket.IsGlobal = true;
							var until = (DateTimeOffset.UtcNow + delay).UtcTicks;
							long current;
							do
								current = Interlocked.Read(ref this._globalRateLimitUntilUtcTicks);
							while (until > current && Interlocked.CompareExchange(ref this._globalRateLimitUntilUtcTicks, until, current) != current);
						}

						if (retry < MaxRateLimitRetries)
						{
							this._logger.LogWarning(LoggerEvents.RatelimitHit, "Vimeo OTT rate limit on {Route}; retrying after {Delay}", request.Route, delay);
							if (!global)
								await Task.Delay(delay, token).ConfigureAwait(false);
							continue;
						}
					}

					if (bucket.LimitTesting is not 0)
						this.FailInitialRateLimitTest(request, ratelimitTcs);
					break;

				case HttpStatusCode.InternalServerError:
				case HttpStatusCode.NotImplemented:
				case HttpStatusCode.BadGateway:
				case HttpStatusCode.ServiceUnavailable:
				case HttpStatusCode.GatewayTimeout:
				case HttpStatusCode.HttpVersionNotSupported:
					ex = new ServerErrorException(request, response);
					break;
			}

			if (ex is null && (int)response.ResponseCode is < 200 or >= 300)
				ex = new HttpRequestException($"Unexpected Vimeo OTT status {(int)response.ResponseCode}.", null, response.ResponseCode);

			if (ex is not null)
				request.SetFaulted(ex);
			else
				request.SetCompleted(response);
			return;
		}
	}

	/// <summary>
	///     Fails the initial rate limit test.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="ratelimitTcs">The ratelimit task completion source.</param>
	/// <param name="resetToInitial">Whether to reset to initial values.</param>
	private void FailInitialRateLimitTest(BaseRestRequest request, TaskCompletionSource<bool>? ratelimitTcs, bool resetToInitial = false)
	{
		if (ratelimitTcs is null && !resetToInitial)
			return;

		var bucket = request.RateLimitBucket;

		bucket.LimitValid = false;
		bucket.LimitTestFinished = null;
		bucket.LimitTesting = 0;

		if (resetToInitial)
		{
			this.UpdateHashCaches(request, bucket);
			bucket.Maximum = 0;
			bucket.RemainingInternal = 0;
			return;
		}

		_ = Task.Run(() => ratelimitTcs?.TrySetResult(false));
	}

	/// <summary>
	///     Waits for the initial rate limit.
	/// </summary>
	/// <param name="bucket">The bucket.</param>
	/// <param name="token">The request deadline.</param>
	private static async Task<TaskCompletionSource<bool>?> WaitForInitialRateLimit(RateLimitBucket bucket, CancellationToken token)
	{
		while (!bucket.LimitValid)
		{
			token.ThrowIfCancellationRequested();
			if (bucket.LimitTesting is 0)
				if (Interlocked.CompareExchange(ref bucket.LimitTesting, 1, 0) is 0)
				{
					if (bucket.LimitValid)
					{
						bucket.LimitTesting = 0;
						return null;
					}

					var ratelimitsTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
					bucket.LimitTestFinished = ratelimitsTcs.Task;
					return ratelimitsTcs;
				}

			Task? waitTask = null;
			while (bucket.LimitTesting is not 0 && (waitTask = bucket.LimitTestFinished) is null)
			{
				token.ThrowIfCancellationRequested();
				await Task.Yield();
			}
			if (waitTask is not null)
				await waitTask.WaitAsync(token).ConfigureAwait(false);
		}

		return null;
	}

	/// <summary>
	///     Builds the request.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <returns>A http request message.</returns>
	private HttpRequestMessage BuildRequest(BaseRestRequest request)
	{
		var req = new HttpRequestMessage(new(request.Method.ToString()), request.Url);
		if (request.Headers is not null && request.Headers.Any())
			foreach (var kvp in request.Headers)
				switch (kvp.Key)
				{
					case "Bearer":
						req.Headers.Authorization = new(CommonHeaders.AUTHORIZATION_BEARER, kvp.Value);
						break;
					default:
						req.Headers.Add(kvp.Key, kvp.Value);
						break;
				}

		switch (request)
		{
			case RestRequest nmprequest when !string.IsNullOrWhiteSpace(nmprequest.Payload):
				this._logger.LogTrace(LoggerEvents.RestTx, nmprequest.Payload);

				req.Content = new StringContent(nmprequest.Payload);
				req.Content.Headers.ContentType = new("application/json");
				break;
		}

		return req;
	}

	private async Task WaitForGlobalRateLimitAsync(CancellationToken token)
	{
		while (true)
		{
			token.ThrowIfCancellationRequested();
			var delay = TimeSpan.FromTicks(Interlocked.Read(ref this._globalRateLimitUntilUtcTicks) - DateTimeOffset.UtcNow.UtcTicks);
			if (delay <= TimeSpan.Zero)
				return;
			await Task.Delay(delay, token).ConfigureAwait(false);
		}
	}

	private static bool TryGetRetryDelay(RestResponse response, out TimeSpan delay, out bool global)
	{
		delay = TimeSpan.Zero;
		global = false;
		if (response.Headers is not { } headers
			|| !headers.TryGetValue(CommonHeaders.RETRY_AFTER, out var raw)
			|| !RetryConditionHeaderValue.TryParse(raw, out var retryAfter))
			return false;

		global = headers.TryGetValue(CommonHeaders.RATELIMIT_GLOBAL, out var scope) && string.Equals(scope, "true", StringComparison.OrdinalIgnoreCase);
		delay = retryAfter.Delta ?? retryAfter.Date!.Value - DateTimeOffset.UtcNow;
		if (delay < TimeSpan.FromMilliseconds(100))
			delay = TimeSpan.FromMilliseconds(100);
		return delay <= TimeSpan.FromMilliseconds(uint.MaxValue - 1);
	}

	/// <summary>
	///     Updates the bucket.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="response">The response.</param>
	/// <param name="ratelimitTcs">The ratelimit task completion source.</param>
	private void UpdateBucket(BaseRestRequest request, RestResponse response, TaskCompletionSource<bool>? ratelimitTcs)
	{
		var bucket = request.RateLimitBucket;

		if (response.Headers is null)
		{
			if (response.ResponseCode is not HttpStatusCode.TooManyRequests)
				this.FailInitialRateLimitTest(request, ratelimitTcs);
			return;
		}

		var hs = response.Headers;

		if (hs.TryGetValue(CommonHeaders.RATELIMIT_SCOPE, out var scope))
			bucket.Scope = scope;

		if (hs.TryGetValue(CommonHeaders.RATELIMIT_GLOBAL, out var isGlobal) && isGlobal.ToLowerInvariant() is "true")
		{
			if (response.ResponseCode is HttpStatusCode.TooManyRequests)
				return;

			bucket.IsGlobal = true;
			this.FailInitialRateLimitTest(request, ratelimitTcs);

			return;
		}

		var r1 = hs.TryGetValue(CommonHeaders.RATELIMIT_LIMIT, out var usesMax);
		var r2 = hs.TryGetValue(CommonHeaders.RATELIMIT_REMAINING, out var usesLeft);
		var r3 = hs.TryGetValue(CommonHeaders.RATELIMIT_RESET, out var reset);
		var r4 = hs.TryGetValue(CommonHeaders.RATELIMIT_RESET_AFTER, out var resetAfter);
		var r5 = hs.TryGetValue(CommonHeaders.RATELIMIT_BUCKET, out var hash);

		if (!r1 || !r2 || !r3 || !r4 || !r5)
		{
			if (response.ResponseCode is not HttpStatusCode.TooManyRequests)
				this.FailInitialRateLimitTest(request, ratelimitTcs, ratelimitTcs is null);

			return;
		}

		var clientTime = DateTimeOffset.UtcNow;
		var resetTime = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(double.Parse(reset!, CultureInfo.InvariantCulture));
		var serverTime = clientTime;
		if (hs.TryGetValue("Date", out var rawDate))
			serverTime = DateTimeOffset.Parse(rawDate, CultureInfo.InvariantCulture).ToUniversalTime();

		var resetDelta = resetTime - serverTime;

		if (request.RateLimitWaitOverride.HasValue)
			resetDelta = TimeSpan.FromSeconds(request.RateLimitWaitOverride.Value);
		var newReset = clientTime + resetDelta;

		if (this._useResetAfter)
		{
			bucket.ResetAfter = TimeSpan.FromSeconds(double.Parse(resetAfter!, CultureInfo.InvariantCulture));
			newReset = clientTime + bucket.ResetAfter.Value + (request.RateLimitWaitOverride.HasValue
				? resetDelta
				: TimeSpan.Zero);
			bucket.ResetAfterOffset = newReset;
		}
		else
			bucket.Reset = newReset;

		var maximum = int.Parse(usesMax!, CultureInfo.InvariantCulture);
		var remaining = int.Parse(usesLeft!, CultureInfo.InvariantCulture);

		if (ratelimitTcs is not null)
		{
			bucket.SetInitialValues(maximum, remaining, newReset);

			_ = Task.Run(() => ratelimitTcs.TrySetResult(true));
		}
		else
		{
			if (bucket.NextReset == 0)
				bucket.NextReset = newReset.UtcTicks;
		}

		this.UpdateHashCaches(request, bucket, hash);
	}

	/// <summary>
	///     Updates the hash caches.
	/// </summary>
	/// <param name="request">The request.</param>
	/// <param name="bucket">The bucket.</param>
	/// <param name="newHash">The new hash.</param>
	private void UpdateHashCaches(BaseRestRequest request, RateLimitBucket bucket, string? newHash = null)
	{
		var hashKey = RateLimitBucket.GenerateHashKey(request.Method, request.Route);

		if (!this._routesToHashes.TryGetValue(hashKey, out var oldHash))
			return;

		if (newHash is null)
		{
			_ = this._routesToHashes.TryRemove(hashKey, out _);
			if (bucket.BucketId is not null)
				_ = this._hashesToBuckets.TryRemove(bucket.BucketId, out _);
			return;
		}

		if (!bucket.IsUnlimited || newHash == oldHash)
			return;

		this._logger.LogDebug(LoggerEvents.RestHashMover, "Updating hash in {0}: \"{1}\" -> \"{2}\"", hashKey, oldHash, newHash);
		var bucketId = RateLimitBucket.GenerateBucketId(newHash, bucket.CustomerHref);

		_ = this._routesToHashes.AddOrUpdate(hashKey, newHash, (key, previousHash) =>
		{
			bucket.Hash = newHash;

			var oldBucketId = RateLimitBucket.GenerateBucketId(oldHash, bucket.CustomerHref);

			_ = this._hashesToBuckets.TryRemove(oldBucketId, out _);
			_ = this._hashesToBuckets.AddOrUpdate(bucketId, bucket, (_, _) => bucket);

			return newHash;
		});
	}

	/// <summary>
	///     Cleans the buckets.
	/// </summary>
	private async Task CleanupBucketsAsync()
	{
		while (!this._shutdownToken.IsCancellationRequested)
		{
			try
			{
				await Task.Delay(this._bucketCleanupDelay, this._shutdownToken).ConfigureAwait(false);
			}
			// ReSharper disable once EmptyGeneralCatchClause
			catch (OperationCanceledException)
			{
				break;
			}

			if (this._disposed)
				break;

			foreach (var key in this._requestQueue.Keys)
			{
				var bucket = this._hashesToBuckets.Values.FirstOrDefault(x => x.RouteHashes.Contains(key));

				if (bucket is null || bucket.LastAttemptAt.AddSeconds(5) < DateTimeOffset.UtcNow)
					_ = this._requestQueue.TryRemove(key, out _);
			}

			var removedBuckets = 0;
			StringBuilder? bucketIdStrBuilder = null;

			foreach (var (key, value) in this._hashesToBuckets)
			{
				bucketIdStrBuilder ??= new();

				if (string.IsNullOrEmpty(value.BucketId) || (this._requestQueue.ContainsKey(value.BucketId) && !value.IsUnlimited))
					continue;

				var resetOffset = this._useResetAfter ? value.ResetAfterOffset : value.Reset;

				if (!value.IsUnlimited && (resetOffset > DateTimeOffset.UtcNow || DateTimeOffset.UtcNow - resetOffset < this._bucketCleanupDelay))
					continue;

				_ = this._hashesToBuckets.TryRemove(key, out _);
				removedBuckets++;
				bucketIdStrBuilder.Append(value.BucketId + ", ");
			}

			if (removedBuckets > 0)
				this._logger.LogDebug(LoggerEvents.RestCleaner, "Removed {0} unused bucket{1}: [{2}]", removedBuckets, removedBuckets > 1 ? "s" : string.Empty, bucketIdStrBuilder?.ToString().TrimEnd(',', ' '));

			lock (this._cleanerGate)
				if (this._hashesToBuckets.IsEmpty)
				{
					this._cleanerRunning = false;
					return;
				}
		}

		this._cleanerRunning = false;
		this._logger.LogDebug(LoggerEvents.RestCleaner, "Bucket cleaner task stopped.");
	}

	/// <summary>
	///     Disposes the rest client.
	/// </summary>
	~RestClient()
	{
		this.Dispose();
	}
}
