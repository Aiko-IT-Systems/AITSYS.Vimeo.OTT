// Copyright 2025 Aiko IT Systems. See https://github.com/Aiko-IT-Systems/AITSYS.Vimeo.OTT/blob/main/LICENSE.md for the license.

using System.Net;
using System.Net.Http.Headers;

using AITSYS.Vimeo.Ott.Clients;
using AITSYS.Vimeo.Ott.Exceptions;
using AITSYS.Vimeo.Ott.Rest;

namespace AITSYS.Vimeo.Ott.Test;

public sealed class RestReliabilityTests
{
	[Test]
	public async Task Repeated429FinishesAndAllowsTheNextCustomerLookup()
	{
		var calls = 0;
		using var client = CreateClient((_, _) =>
		{
			if (Interlocked.Increment(ref calls) <= 3)
			{
				var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
				response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
				return Task.FromResult(response);
			}

			return Task.FromResult(ValidCustomer());
		});

		Assert.ThrowsAsync<RateLimitException>(async () => await client.RetrieveCustomerAsync(1).WaitAsync(TimeSpan.FromSeconds(5)));
		Assert.That(calls, Is.EqualTo(3));
		Assert.That((await client.RetrieveCustomerAsync(1).WaitAsync(TimeSpan.FromSeconds(5)))?.Id, Is.EqualTo(1));
	}

	[Test]
	public void MalformedRetryAfterSurfacesTheRateLimitWithoutRetrying()
	{
		var calls = 0;
		using var client = CreateClient((_, _) =>
		{
			Interlocked.Increment(ref calls);
			var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
			response.Headers.TryAddWithoutValidation("Retry-After", "not a delay");
			return Task.FromResult(response);
		});

		Assert.ThrowsAsync<RateLimitException>(async () => await client.RetrieveCustomerAsync(1).WaitAsync(TimeSpan.FromSeconds(5)));
		Assert.That(calls, Is.EqualTo(1));
	}

	[Test]
	public void GlobalRetryAfterDoesNotOutliveTheRequestOrReleaseOtherRoutesEarly()
	{
		var calls = 0;
		using var client = CreateClient((_, _) =>
		{
			Interlocked.Increment(ref calls);
			var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
			response.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(15));
			response.Headers.Add(CommonHeaders.RATELIMIT_GLOBAL, "true");
			return Task.FromResult(response);
		}, TimeSpan.FromMilliseconds(300));

		Assert.ThrowsAsync<TimeoutException>(async () => await client.RetrieveCustomerAsync(1).WaitAsync(TimeSpan.FromSeconds(5)));
		Assert.ThrowsAsync<TimeoutException>(async () => await client.ListCustomersAsync().WaitAsync(TimeSpan.FromSeconds(5)));
		Assert.That(Volatile.Read(ref calls), Is.EqualTo(1));
	}

	[Test]
	public async Task StalledResponseBodyTimesOutAndReleasesTheBucketProbe()
	{
		var calls = 0;
		var bodyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var client = CreateClient((_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
			? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StalledContent(bodyEntered) }
			: ValidCustomer()), TimeSpan.FromMilliseconds(500));

		var stalled = client.RetrieveCustomerAsync(1);
		await bodyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.ThrowsAsync<TimeoutException>(async () => await stalled.WaitAsync(TimeSpan.FromSeconds(5)));
		Assert.That((await client.RetrieveCustomerAsync(1).WaitAsync(TimeSpan.FromSeconds(5)))?.Id, Is.EqualTo(1));
	}

	[Test]
	public void CustomerClientsKeepTheirOwnHeadersWithoutMutatingTheParent()
	{
		const string first = "https://api.vhx.tv/customers/1";
		const string second = "https://api.vhx.tv/customers/2";
		using var parent = new VimeoOttClient(new() { ApiKey = "unit-test" });
		using var a = parent.GetClientForCustomer(first, "192.0.2.1");
		using var b = parent.GetClientForCustomer(second);
		var parentHeaders = parent.ApiClient.RestClient.HttpClient.DefaultRequestHeaders;
		var firstHeaders = a.ApiClient.RestClient.HttpClient.DefaultRequestHeaders;
		var secondHeaders = b.ApiClient.RestClient.HttpClient.DefaultRequestHeaders;
		using (Assert.EnterMultipleScope())
		{
			Assert.That(parent.Configuration.VhxCustomer, Is.Null);
			Assert.That(parentHeaders.Contains("VHX-Customer"), Is.False);
			Assert.That(firstHeaders.GetValues("VHX-Customer"), Is.EqualTo(new[] { first }));
			Assert.That(firstHeaders.GetValues("VHX-Client-IP"), Is.EqualTo(new[] { "192.0.2.1" }));
			Assert.That(secondHeaders.GetValues("VHX-Customer"), Is.EqualTo(new[] { second }));
			Assert.That(secondHeaders.Contains("VHX-Client-IP"), Is.False);
		}
	}

	private static VimeoOttClient CreateClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, TimeSpan? timeout = null)
		=> new(new() { ApiKey = "unit-test", HttpTimeout = timeout ?? TimeSpan.FromSeconds(3) }, new FakeHandler(send));

	private static HttpResponseMessage ValidCustomer()
		=> new(HttpStatusCode.OK) { Content = new StringContent("""{"id":1,"_embedded":{"products":[]}}""") };

	private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			=> send(request, cancellationToken);
	}

	private sealed class StalledContent(TaskCompletionSource entered) : HttpContent
	{
		protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
			=> throw new NotSupportedException();

		protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
		{
			entered.TrySetResult();
			return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
		}

		protected override bool TryComputeLength(out long length)
		{
			length = 0;
			return false;
		}
	}
}
