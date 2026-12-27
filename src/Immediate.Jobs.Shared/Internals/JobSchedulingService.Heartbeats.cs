namespace Immediate.Jobs.Shared.Internals;

public sealed partial class JobSchedulingService
{
	private async Task PublishHeartbeatAsync(int activeWorkers, CancellationToken cancellationToken)
	{
		try
		{
			var snapshot = TriggerHeartbeat(_timeProvider.GetUtcNow(), activeWorkers);
			await _storage.HeartbeatAsync(snapshot, cancellationToken);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			throw;
		}
#pragma warning disable CA1031 // A failed status write must not terminate the heartbeat loop.
		catch (Exception exception)
		{
			SchedulerIterationFailed(exception, "Heartbeat");
		}
#pragma warning restore CA1031
	}

	private async Task RunOnDemandHeartbeatLoopAsync(SingleServerHeartbeatActivity activity, CancellationToken cancellationToken)
	{
		var interval = HeartbeatInterval;
		long? lastWriteCompletedAt = null;
		var lastWriteHadWorkers = false;

		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				var (changed, monitoringStarted, jobCompleted) = activity.TakeChanges();
				var activeWorkers = Volatile.Read(ref _activeWorkers);
				var active = monitoringStarted is not null || activeWorkers != 0;
				var remaining = TimeSpan.Zero;
				if (active || jobCompleted)
				{
					if (lastWriteCompletedAt is { } completedAt)
						remaining = interval - _timeProvider.GetElapsedTime(completedAt);

					// Dashboard sessions share the heartbeat cadence. Starting or finishing work publishes immediately.
					var workerStarted = activeWorkers != 0 && !lastWriteHadWorkers;
					if (remaining <= TimeSpan.Zero || workerStarted || jobCompleted)
					{
						await PublishHeartbeatAsync(activeWorkers, cancellationToken);
						lastWriteCompletedAt = _timeProvider.GetTimestamp();
						lastWriteHadWorkers = activeWorkers != 0;
						remaining = interval;
					}
					else if (Volatile.Read(ref _lastHeartbeatTicks) == PausedHeartbeatTicks)
					{
						// The loop has resumed and is waiting for its next scheduled write.
						Volatile.Write(ref _lastHeartbeatTicks, _timeProvider.GetUtcNow().UtcTicks);
					}

					monitoringStarted?.TrySetResult(true);
				}

				if (!active)
				{
					Volatile.Write(ref _lastHeartbeatTicks, PausedHeartbeatTicks);
					await changed.WaitAsync(cancellationToken);
					continue;
				}

				using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				var delay = Task.Delay(remaining, _timeProvider, delayCancellation.Token);
				if (await Task.WhenAny(changed, delay) == changed)
					await delayCancellation.CancelAsync();
			}
		}
		finally
		{
			activity.Stop();
		}
	}
}
