using Connected.Collections.Tagging;
using Connected.Entities;
using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Connected.Caching.Tests;

/// <summary>
/// Holds that the tag indexer finds entities by their current tags, and that it stays consistent when it is
/// invalidated, queried and rebuilt from many threads at once.
/// </summary>
[TestClass]
public sealed class TagIndexerTests
{
	private sealed record Tagged : ITaggedEntity<int>
	{
		public int Id { get; init; }
		public string? Tags { get; init; }
		public State State { get; init; }
	}

	[TestMethod]
	public void QueryFindsItemsByAnyOfTheTags()
	{
		var indexer = Create(new Tagged { Id = 1, Tags = "a,b" }, new Tagged { Id = 2, Tags = "b" }, new Tagged { Id = 3, Tags = "c" });

		CollectionAssert.AreEquivalent(new[] { 1, 2 }, Ids(indexer.Query("a,b")));
		CollectionAssert.AreEquivalent(new[] { 3 }, Ids(indexer.Query("C")));
		Assert.AreEqual(0, indexer.Query("d").Count);
	}

	[TestMethod]
	public void RemoveDropsTheItemFromEveryTag()
	{
		var indexer = Create(new Tagged { Id = 1, Tags = "a,b" }, new Tagged { Id = 2, Tags = "b" });

		indexer.Remove(1);

		Assert.AreEqual(0, indexer.Query("a").Count);
		CollectionAssert.AreEquivalent(new[] { 2 }, Ids(indexer.Query("b")));
	}

	[TestMethod]
	public void InvalidateMovesTheItemToItsCurrentTags()
	{
		var indexer = Create(new Tagged { Id = 1, Tags = "a,b" });

		indexer.Invalidate(new Tagged { Id = 1, Tags = "b,c" });

		Assert.AreEqual(0, indexer.Query("a").Count);
		CollectionAssert.AreEqual(new[] { 1 }, Ids(indexer.Query("b")));
		CollectionAssert.AreEqual(new[] { 1 }, Ids(indexer.Query("c")));
	}

	[TestMethod]
	public void InvalidateWithoutTagsRemovesTheItem()
	{
		var indexer = Create(new Tagged { Id = 1, Tags = "a" });

		indexer.Invalidate(new Tagged { Id = 1, Tags = null });

		Assert.AreEqual(0, indexer.Query("a").Count);
	}

	[TestMethod]
	public void InvalidateKeepsTheItemOnceUnderATag()
	{
		var indexer = Create(new Tagged { Id = 1, Tags = "a" });

		indexer.Invalidate(new Tagged { Id = 1, Tags = "a" });
		indexer.Invalidate(new Tagged { Id = 1, Tags = "a" });

		CollectionAssert.AreEqual(new[] { 1 }, Ids(indexer.Query("a")));
	}

	[TestMethod]
	public void IndexReplacesPreviousContent()
	{
		var indexer = Create(new Tagged { Id = 1, Tags = "a" });

		indexer.Index(ImmutableList.Create<Tagged>(new Tagged { Id = 2, Tags = "b" }));

		Assert.AreEqual(0, indexer.Query("a").Count);
		CollectionAssert.AreEqual(new[] { 2 }, Ids(indexer.Query("b")));
	}

	/// <summary>
	/// Writers keep invalidating and removing the same items while readers query them. No operation may throw, and no
	/// query may return a missing item, which is what a list modified under a reader used to produce.
	/// </summary>
	[TestMethod]
	public async Task ConcurrentInvalidateRemoveAndQueryNeverFailAndLeaveAConsistentIndex()
	{
		const int items = 200;
		const int writers = 8;
		const int readers = 4;
		const int rounds = 2_000;

		var indexer = Create(Enumerable.Range(1, items).Select(i => new Tagged { Id = i, Tags = "x,y" }).ToArray());
		var failures = new ConcurrentBag<Exception>();
		using var done = new CancellationTokenSource();

		var readerTasks = Enumerable.Range(0, readers).Select(_ => Task.Factory.StartNew(() =>
		{
			while (!done.IsCancellationRequested)
			{
				try
				{
					foreach (var item in indexer.Query("x,y,z"))
						Assert.IsNotNull(item);
				}
				catch (Exception ex)
				{
					failures.Add(ex);
				}
			}
		}, TaskCreationOptions.LongRunning)).ToArray();

		var writerTasks = Enumerable.Range(0, writers).Select(w => Task.Factory.StartNew(() =>
		{
			var random = new Random(w);

			for (var i = 0; i < rounds; i++)
			{
				var id = random.Next(1, items + 1);

				try
				{
					if (random.Next(3) == 0)
						indexer.Remove(id);
					else
						indexer.Invalidate(new Tagged { Id = id, Tags = random.Next(2) == 0 ? "x,y" : "y,z" });
				}
				catch (Exception ex)
				{
					failures.Add(ex);
				}
			}
		}, TaskCreationOptions.LongRunning)).ToArray();

		await Task.WhenAll(writerTasks);
		await done.CancelAsync();
		await Task.WhenAll(readerTasks);

		Assert.AreEqual(0, failures.Count, failures.FirstOrDefault()?.ToString());

		/*
		 * After the writers are done, a plain invalidation of every item must leave exactly those items under their tags,
		 * with nothing lost and nothing left behind under the tag they moved away from.
		 */
		for (var i = 1; i <= items; i++)
			indexer.Invalidate(new Tagged { Id = i, Tags = "x,y" });

		Assert.AreEqual(items, indexer.Query("x").Count);
		Assert.AreEqual(items, indexer.Query("y").Count);
		Assert.AreEqual(0, indexer.Query("z").Count);
	}

	private static TagIndexer<Tagged, int> Create(params Tagged[] items)
	{
		var indexer = new TagIndexer<Tagged, int>();

		indexer.Index(items.ToImmutableList());

		return indexer;
	}

	private static int[] Ids(IImmutableList<Tagged> items)
	{
		return [.. items.Select(f => f.Id)];
	}
}
