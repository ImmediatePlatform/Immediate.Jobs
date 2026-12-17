using System.Text.Json;
using Immediate.Handlers.Shared;
using Immediate.Jobs.Testing;
using Microsoft.Extensions.DependencyInjection;
using Vogen;

namespace Immediate.Jobs.FunctionalTests.Packages;

public sealed class VogenTests
{
	[Fact]
	public async Task GeneratedJobRoundTripsVogenValueObjects()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var state = new VogenExecutionState();
		await using var harness = new JobTestHarness(services =>
		{
			_ = services.AddSingleton(state);
			_ = VogenPayloadJob.AddHandlers(services);
			_ = VogenPayloadJob.AddJob(services);
		});
		await harness.DrainAsync(cancellationToken);
		await using var scope = harness.Services.CreateAsyncScope();
		var scheduler = scope.ServiceProvider.GetRequiredService<VogenPayloadJob.Scheduler>();
		var payload = new VogenPayloadJob.Payload(
			VogenJobCount.From(42),
			VogenJobCount.From(99),
			[VogenJobCount.From(7), null],
			VogenJobLabel.From("daily")
		);

		var handle = await scheduler.EnqueueAsync(payload, cancellationToken);
		var enqueued = await harness.GetJobAsync(handle, cancellationToken);
		using var document = JsonDocument.Parse(enqueued.Payload);
		var storedPayload = document.RootElement;
		Assert.Equal(42, storedPayload.GetProperty("count").GetInt32());
		Assert.Equal(99, storedPayload.GetProperty("optionalCount").GetInt32());
		Assert.Equal("daily", storedPayload.GetProperty("label").GetString());
		Assert.Collection(
			storedPayload.GetProperty("counts").EnumerateArray(),
			item => Assert.Equal(7, item.GetInt32()),
			item => Assert.Equal(JsonValueKind.Null, item.ValueKind)
		);

		await harness.DrainAsync(cancellationToken);

		var completed = await harness.GetJobAsync(handle, cancellationToken);
		Assert.Equal(JobState.Succeeded, completed.State);
		var received = Assert.IsType<VogenPayloadJob.Payload>(state.Payload);
		Assert.Equal(42, received.Count.Value);
		Assert.Equal(99, received.OptionalCount?.Value);
		Assert.Equal("daily", received.Label.Value);
		Assert.Equal([7, null], received.Counts.Select(static item => item?.Value));
	}
}

[ValueObject(comparison: ComparisonGeneration.Omit)]
public readonly partial struct VogenJobCount;

[ValueObject<string>(Conversions.SystemTextJson, comparison: ComparisonGeneration.Omit)]
public sealed partial class VogenJobLabel;

public sealed class VogenExecutionState
{
	public VogenPayloadJob.Payload? Payload { get; set; }
}

[Handler, Job(Name = "vogen-payload")]
public sealed partial class VogenPayloadJob(VogenExecutionState state)
{
	public sealed record Payload(
		VogenJobCount Count,
		VogenJobCount? OptionalCount,
		IReadOnlyList<VogenJobCount?> Counts,
		VogenJobLabel Label
	);

	private ValueTask HandleAsync(Payload payload, CancellationToken cancellationToken)
	{
		_ = cancellationToken;
		state.Payload = payload;
		return ValueTask.CompletedTask;
	}
}
