using System.Threading.Channels;
using Immediate.Jobs.Shared.Apis;
using Immediate.Jobs.Shared.Interfaces;
using Immediate.Jobs.Shared.Internals;
using Immediate.Jobs.Shared.Storage;
using Immediate.Jobs.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Immediate.Jobs.FunctionalTests;

public sealed class JobSchedulingHeartbeatTests
{
	private const string JobName = "heartbeat-probe";
	private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan PollingInterval = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan ServerTimeout = TimeSpan.FromSeconds(30);
	private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);

	[Fact]
	public async Task DefaultHeartbeatsContinueWithoutDemand()
	{
		using var deadline = CreateDeadline();
		var token = deadline.Token;
		await using var harness = new HeartbeatHarness(onDemand: false);
		await harness.Scheduler.StartAsync(token);

		var first = await harness.Heartbeats.ReadAsync(token);
		Assert.Equal(DateTimeOffset.UnixEpoch, first.LastHeartbeat);
		Assert.Equal(0, first.ActiveWorkers);
		await harness.Clock.WaitForHeartbeatTimerAsync(token);
		harness.Clock.Advance(HeartbeatInterval + TimeSpan.FromTicks(1));

		var second = await harness.Heartbeats.ReadAsync(token);
		Assert.Equal(harness.Clock.GetUtcNow(), second.LastHeartbeat);
		Assert.Equal(0, second.ActiveWorkers);
	}

	[Fact]
	public async Task OnDemandHeartbeatsFollowWorkerActivity()
	{
		using var deadline = CreateDeadline();
		var token = deadline.Token;
		await using var harness = new HeartbeatHarness(onDemand: true);
		var clock = harness.Clock;
		await harness.Scheduler.StartAsync(token);
		await clock.WaitForPollTimerAsync(token);
		clock.Advance(ServerTimeout + HeartbeatInterval);
		await clock.WaitForPollTimerAsync(token);
		Assert.True(harness.Scheduler.IsHealthy());
		Assert.False(harness.Heartbeats.TryRead(out _));

		var handle = JobHandle.FromString(JobName);
		var now = clock.GetUtcNow();
		await harness.Storage.EnqueueAsync(new()
		{
			JobHandle = handle,
			JobName = JobName,
			Payload = "{}",
			State = JobState.Pending,
			CreatedAt = now,
			DueAt = now,
		}, token);
		clock.Advance(PollingInterval);

		var active = await harness.Heartbeats.ReadAsync(token);
		Assert.Equal(clock.GetUtcNow(), active.LastHeartbeat);
		Assert.Equal(1, active.ActiveWorkers);
		Assert.Equal(handle, Assert.Single(active.Workers).JobHandle);
		await clock.WaitForHeartbeatTimerAsync(token);
		await clock.WaitForPollTimerAsync(token);
		clock.Advance(HeartbeatInterval);

		var periodic = await harness.Heartbeats.ReadAsync(token);
		Assert.Equal(active.LastHeartbeat + HeartbeatInterval, periodic.LastHeartbeat);
		Assert.Equal(1, periodic.ActiveWorkers);
		harness.Execution.Release.TrySetResult();

		var idle = await harness.Heartbeats.ReadAsync(token);
		Assert.Equal(clock.GetUtcNow(), idle.LastHeartbeat);
		Assert.Equal(0, idle.ActiveWorkers);
		Assert.Null(Assert.Single(idle.Workers).JobHandle);
		var completed = Assert.Single(await harness.Storage.QueryJobsAsync(new() { JobHandle = handle }, token));
		Assert.Equal(JobState.Succeeded, completed.State);

		await clock.WaitForPollTimerAsync(token);
		clock.Advance(ServerTimeout + HeartbeatInterval);
		await clock.WaitForPollTimerAsync(token);
		await harness.Scheduler.StopAsync(token);
		Assert.False(harness.Heartbeats.TryRead(out _));
	}

	[Fact]
	public async Task OnDemandHeartbeatsContinueUntilTheLastMonitorDisposes()
	{
		using var deadline = CreateDeadline();
		var token = deadline.Token;
		await using var harness = new HeartbeatHarness(onDemand: true);
		var clock = harness.Clock;
		await harness.Scheduler.StartAsync(token);
		await clock.WaitForPollTimerAsync(token);

		using (var first = await harness.Monitor.BeginMonitoringAsync(token))
		{
			Assert.NotNull(first);
			var initial = await harness.Heartbeats.ReadAsync(token);
			Assert.Equal(clock.GetUtcNow(), initial.LastHeartbeat);
			Assert.Equal(0, initial.ActiveWorkers);

			using (var second = await harness.Monitor.BeginMonitoringAsync(token))
				Assert.NotNull(second);

			await clock.WaitForHeartbeatTimerAsync(token);
			clock.Advance(HeartbeatInterval);

			var periodic = await harness.Heartbeats.ReadAsync(token);
			Assert.Equal(initial.LastHeartbeat + HeartbeatInterval, periodic.LastHeartbeat);
			Assert.Equal(0, periodic.ActiveWorkers);
		}

		var disposedAt = clock.GetUtcNow();
		await clock.WaitForPollTimerAsync(token);
		clock.Advance(ServerTimeout + HeartbeatInterval);
		await clock.WaitForPollTimerAsync(token);
		await harness.Scheduler.StopAsync(token);
		while (harness.Heartbeats.TryRead(out var last))
			Assert.Equal(disposedAt, last.LastHeartbeat);
	}

	private static CancellationTokenSource CreateDeadline()
	{
		var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		deadline.CancelAfter(TestTimeout);
		return deadline;
	}

	private sealed class HeartbeatHarness : IAsyncDisposable
	{
		private readonly ServiceProvider _provider;

		public HeartbeatHarness(bool onDemand)
		{
			var services = new ServiceCollection();
			services.AddLogging();
			services.AddSingleton<TimeProvider>(Clock);
			services.AddSingleton(new JobDefinition
			{
				Name = JobName,
				JobType = typeof(BlockingExecution),
				Invoker = Execution,
			});
			services.AddImmediateJobsCore()
				.ConfigureStorage(storage =>
				{
					storage.UseStorage<HeartbeatStorage>();
					if (onDemand)
						storage.UseSingleServer(heartbeatWhenIdle: false);
					else
						storage.UseSingleServer();
				})
				.ConfigureWorkers(options =>
				{
					options.WorkerCount = 1;
					options.PollingInterval = PollingInterval;
					options.ServerTimeout = ServerTimeout;
				});
			_provider = services.BuildServiceProvider();
			Scheduler = _provider.GetRequiredService<JobSchedulingService>();
			Heartbeats = _provider.GetRequiredService<HeartbeatStorage>().Heartbeats;
		}

		public SchedulerClock Clock { get; } = new();
		public BlockingExecution Execution { get; } = new();
		public JobSchedulingService Scheduler { get; }
		public ChannelReader<JobServerSnapshot> Heartbeats { get; }
		public IJobStorage Storage => _provider.GetRequiredService<IJobStorage>();
		public JobMonitor Monitor => _provider.GetRequiredService<JobMonitor>();

		public async ValueTask DisposeAsync()
		{
			Execution.Release.TrySetResult();
			using var deadline = new CancellationTokenSource(TestTimeout);
			await Scheduler.StopAsync(deadline.Token);
			await _provider.DisposeAsync();
		}
	}

	private sealed class BlockingExecution : IJobInvoker
	{
		public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public async ValueTask InvokeAsync(IServiceProvider scopedServices, JobExecution execution) =>
			await Release.Task.WaitAsync(execution.CancellationToken);
	}

	private sealed class HeartbeatStorage(TimeProvider timeProvider) : CapturingJobStorage(timeProvider)
	{
		private readonly Channel<JobServerSnapshot> _heartbeats = Channel.CreateUnbounded<JobServerSnapshot>();

		public ChannelReader<JobServerSnapshot> Heartbeats => _heartbeats.Reader;

		public override async ValueTask HeartbeatAsync(JobServerSnapshot server, CancellationToken cancellationToken = default)
		{
			await base.HeartbeatAsync(server, cancellationToken);
			_heartbeats.Writer.TryWrite(server);
		}
	}

	private sealed class SchedulerClock : TimeProvider
	{
		private readonly FakeTimeProvider _clock = new(DateTimeOffset.UnixEpoch);
		private readonly Channel<DateTimeOffset> _pollTimers = Channel.CreateUnbounded<DateTimeOffset>();
		private readonly Channel<DateTimeOffset> _heartbeatTimers = Channel.CreateUnbounded<DateTimeOffset>();

		public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();
		public override long GetTimestamp() => _clock.GetTimestamp();
		public override long TimestampFrequency => _clock.TimestampFrequency;

		public void Advance(TimeSpan interval) => _clock.Advance(interval);
		public Task WaitForPollTimerAsync(CancellationToken token) => WaitForTimerAsync(_pollTimers.Reader, token);
		public Task WaitForHeartbeatTimerAsync(CancellationToken token) => WaitForTimerAsync(_heartbeatTimers.Reader, token);

		public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
		{
			var now = GetUtcNow();
			var timer = _clock.CreateTimer(callback, state, dueTime, period);
			if (dueTime == PollingInterval)
				_pollTimers.Writer.TryWrite(now);
			else if (dueTime == HeartbeatInterval)
				_heartbeatTimers.Writer.TryWrite(now);
			return timer;
		}

		private async Task WaitForTimerAsync(ChannelReader<DateTimeOffset> registrations, CancellationToken token)
		{
			var now = GetUtcNow();
			while (await registrations.ReadAsync(token) < now)
			{
				// A timer scheduled before the last clock advance does not synchronize this iteration.
			}
		}
	}
}
