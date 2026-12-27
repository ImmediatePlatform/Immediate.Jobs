namespace Immediate.Jobs.Shared.Internals;

internal sealed class SingleServerHeartbeatActivity
{
	private readonly Lock _gate = new();
	private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private TaskCompletionSource<bool>? _monitoringStarted;
	private int _observers;
	private bool _running;
	private bool _jobCompleted;

	internal void Start()
	{
		lock (_gate)
			_running = true;
	}

	internal void Stop()
	{
		lock (_gate)
		{
			_running = false;
			_monitoringStarted?.TrySetResult(false);
		}
	}

	internal void NotifyWorkerTransition(bool jobCompleted)
	{
		lock (_gate)
		{
			_jobCompleted |= jobCompleted;
			_changed.TrySetResult();
		}
	}

	internal (Task Changed, TaskCompletionSource<bool>? MonitoringStarted, bool JobCompleted) TakeChanges()
	{
		lock (_gate)
		{
			if (_changed.Task.IsCompleted)
				_changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

			var jobCompleted = _jobCompleted;
			_jobCompleted = false;
			return (_changed.Task, _monitoringStarted, jobCompleted);
		}
	}

	internal MonitoringLease? BeginMonitoring()
	{
		lock (_gate)
		{
			if (!_running)
				return null;

			if (_observers++ == 0)
			{
				_monitoringStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
				_changed.TrySetResult();
			}

			return new MonitoringLease(this, _monitoringStarted!.Task);
		}
	}

	private void EndMonitoring()
	{
		lock (_gate)
		{
			if (--_observers != 0)
				return;

			_monitoringStarted = null;
			_changed.TrySetResult();
		}
	}

	internal sealed class MonitoringLease(SingleServerHeartbeatActivity activity, Task<bool> started) : IDisposable
	{
		private SingleServerHeartbeatActivity? _activity = activity;

		internal Task<bool> Started { get; } = started;

		public void Dispose() => Interlocked.Exchange(ref _activity, value: null)?.EndMonitoring();
	}
}
