using Connected.Annotations;
using Connected.Collections;
using Connected.Runtime;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Connected.Services;

internal class MiddlewareService : IMiddlewareService
{
	private static readonly Lock _lock = new();
	/*
	 * A type's attributes never change, and reading them by reflection creates them anew each time. Every call asks, so they are read once
	 * per type. The table holds its types weakly, so a type that is unloaded is not kept alive by it.
	 */
	private static readonly ConditionalWeakTable<Type, (string? Method, Type Argument)[]> Bindings = new();

	static MiddlewareService()
	{
		Endpoints = new();
	}

	public MiddlewareService(IServiceProvider services, IRuntimeService runtime)
	{
		Services = services;
		Runtime = runtime;

		if (!IsInitialized)
		{
			lock (_lock)
			{
				if (!IsInitialized)
					Initialize();
			}
		}
	}

	private static bool IsInitialized { get; set; }
	private static ConcurrentDictionary<string, List<Type>> Endpoints { get; set; }
	private IServiceProvider Services { get; }
	private IRuntimeService Runtime { get; }

	public async Task<IImmutableList<TEndpoint>> Query<TEndpoint>(CancellationToken? cancellationToken = null) where TEndpoint : IMiddleware
	{
		return await Query<TEndpoint>(null, cancellationToken);
	}

	public async Task<IImmutableList<IMiddleware>> Query(Type type, CancellationToken? cancellationToken = null)
	{
		return await Query(type, null, cancellationToken);
	}

	public async Task<IImmutableList<TEndpoint>> Query<TEndpoint>(ICallerContext? context, CancellationToken? cancellationToken = null) where TEndpoint : IMiddleware
	{
		var key = typeof(TEndpoint).FullName;

		if (key is null || Endpoints is null)
			return [];

		if (!Endpoints.TryGetValue(key, out List<Type>? items) || items is null)
			return [];

		var result = new List<TEndpoint>();

		foreach (var type in items)
		{
			if (!Validate(context, type))
				continue;

			if (Services.GetService(type) is object service)
				result.Add((TEndpoint)service);
		}

		result.SortByPriority();

		var tasks = new List<Task>();

		foreach (var r in result)
			tasks.Add(r.Initialize(cancellationToken));

		await Task.WhenAll(tasks);

		return [..result];
	}

	public async Task<IImmutableList<IMiddleware>> Query(Type type, ICallerContext? context, CancellationToken? cancellationToken = null)
	{
		var key = type.FullName;

		if (key is null || Endpoints is null)
			return [];

		if (!Endpoints.TryGetValue(key, out List<Type>? items) || items is null)
			return [];

		var result = new List<IMiddleware>();

		foreach (var t in items)
		{
			if (!Validate(context, t))
				continue;

			if (Services.GetService(t) is IMiddleware service)
				result.Add(service);
		}

		result.SortByPriority();

		foreach (var r in result)
			await r.Initialize(cancellationToken);

		return [.. result];
	}
	public async Task<TEndpoint?> First<TEndpoint>(CancellationToken? cancellationToken = null)
		where TEndpoint : IMiddleware
	{
		return await First<TEndpoint>(null, cancellationToken);
	}

	public async Task<TEndpoint?> First<TEndpoint>(string? id, CancellationToken? cancellationToken = null)
		where TEndpoint : IMiddleware
	{
		var types = Resolve(typeof(TEndpoint), id);

		foreach (var type in types)
		{
			if (!Validate(null, type))
				continue;

			if (Services.GetService(type) is object service)
			{
				var r = (TEndpoint)service;
				await r.Initialize(cancellationToken);

				return r;
			}
		}

		return default;
	}

	public async Task<IMiddleware?> First(Type type, CancellationToken? cancellationToken = null)
	{
		return await First(type, null, cancellationToken);
	}

	public async Task<IMiddleware?> First(Type type, string? id, CancellationToken? cancellationToken = null)
	{
		var types = Resolve(type, id);

		foreach (var t in types)
		{
			if (!Validate(null, t))
				continue;

			if (Services.GetService(t) is IMiddleware service)
			{
				await service.Initialize(cancellationToken);

				return service;
			}
		}

		return default;
	}

	private static List<Type> Resolve(Type type, string? id)
	{
		var key = type.FullName;

		if (key is null || Endpoints is null)
			return [];

		if (!Endpoints.TryGetValue(key, out List<Type>? items) || items is null)
			return [];

		var types = new List<Type>();

		foreach (var t in items)
		{
			if (id is not null)
			{
				var attr = t.GetCustomAttribute<MiddlewareIdAttribute>();

				if (attr is null || !string.Equals(attr.Id, id, StringComparison.Ordinal))
					continue;
			}

			types.Add(t);
		}

		if (types.Count == 0)
			return [];

		types.SortByPriority();

		return types;
	}

	private static bool Validate(ICallerContext? context, Type type)
	{
		if (context is null)
			return true;

		var bindings = Bindings.GetValue(type, ReadBindings);

		foreach (var (method, argument) in bindings)
		{
			if (!string.Equals(method, context.Method, StringComparison.Ordinal))
				continue;

			if (argument == context.Sender?.GetType())
				return true;

			var argumentName = argument.FullName;

			if (argumentName is not null && argument.IsInterface)
			{
				if (context.Sender is Type senderType && senderType.GetInterface(argumentName) is not null)
					return true;
				else if (context.Sender?.GetType().GetInterface(argumentName) is not null)
					return true;
			}
		}

		// A type bound to nothing is taken by every caller.
		return bindings.Length == 0;
	}

	/// <summary>
	/// The components and methods a middleware type is bound to by its <see cref="MiddlewareAttribute{TComponent}"/> attributes.
	/// </summary>
	private static (string? Method, Type Argument)[] ReadBindings(Type type)
	{
		var result = new List<(string? Method, Type Argument)>();

		foreach (var attribute in type.GetCustomAttributes())
		{
			var attributeType = attribute.GetType();

			if (!attributeType.IsGenericType || attributeType.GetGenericTypeDefinition() != typeof(MiddlewareAttribute<>))
				continue;

			var method = attributeType.GetProperty(nameof(MiddlewareAttribute<object>.Method));

			result.Add((method?.GetValue(attribute) as string, attributeType.GetGenericArguments()[0]));
		}

		return [.. result];
	}

	private void Initialize()
	{
		IsInitialized = true;

		foreach (var middleware in Runtime.QueryMiddlewares().Result)
		{
			var interfaces = middleware.GetImplementedMiddlewares();

			foreach (var i in interfaces)
			{
				var fullName = i.FullName;

				if (fullName is null)
					continue;
				/*
				 * There are two things to consider:
				 * - middleware can implement interface which inherits from middleware
				 * - middleware can implement middleware interface directly
				 * In the first case we must map all interfaces since they are probably
				 * registered in the DI and their corresponding types are not directly
				 * accessible via DI.
				 */
				foreach (var j in interfaces)
				{
					if (i == j)
						continue;

					if (j.IsAssignableTo(i))
					{
						if (Endpoints.TryGetValue(fullName, out List<Type>? interfaceList))
							interfaceList.Add(j);
						else
							Endpoints.TryAdd(fullName, [j]);
					}
				}
				/*
				 * We might add a check here in the future and add the type itself
				 * only if it not implements any interfaces.
				 */
				if (Endpoints.TryGetValue(fullName, out List<Type>? list))
					list.Add(middleware);
				else
					Endpoints.TryAdd(fullName, [middleware]);
			}
			/*
			 * Type directly implements middleware, no intermediate interfaces,
			 * let's map the type itself.
			 */
			if (interfaces.Count == 0)
			{
				if (string.IsNullOrWhiteSpace(middleware.FullName))
					continue;

				if (Endpoints.TryGetValue(middleware.FullName, out List<Type>? list))
					list.Add(middleware);
				else
					Endpoints.TryAdd(middleware.FullName, [middleware]);
			}
		}
	}
}
