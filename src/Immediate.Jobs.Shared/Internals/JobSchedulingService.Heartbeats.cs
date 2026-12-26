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
		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				var (changed, monitoringStarted, jobCompleted) = activity.TakeChanges();
				var activeWorkers = Volatile.Read(ref _activeWorkers);
				var active = monitoringStarted is not null || activeWorkers != 0;
				if (active || jobCompleted)
				{
					await PublishHeartbeatAsync(activeWorkers, cancellationToken);
					monitoringStarted?.TrySetResult(true);
				}

				if (!active)
				{
					await changed.WaitAsync(cancellationToken);
					continue;
				}

				using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				var delay = Task.Delay(HeartbeatInterval, _timeProvider, delayCancellation.Token);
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
