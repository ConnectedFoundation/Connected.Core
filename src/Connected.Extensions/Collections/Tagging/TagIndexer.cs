using Connected.Entities;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Connected.Collections.Tagging;

/// <summary>
/// Indexes entities by the tags they carry, so entities can be found by tag without scanning them all.
/// </summary>
/// <remarks>
/// The indexer is typically held in a static member and used by many requests at once. Every tag maps to an immutable
/// list that is replaced as a whole, never modified in place, so a reader always sees a complete list and no
/// operation needs a lock.
/// </remarks>
/// <typeparam name="TEntity">The type of the indexed entity.</typeparam>
/// <typeparam name="TPrimaryKey">The type of the entity primary key.</typeparam>
public class TagIndexer<TEntity, TPrimaryKey>
	where TEntity : ITaggedEntity<TPrimaryKey>
	where TPrimaryKey : notnull
{
	public const char TagDelimiter = ',';

	private volatile ConcurrentDictionary<string, ImmutableList<TEntity>> _items;

	public TagIndexer()
	{
		_items = Create();
	}

	/// <summary>
	/// Replaces the content of the index with the specified items.
	/// </summary>
	/// <remarks>
	/// The new index is built aside and swapped in, so concurrent queries see either the previous or the new index,
	/// never a half-built one. Invalidations that run while the index is being rebuilt apply to the previous index.
	/// </remarks>
	/// <param name="items">The items to index.</param>
	public void Index(IImmutableList<TEntity>? items)
	{
		var result = Create();

		if (items is not null)
		{
			foreach (var item in items)
			{
				foreach (var token in Tokenize(item))
					result.AddOrUpdate(token, _ => [item], (_, list) => list.Contains(item) ? list : list.Add(item));
			}
		}

		_items = result;
	}

	/// <summary>
	/// Replaces the indexed entry of the specified item, so it is found under its current tags only.
	/// </summary>
	/// <param name="item">The item with its current tags.</param>
	public void Invalidate(TEntity item)
	{
		var id = item.Id;
		var tokens = Tokenize(item);
		var items = _items;

		foreach (var key in items.Keys)
		{
			if (!tokens.Contains(key))
				RemoveFrom(items, key, id);
		}

		foreach (var token in tokens)
			items.AddOrUpdate(token, _ => [item], (_, list) => Without(list, id).Add(item));
	}

	/// <summary>
	/// Removes the entity with the specified id from all tags.
	/// </summary>
	/// <param name="id">The primary key of the entity to remove.</param>
	public void Remove(TPrimaryKey id)
	{
		var items = _items;

		foreach (var key in items.Keys)
			RemoveFrom(items, key, id);
	}

	public IImmutableList<TEntity> Query(List<string> tags)
	{
		var items = _items;
		var result = new List<TEntity>();

		foreach (var token in tags)
		{
			if (items.TryGetValue(token, out var entities))
			{
				foreach (var entity in entities)
				{
					if (result.Contains(entity))
						continue;

					result.Add(entity);
				}
			}
		}

		return result.ToImmutableList();
	}

	public IImmutableList<TEntity> Query(string tags)
	{
		return Query([.. tags.Split(TagDelimiter, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]);
	}

	private static void RemoveFrom(ConcurrentDictionary<string, ImmutableList<TEntity>> items, string key, TPrimaryKey id)
	{
		if (!items.TryGetValue(key, out var list) || !Contains(list, id))
			return;

		items.AddOrUpdate(key, _ => ImmutableList<TEntity>.Empty, (_, current) => Without(current, id));
	}

	private static bool Contains(ImmutableList<TEntity> list, TPrimaryKey id)
	{
		return list.Exists(f => Comparer.Default.Compare(f.Id, id) == 0);
	}

	private static ImmutableList<TEntity> Without(ImmutableList<TEntity> list, TPrimaryKey id)
	{
		return list.RemoveAll(f => Comparer.Default.Compare(f.Id, id) == 0);
	}

	private static HashSet<string> Tokenize(TEntity item)
	{
		var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		if (item.Tags is null)
			return result;

		foreach (var token in item.Tags.Split(TagDelimiter))
			result.Add(token);

		return result;
	}

	private static ConcurrentDictionary<string, ImmutableList<TEntity>> Create()
	{
		return new(StringComparer.OrdinalIgnoreCase);
	}
}
