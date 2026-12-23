using Connected.Reflection;
using Connected.Services;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace Connected.Net.Rest.OpenApi.Generation;

/// <summary>
/// Finds the class behind a Dto interface, as the server does: the one registered for it.
/// </summary>
/// <remarks>
/// A service operation takes an interface, but the request is read into the registered class and validated against that
/// class, so its attributes (<c>[Required]</c> first of all) decide what is refused. Reading only the interface leaves
/// every required field out of the document.
/// </remarks>
/// <param name="services">Where the Dto classes are registered.</param>
/// <param name="logger">Told of a Dto that cannot be created.</param>
internal sealed class DtoImplementations(IServiceProvider services, ILogger<DtoImplementations> logger)
{
	private readonly Dictionary<Type, Type?> _types = [];

	/// <summary>Returns an attribute of a property, from the contract or from the class that implements it.</summary>
	/// <typeparam name="T">The attribute.</typeparam>
	/// <param name="contract">The type an operation takes.</param>
	/// <param name="property">Its property.</param>
	/// <returns>The attribute, the contract's own first, or <see langword="null"/> if neither carries one.</returns>
	public T? FindAttribute<T>(Type contract, PropertyInfo property) where T : Attribute =>
		property.FindAttribute<T>() ?? FindProperty(contract, property)?.FindAttribute<T>();

	/// <summary>Returns the property of the implementing class that stands behind a contract's property.</summary>
	/// <param name="contract">The type an operation takes.</param>
	/// <param name="property">Its property.</param>
	/// <returns>The property, or <see langword="null"/> if the contract is a class itself or nothing is registered for it.</returns>
	public PropertyInfo? FindProperty(Type contract, PropertyInfo property) =>
		Implementation(contract)?.GetProperties(BindingFlags.Public | BindingFlags.Instance).FirstOrDefault(f => f.Name == property.Name);

	private Type? Implementation(Type contract)
	{
		/*
		 * Only a Dto is created to learn its class: responses are described by the same rules, and an interface found there
		 * may be a service.
		 */
		if (!contract.IsInterface || !typeof(IDto).IsAssignableFrom(contract))
			return null;

		if (_types.TryGetValue(contract, out var known))
			return known;

		Type? result = null;

		try
		{
			result = services.GetService(contract)?.GetType();
		}
		catch (Exception ex)
		{
			/*
			 * One Dto that cannot be created must not take the whole document down; it is described from its contract alone.
			 */
			logger.LogWarning(ex, "The class behind {Contract} could not be created, so its required fields are not documented.", contract);
		}

		return _types[contract] = result;
	}
}
