using System.Net;
using System.Text.Json;
using Immediate.Jobs.Dashboard;
using Immediate.Jobs.Shared.Apis;
using Immediate.Jobs.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Immediate.Jobs.FunctionalTests.Packages;

public sealed class DashboardHeartbeatTests
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AuthorizedFirstSnapshotShowsTheOnDemandHeartbeat(bool stream)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(15));
		var token = timeout.Token;
		var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
		var heartbeatCount = 0;
		var builder = WebApplication.CreateBuilder();
		builder.WebHost.UseTestServer();
		builder.Services.AddSingleton<TimeProvider>(clock);
		builder.Services.AddImmediateJobsCore()
			.ConfigureStorage(options => options.UseSingleServer(
				_ => new RecordingStorage(clock, () => Interlocked.Increment(ref heartbeatCount)),
				heartbeatWhenIdle: false
			))
			.AddImmediateJobsDashboard()
			.ConfigureDashboard(options => options.RequestAuthorizer = async context =>
			{
				await Task.Yield();
				return context.Request.Headers["X-Dashboard-Access"] == "allowed";
			});

		await using var app = builder.Build();
		app.MapImmediateJobsDashboard();
		try
		{
			await app.StartAsync(token);
			using var client = app.GetTestClient();
			var uri = new Uri(stream ? "/jobs/api/events" : "/jobs/api/overview", UriKind.Relative);

			using var rejected = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
			Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
			Assert.Equal(0, Volatile.Read(ref heartbeatCount));

			using var request = new HttpRequestMessage(HttpMethod.Get, uri);
			request.Headers.Add("X-Dashboard-Access", "allowed");
			using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
			Assert.Equal(HttpStatusCode.OK, response.StatusCode);
			var payload = stream ? await ReadEventDataAsync(response, token) : await response.Content.ReadAsStringAsync(token);
			using var document = JsonDocument.Parse(payload);
			var snapshot = stream ? document.RootElement.GetProperty("snapshot") : document.RootElement;
			var server = Assert.Single(snapshot.GetProperty("servers").EnumerateArray());
			Assert.Equal(clock.GetUtcNow(), server.GetProperty("lastHeartbeat").GetDateTimeOffset());
			Assert.Equal(1, Volatile.Read(ref heartbeatCount));
		}
		finally
		{
			using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
			await app.StopAsync(shutdown.Token);
		}
	}

	private static async Task<string> ReadEventDataAsync(HttpResponseMessage response, CancellationToken cancellationToken)
	{
		await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
		using var reader = new StreamReader(stream);
		while (await reader.ReadLineAsync(cancellationToken) is { } line)
		{
			if (line.StartsWith("data: ", StringComparison.Ordinal))
				return line[6..];
		}

		throw new InvalidOperationException("The dashboard event stream ended before sending a snapshot.");
	}

	private sealed class RecordingStorage(TimeProvider timeProvider, Action recordHeartbeat) : CapturingJobStorage(timeProvider)
	{
		public override async ValueTask HeartbeatAsync(JobServerSnapshot server, CancellationToken cancellationToken = default)
		{
			await base.HeartbeatAsync(server, cancellationToken);
			recordHeartbeat();
		}
	}
}
