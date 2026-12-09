using Connected.Workers;

namespace Connected.Caching.Tests;

/// <summary>
/// Holds that a scheduled worker keeps running after a failed cycle, and that the failure is reported to the worker
/// (<see cref="Worker.OnError"/>) instead of being dropped: a queue host that fails in every cycle otherwise stalls
/// without a trace, which is how the job queues of a Portal stood still without a line in its log.
/// </summary>
[TestClass]
public sealed class ScheduledWorkerErrorTests
{
	public TestContext TestContext { get; set; } = default!;

	[TestMethod]
	public async Task AFailedCycleIsReportedAndTheNextOneStillRuns()
	{
		var worker = new FailingWorker(failures: 2);

		await worker.StartAsync(TestContext.CancellationTokenSource.Token);

		try
		{
			// The cycle after the failures succeeded, so the loop went on
			await worker.Succeeded.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationTokenSource.Token);
		}
		finally
		{
			await worker.StopAsync(CancellationToken.None);
		}

		var reported = worker.Snapshot();

		Assert.AreEqual(2, reported.Length, "Each failed cycle is reported to OnError.");
		Assert.IsTrue(reported.All(f => f.Message == "The cycle failed."));
	}

	[TestMethod]
	public async Task AReportThatFailsDoesNotEndTheLoop()
	{
		var worker = new FailingWorker(failures: 2, reportFails: true);

		await worker.StartAsync(TestContext.CancellationTokenSource.Token);

		try
		{
			await worker.Succeeded.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationTokenSource.Token);
		}
		finally
		{
			await worker.StopAsync(CancellationToken.None);
		}

		Assert.AreEqual(2, worker.Snapshot().Length);
	}

	private sealed class FailingWorker(int failures, bool reportFails = false)
		: ScheduledWorker
	{
		private int _cycles;

		private readonly List<Exception> _reported = [];

		public Exception[] Snapshot()
		{
			lock (_reported)
				return [.. _reported];
		}

		public TaskCompletionSource Succeeded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		protected override TimeSpan Timer { get; set; } = TimeSpan.FromMilliseconds(10);

		protected override Task OnInvoke(CancellationToken cancellationToken)
		{
			if (Interlocked.Increment(ref _cycles) <= failures)
				throw new InvalidOperationException("The cycle failed.");

			Succeeded.TrySetResult();

			return Task.CompletedTask;
		}

		protected override Task OnError(Exception ex)
		{
			lock (_reported)
				_reported.Add(ex);

			if (reportFails)
				throw new InvalidOperationException("The report failed.");

			return Task.CompletedTask;
		}
	}
}
