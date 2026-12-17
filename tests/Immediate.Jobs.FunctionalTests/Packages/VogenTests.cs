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
		await using var harness = new JobTestHarness(static services =>
		{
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
	}
}

[ValueObject(comparison: ComparisonGeneration.Omit)]
public readonly partial struct VogenJobCount;

[ValueObject<string>(Conversions.SystemTextJson, comparison: ComparisonGeneration.Omit)]
public sealed partial class VogenJobLabel;

[Handler, Job(Name = "vogen-payload")]
public static partial class VogenPayloadJob
{
	public sealed record Payload(
		VogenJobCount Count,
		VogenJobCount? OptionalCount,
		IReadOnlyList<VogenJobCount?> Counts,
		VogenJobLabel Label
	);

	private static ValueTask HandleAsync(Payload payload, CancellationToken cancellationToken)
	{
		_ = cancellationToken;
		Assert.Equal(42, payload.Count.Value);
		Assert.Equal(99, payload.OptionalCount?.Value);
		Assert.Equal("daily", payload.Label.Value);
		Assert.Equal([7, null], payload.Counts.Select(static item => item?.Value));
		return ValueTask.CompletedTask;
	}
}
