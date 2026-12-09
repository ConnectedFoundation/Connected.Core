using Connected.Authentication;
using Connected.Entities;
using Connected.Reflection;
using Connected.Services;
using Connected.Storage;
using Connected.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Connected.Collections.Queues;

/// <summary>
/// Provides the scheduled host responsible for dequeuing and dispatching queue messages.
/// </summary>
/// <typeparam name="TEntity">The concrete queue message entity type.</typeparam>
/// <typeparam name="TCache">The queue message cache type.</typeparam>
/// <remarks>
/// The host polls queue storage on a fixed interval, selects eligible messages, updates visibility,
/// and dispatches accepted messages to dispatcher workers for processing.
/// </remarks>
public abstract class QueueHost<TEntity, TCache>
	: ScheduledWorker
	where TCache : IQueueMessageCache
	where TEntity : IQueueMessage
{
	/// <summary>
	/// Initializes a new instance of the <see cref="QueueHost{TEntity, TCache}"/> class.
	/// </summary>
	public QueueHost()
	{
		/*
		 * Configure high-frequency scheduling and create the dispatcher with a default
		 * single-worker capacity.
		 */
		Timer = TimeSpan.FromMilliseconds(500);

		Dispatcher = new()
		{
			WorkerSize = 1
		};
	}

	private const int MaxDiscardAttempts = 3;
	private readonly ConcurrentDictionary<long, int> _discardFailures = new();

	private QueueDispatcher<TEntity, TCache> Dispatcher { get; }

	private ILogger? Logger { get; set; }
	/// <summary>
	/// Gets or sets the maximum number of messages processed concurrently by the host dispatcher.
	/// <remarks>
	/// Higher values increase throughput by allowing more concurrent queue jobs.
	/// </remarks>
	/// </summary>
	protected virtual int QueueSize { get => Dispatcher.WorkerSize; set => Dispatcher.WorkerSize = value; }

	/// <summary>
	/// Executes one host polling cycle that dequeues, filters, and dispatches messages.
	/// </summary>
	/// <param name="cancel">The cancellation token controlling host execution.</param>
	/// <returns>A task representing the asynchronous polling operation.</returns>
	/// <inheritdoc/>
	protected override sealed async Task OnInvoke(CancellationToken cancel)
	{
		/*
		 * Exit early when dispatcher workers are fully occupied.
		 */
		if (Dispatcher.Available <= 0)
			return;

		await using var scope = await Scope.Create().WithSystemIdentity();
		Logger = scope.ServiceProvider.GetRequiredService<ILogger<QueueHost<TEntity, TCache>>>();
		var cache = scope.ServiceProvider.GetRequiredService<TCache>();
		var storage = scope.ServiceProvider.GetRequiredService<IStorageProvider>();

		try
		{
			/*
			 * Retrieve dequeue candidates and allow derived classes to post-process them
			 * before dispatching.
			 */
			var items = await Query(cache, scope.ServiceProvider.GetRequiredService<IStorageProvider>());

			items = await OnDequeued(items);

			/*
			 * Make sure changes to the queue service get commited.
			 */
			await scope.Commit();

			/*
				* Nothing to process for this cycle.
				*/
			if (!items.Any())
				return;

			/*
			 * Messages have been receive but it's not necessary we'll process them
			 */
			foreach (var item in items)
			{
				/*
				 * If the host won't accept the message it will be returned to the queue.
				 */
				if (!await Accept(Dispatcher.Queue, item))
				{
					await Update(cache, storage, item.PopReceipt.GetValueOrDefault());
					continue;
				}
				/*
				 * It's accepted. Enqueue it which will trigger the invoke on the queue client.
				 */
				await Dispatcher.Enqueue(item);
			}
		}
		catch
		{
			await scope.Rollback();

			throw;
		}
	}

	/// <summary>
	/// Logs a failed polling cycle, which the scheduler otherwise only survives: a host that fails in every cycle never dequeues anything.
	/// </summary>
	/// <param name="ex">The failure.</param>
	/// <remarks>
	/// The logger is the one of the last cycle that got as far as a scope; a cycle that failed before that has none, so the failure is written to the
	/// standard error stream, which is not lost: a host that stands still without a trace is what this is for.
	/// </remarks>
	protected override Task OnError(Exception ex)
	{
		if (Logger is { } logger)
			logger.LogError(ex, "The queue host {Host} failed to poll its queue.", GetType().FullName);
		else
			Console.Error.WriteLine($"The queue host {GetType().FullName} failed to poll its queue: {ex}");

		return Task.CompletedTask;
	}

	/// <summary>
	/// Determines whether a dequeued message should be accepted for processing.
	/// </summary>
	/// <param name="queue">The current dispatcher queue.</param>
	/// <param name="message">The dequeued message candidate.</param>
	/// <returns>A task whose result is <see langword="true"/> when the message is accepted; otherwise <see langword="false"/>.</returns>
	/// <remarks>
	/// Derived hosts can override this method to implement admission rules such as throttling,
	/// deduplication, or domain-specific filtering.
	/// </remarks>
	protected virtual async Task<bool> Accept(ConcurrentQueue<TEntity> queue, TEntity message)
	{
		return await Task.FromResult(true);
	}

	/// <summary>
	/// Allows derived hosts to transform or filter dequeued messages before dispatching.
	/// </summary>
	/// <param name="messages">The dequeued message set.</param>
	/// <returns>A task whose result contains the message set to dispatch.</returns>
	protected virtual async Task<IImmutableList<TEntity>> OnDequeued(IImmutableList<TEntity> messages)
	{
		return await Task.FromResult(messages);
	}

	/// <summary>
	/// Called when the host discards a message that was never processed to completion: it expired or reached
	/// its maximum number of dequeues while waiting.
	/// </summary>
	/// <param name="services">The service provider of the current polling cycle.</param>
	/// <param name="message">The message that is about to be deleted.</param>
	/// <returns>A task representing the asynchronous operation.</returns>
	/// <remarks>
	/// Derived hosts can override this method to settle the work the message stood for, for example to mark it as failed.
	/// The handler runs in a scope of its own. When it throws, the exception is logged and the message is kept and offered again in the next cycle, up to a few attempts.
	/// </remarks>
	protected virtual async Task OnDiscarded(IServiceProvider services, TEntity message)
	{
		await Task.CompletedTask;
	}

	/// <summary>
	/// Retrieves and reserves queue messages for processing.
	/// </summary>
	/// <param name="cache">The queue cache used for candidate discovery and synchronization.</param>
	/// <param name="storage">The storage provider used for visibility updates.</param>
	/// <returns>An immutable list of reserved messages ready for dispatch.</returns>
	private async Task<IImmutableList<TEntity>> Query(IQueueMessageCache cache, IStorageProvider storage)
	{
		/*
		 * First, retrieve candidates.
		 */
		var targets = await SelectTargets(cache, storage);

		if (targets.Count == 0)
			return [];

		var result = new List<TEntity>();
		/*
		 * We must update each candidate so next requests won't get the same results.
		 */
		foreach (var target in targets)
		{
			var entity = target.Clone();

			if (entity is not TEntity typed)
				continue;

			entity.GetType().GetProperty(nameof(IQueueMessage.NextVisible))?.SetValue(entity, DateTimeOffset.UtcNow.Add(TimeSpan.FromSeconds(entity.PopInterval)));
			entity.GetType().GetProperty(nameof(IQueueMessage.DequeueTimestamp))?.SetValue(entity, DateTimeOffset.UtcNow);
			entity.GetType().GetProperty(nameof(IQueueMessage.DequeueCount))?.SetValue(entity, target.DequeueCount + 1);
			entity.GetType().GetProperty(nameof(IQueueMessage.PopReceipt))?.SetValue(entity, Guid.NewGuid());
			entity.GetType().GetProperty(nameof(IQueueMessage.State))?.SetValue(entity, State.Update);
			/*
			 * Queues use isolated storages which means they are not part of the shared transaction context.
			 */
			try
			{
				entity = await storage.Open<TEntity>().Update(typed, async (f) =>
				{
					var cloned = f.Clone();

					cloned.GetType().GetProperty(nameof(IQueueMessage.NextVisible))?.SetValue(cloned, DateTimeOffset.UtcNow.Add(TimeSpan.FromSeconds(entity.PopInterval)));
					cloned.GetType().GetProperty(nameof(IQueueMessage.State))?.SetValue(cloned, State.Update);

					await Task.CompletedTask;
					/*
					 * Do the manual merge
					 */
					return cloned;
				}, async () =>
				{
					/*
					 * Concurrency failed. refresh the cache to read it from a database.
					 */
					await cache.Refresh(entity.Id);

					var cached = await cache.Select(entity.Id);

					/*
					 * The row is gone (deleted elsewhere). The refresh dropped it from the cache; there is nothing to dequeue.
					 */
					if (cached is null)
						throw new MessageNotVisibleException();

					/*
					 * The row moved on since it was cached: a retry was postponed or the message is still pinged by its
					 * job, and the job's scope may have rolled back its own cache entries. The cache was refreshed from
					 * storage above; leave the message alone until it is visible again.
					 */
					if (cached.NextVisible > DateTimeOffset.UtcNow)
						throw new MessageNotVisibleException();

					await Task.CompletedTask;

					return Reserve(cached);
				}, new CallerContext());
			}
			catch (MessageNotVisibleException)
			{
				/*
				 * Not eligible any more; the cache has been refreshed and is committed with the cycle.
				 */
				continue;
			}

			if (entity is null)
				continue;
			/*
			 * Only if database call succeeds we'll continue.
			 */
			await cache.Update(entity);

			if (entity is TEntity ce)
				result.Add(ce);
		}

		return [.. result];
	}

	/// <summary>
	/// Reserves a message read again from the cache after the optimistic update of a dequeue lost to a concurrent change.
	/// </summary>
	/// <param name="cached">The message as the cache holds it after the refresh.</param>
	/// <returns>A copy of the message with a new visibility, dequeue count and pop receipt, to be stored in place of the row.</returns>
	internal static TEntity? Reserve(IQueueMessage cached)
	{
		/*
		 * The cache returns the message typed as the interface. Clone creates an instance of the static type it is given,
		 * and an interface has none: cast to the concrete entity type first (RA-1249).
		 */
		var cloned = cached.Required<TEntity>().Clone();

		cloned.GetType().GetProperty(nameof(IQueueMessage.NextVisible))?.SetValue(cloned, DateTimeOffset.UtcNow.Add(TimeSpan.FromSeconds(cloned.PopInterval)));
		cloned.GetType().GetProperty(nameof(IQueueMessage.DequeueTimestamp))?.SetValue(cloned, DateTimeOffset.UtcNow);
		cloned.GetType().GetProperty(nameof(IQueueMessage.DequeueCount))?.SetValue(cloned, cached.DequeueCount + 1);
		cloned.GetType().GetProperty(nameof(IQueueMessage.PopReceipt))?.SetValue(cloned, Guid.NewGuid());
		cloned.GetType().GetProperty(nameof(IQueueMessage.State))?.SetValue(cloned, State.Update);

		if (cloned is TEntity ce)
			return ce;

		return default;
	}

	/// <summary>
	/// Selects eligible dequeue candidates based on visibility, priority, and dispatcher capacity.
	/// </summary>
	/// <param name="cache">The queue cache containing candidate messages.</param>
	/// <param name="storage">The storage provider used for cleanup of invalid messages.</param>
	/// <returns>A list of selected message candidates.</returns>
	private async Task<List<TEntity>> SelectTargets(IQueueMessageCache cache, IStorageProvider storage)
	{
		/*
		 * First, let's make a call that will return all messages for the requested queue.
		 */
		var items = (await cache.Query()).OrderByDescending(f => f.Priority).ThenBy(f => f.NextVisible).ThenBy(f => f.Id);
		var result = new List<TEntity>();

		if (!items.Any())
			return result;

		var targets = new List<TEntity>();
		int? priority = null;

		foreach (var cached in items)
		{
			var i = cached;

			/*
			 * The cached row can be stale: a job's pings and a postpone are cached in its own scope, which is dropped
			 * when the job fails. Before anything is discarded the row is read again, so a message that is still being
			 * processed, or was postponed, is not deleted by its old state.
			 */
			if (Abandoned(i) && i.Action is not null)
			{
				await cache.Refresh(i.Id);

				if (await cache.Select(i.Id) is not IQueueMessage fresh)
					continue;

				i = fresh;
			}

			/*
			 * We don't have a cleanup task so this is a good place to check if the message
			 * is invalid.
			 */
			if (Abandoned(i))
			{
				var instance = typeof(TEntity).CreateInstance();

				if (instance is not TEntity te)
					continue;

				instance.GetType().GetProperty(nameof(IQueueMessage.Id))?.SetValue(instance, i.Id);
				instance.GetType().GetProperty(nameof(IQueueMessage.State))?.SetValue(instance, State.Delete);

				if (i is TEntity discarded)
				{
					Logger?.LogWarning("Queue message {Id} discarded (action {Action}, expire {Expire}, dequeue {Count}/{Max}).", i.Id, i.Action?.Name, i.Expire, i.DequeueCount, i.MaxDequeueCount);

					/*
					 * The owner could not settle the work (yet). Keep the message, it is offered again in the next cycle.
					 */
					if (!await Discard(discarded))
						continue;
				}

				/*
				 * It's invalid. Delete it.
				 */
				await storage.Open<TEntity>().Update(te);
				await cache.Delete(i.Id);

				continue;
			}
			/*
			 * Not yet past due.
			 */
			if (i.NextVisible > DateTimeOffset.UtcNow)
				continue;
			/*
			 * If priority has been passed the algorithm is a bit more complex.
			 */
			if (Dispatcher.MinPriority is not null)
			{
				/*
				 * It's not the first message hence we already have a priority.
				 */
				if (priority is not null)
				{
					/*
					 * Done. Items are sorted by priority and only one set of priorities
					 * is allowed to be returned to the caller.
					 */
					if (i.Priority < priority)
						break;
				}

				priority = i.Priority;
				/*
				 * Same as above. Items have lower priority than requested.
				 */
				if (i.Priority < Dispatcher.MinPriority)
					break;
			}
			/*
			 * It's a valid candidate.
			 */
			if (i is TEntity ti)
				targets.Add(ti);
		}

		if (targets.Count == 0)
			return result;
		/*
		 * Now sort them by priority and next visible than by the insert.
		 */
		var ordered = targets.OrderByDescending(f => f.Priority).ThenBy(f => f.NextVisible).ThenBy(f => f.Id);
		/*
		 * The number of results is less that is allowed by a caller so we can return the entire set.
		 */
		if (ordered.Count() <= Dispatcher.Available)
			return [.. ordered];
		/*
		 * Return only a subset of results, not more than caller requested.
		 */
		return [.. ordered.Take(Dispatcher.Available)];
	}

	/// <summary>
	/// Determines whether a message was left behind: it has no action, or it expired or ran out of dequeues and is not
	/// being processed right now.
	/// </summary>
	/// <remarks>
	/// A message that is still invisible is being processed. Its action settles it (a postponed retry, the last
	/// attempt), so it is only discarded once it is visible again and nobody took it.
	/// </remarks>
	private static bool Abandoned(IQueueMessage message)
	{
		return message.Action is null
			|| ((message.Expire <= DateTimeOffset.UtcNow || message.DequeueCount >= message.MaxDequeueCount) && message.NextVisible <= DateTimeOffset.UtcNow);
	}

	/// <summary>
	/// Lets <see cref="OnDiscarded"/> settle the work of a message that is about to be deleted.
	/// </summary>
	/// <param name="message">The message that is about to be deleted.</param>
	/// <returns><see langword="true"/> when the message can be deleted; <see langword="false"/> when the handler failed.</returns>
	/// <remarks>
	/// The handler runs in a scope of its own and is committed on its own, so its failure neither poisons nor is undone
	/// by the transaction of the polling cycle.
	/// </remarks>
	private async Task<bool> Discard(TEntity message)
	{
		await using var scope = await Scope.Create().WithSystemIdentity();

		try
		{
			await OnDiscarded(scope.ServiceProvider, message);
			await scope.Commit();

			_discardFailures.TryRemove(message.Id, out _);

			return true;
		}
		catch (Exception ex)
		{
			await scope.Rollback();

			Logger?.LogError(ex, "Queue message {Id} discard handler failed.", message.Id);

			/*
			 * A handler that keeps failing must not hold the message, and the cycle, forever.
			 */
			if (_discardFailures.AddOrUpdate(message.Id, 1, (_, count) => count + 1) < MaxDiscardAttempts)
				return false;

			_discardFailures.TryRemove(message.Id, out _);

			Logger?.LogError("Queue message {Id} is deleted, its discard handler failed {Count} times.", message.Id, MaxDiscardAttempts);

			return true;
		}
	}

	/// <summary>
	/// Returns a rejected message to immediate visibility by resetting its next visible timestamp.
	/// </summary>
	/// <param name="cache">The queue cache used to read and synchronize message state.</param>
	/// <param name="storage">The storage provider used to persist the visibility reset.</param>
	/// <param name="popReceipt">The pop receipt of the message to update.</param>
	/// <returns>A task representing the asynchronous update operation.</returns>
	private static async Task Update(TCache cache, IStorageProvider storage, Guid popReceipt)
	{
		var existing = (await cache.Select(popReceipt)).Required<TEntity>();
		var modified = existing.Clone();

		modified.GetType().GetProperty(nameof(IQueueMessage.NextVisible))?.SetValue(modified, DateTimeOffset.UtcNow);
		modified.GetType().GetProperty(nameof(IQueueMessage.State))?.SetValue(modified, State.Update);

		modified = await storage.Open<TEntity>().Update(modified, async (entity) =>
		{
			var cloned = entity.Clone();

			cloned.GetType().GetProperty(nameof(IQueueMessage.NextVisible))?.SetValue(cloned, DateTimeOffset.UtcNow);
			cloned.GetType().GetProperty(nameof(IQueueMessage.State))?.SetValue(cloned, State.Update);

			await Task.CompletedTask;

			return cloned;
		}, async () =>
		{
			await cache.Refresh(existing.Id);

			return (await cache.Select(existing.Id)).Required<TEntity>();
		}, new CallerContext());

		if (modified is not null)
			await cache.Update(modified);
	}

	/// <summary>
	/// Signals that a message whose cached state was stale is not visible in storage yet.
	/// </summary>
	private sealed class MessageNotVisibleException : Exception
	{
	}
}