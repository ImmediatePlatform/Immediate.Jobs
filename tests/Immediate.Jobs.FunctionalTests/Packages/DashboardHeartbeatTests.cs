using System.Net;
using System.Text.Json;
using Immediate.Jobs.Dashboard;
using Immediate.Jobs.Shared.Apis;
using Immediate.Jobs.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task FirstSnapshotReturnsWhileTheHeartbeatIsBlocked(bool stream)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(15));
		var token = timeout.Token;
		var clock = new MonitoringClock();
		using var storage = new BlockingHeartbeatStorage(clock);
		await using var app = CreateAppWithBlockedHeartbeat(clock, storage);

		try
		{
			await app.StartAsync(token);
			using var client = app.GetTestClient();
			var uri = new Uri(stream ? "/jobs/api/events" : "/jobs/api/overview", UriKind.Relative);
			var request = client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
			await storage.HeartbeatStarted.Task.WaitAsync(token);
			await clock.WaitStarted.Task.WaitAsync(token);
			clock.CompleteHeartbeatWait();

			using var response = await request;
			Assert.Equal(HttpStatusCode.OK, response.StatusCode);
			var payload = stream ? await ReadEventDataAsync(response, token) : await response.Content.ReadAsStringAsync(token);
			using var document = JsonDocument.Parse(payload);
			var snapshot = stream ? document.RootElement.GetProperty("snapshot") : document.RootElement;
			Assert.Empty(snapshot.GetProperty("servers").EnumerateArray());
		}
		finally
		{
			using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
			await app.StopAsync(shutdown.Token);
		}
	}

	[Fact]
	public async Task BatchStreamDoesNotWaitForTheHeartbeat()
	{
		const string BatchId = "heartbeat-batch";
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(15));
		var token = timeout.Token;
		var clock = new MonitoringClock();
		using var storage = new BlockingHeartbeatStorage(clock);
		var now = clock.GetUtcNow();
		var batch = BatchHandle.FromString(BatchId);
		storage.LoadPersistedJobState(
			[],
			[
				new()
				{
					BatchHandle = batch,
					CreatedAt = now,
					CompletedAt = now,
					TotalJobs = 0,
					PendingCount = 0,
					State = BatchState.Succeeded,
				},
			],
			[],
			[]
		);
		await using var app = CreateAppWithBlockedHeartbeat(clock, storage);

		try
		{
			await app.StartAsync(token);
			using var client = app.GetTestClient();
			using var response = await client.GetAsync(
				new Uri($"/jobs/api/batches/{BatchId}/stream", UriKind.Relative),
				HttpCompletionOption.ResponseHeadersRead,
				token
			);
			Assert.Equal(HttpStatusCode.OK, response.StatusCode);
			await storage.HeartbeatStarted.Task.WaitAsync(token);
			using var document = JsonDocument.Parse(await ReadEventDataAsync(response, token));
			Assert.Equal(BatchId, document.RootElement.GetProperty("batchHandle").GetString());
			Assert.False(clock.WaitStarted.Task.IsCompleted);
		}
		finally
		{
			using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
			await app.StopAsync(shutdown.Token);
		}
	}

	private static WebApplication CreateAppWithBlockedHeartbeat(MonitoringClock clock, BlockingHeartbeatStorage storage)
	{
		var builder = WebApplication.CreateBuilder(new WebApplicationOptions
		{
			EnvironmentName = Environments.Development,
		});
		builder.WebHost.UseTestServer();
		builder.Services.AddSingleton<TimeProvider>(clock);
		builder.Services.AddImmediateJobsCore()
			.ConfigureStorage(options => options.UseSingleServer(_ => storage, heartbeatWhenIdle: false))
			.ConfigureWorkers(options => options.PollingInterval = TimeSpan.FromSeconds(5))
			.AddImmediateJobsDashboard();

		var app = builder.Build();
		app.MapImmediateJobsDashboard();
		return app;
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

	private sealed class BlockingHeartbeatStorage(TimeProvider timeProvider) : CapturingJobStorage(timeProvider)
	{
		public TaskCompletionSource HeartbeatStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public override async ValueTask HeartbeatAsync(JobServerSnapshot server, CancellationToken cancellationToken = default)
		{
			HeartbeatStarted.TrySetResult();
			await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
		}
	}

	private sealed class MonitoringClock : TimeProvider
	{
		private static readonly TimeSpan HeartbeatWait = TimeSpan.FromSeconds(1);
		private readonly FakeTimeProvider _clock = new(DateTimeOffset.UnixEpoch);

		public TaskCompletionSource WaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

		public void CompleteHeartbeatWait() => _clock.Advance(HeartbeatWait);

		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
		{
			var timer = _clock.CreateTimer(callback, state, dueTime, period);
			if (dueTime == HeartbeatWait)
				WaitStarted.TrySetResult();
			return timer;
		}
	}
}
