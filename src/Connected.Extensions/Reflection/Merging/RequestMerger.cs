using Connected.Annotations;
using Connected.Net.Rest;
using Microsoft.Extensions.Primitives;
using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Connected.Reflection.Merging;

/// <summary>
/// Writes the values of a request into the object an operation takes, and refuses a value it cannot read.
/// </summary>
/// <remarks>
/// <see cref="ObjectMerger"/> copies between objects of the server and passes over what does not fit. For a request that would
/// mean that a value the sender did send is stored as missing, without a word. Here the first such value ends the request: the
/// refusal names the field and the value. A field that was left out, or sent as null, is not refused; whether it may be missing
/// is for the validation to say.
/// </remarks>
internal sealed class RequestMerger : Merger
{
	/// <summary>The longest part of a value that a refusal repeats.</summary>
	private const int MaxValueLength = 100;

	/// <summary>
	/// Writes the values of a request into an object.
	/// </summary>
	/// <param name="destination">The object to write to.</param>
	/// <param name="request">The values by the name of their field. Upper and lower case are not told apart.</param>
	/// <exception cref="ValidationException">Thrown when a value cannot be read as what its field holds.</exception>
	public void Merge(object destination, IDictionary<string, object?> request)
	{
		Fill(destination, request, null);
	}

	/// <summary>
	/// Reads one value as the given type.
	/// </summary>
	/// <param name="value">The value as it was sent.</param>
	/// <param name="type">The type to read it as.</param>
	/// <param name="path">The name of the field, as the refusal should give it.</param>
	/// <returns>The value in the given type, or <see langword="null"/> when the value is <see langword="null"/>.</returns>
	/// <exception cref="ValidationException">Thrown when the value cannot be read as the type.</exception>
	public object? Read(object? value, Type type, string path)
	{
		/*
		 * A form gives every name as a set of texts.
		 */
		if (value is StringValues texts)
			value = texts.Count > 1 ? texts.ToList() : texts.ToString();

		if (value is null || type.IsInstanceOfType(value))
			return value;

		var target = Nullable.GetUnderlyingType(type) ?? type;

		if (target.IsTypePrimitive())
			return ReadSimple(value, target, path);

		if (IsCollection(target))
			return ReadCollection(value, target, null, path);

		if (value is not IDictionary<string, object?> values)
			throw Unreadable(value, path);

		var result = CreateInstance(target);

		Fill(result, values, path);

		return result;
	}

	private void Fill(object destination, IDictionary<string, object?> request, string? path)
	{
		var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

		foreach (var value in request)
			values.TryAdd(value.Key, value.Value);

		foreach (var property in Properties.GetImplementedProperties(destination))
		{
			if (property.FindAttribute<MergeableAttribute>() is MergeableAttribute mergeable && !mergeable.IsMergeable)
				continue;

			var sent = values.TryGetValue(property.Name, out var value);
			var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);

			FillProperty(destination, property, sent, value, path is null ? name : $"{path}.{name}");
		}
	}

	private void FillProperty(object destination, PropertyInfo property, bool sent, object? value, string path)
	{
		if (property.PropertyType == typeof(object) || property.PropertyType.IsTypePrimitive())
		{
			if (sent && property.CanWrite)
				property.SetValue(destination, Read(value, property.PropertyType, path));
		}
		else if (IsCollection(property.PropertyType))
		{
			if (value is null)
				return;

			if (property.CanWrite)
				property.SetValue(destination, Read(value, property.PropertyType, path));
			else if (property.GetValue(destination) is object existing)
				ReadCollection(value, property.PropertyType, existing, path);
		}
		else if (property.CanWrite)
		{
			if (value is not null and not IDictionary<string, object?>)
			{
				property.SetValue(destination, Read(value, property.PropertyType, path));

				return;
			}

			/*
			 * An object that was not sent is still created, so that the validation finds what is required in it.
			 */
			var instance = property.GetValue(destination) ?? CreateInstance(property.PropertyType);

			property.SetValue(destination, instance);

			if (value is IDictionary<string, object?> values)
				Fill(instance, values, path);
		}
	}

	private static object ReadSimple(object value, Type type, string path)
	{
		/*
		 * A list or an object is not one value. An empty text is no number and no date, but some converters read it as the year 1.
		 */
		if (!value.GetType().IsTypePrimitive()
			|| type != typeof(char) && value is string text && string.IsNullOrWhiteSpace(text))
			throw Unreadable(value, path);

		try
		{
			return Types.Convert(value, type) ?? throw Unreadable(value, path);
		}
		catch (Exception ex) when (ex is not ValidationException)
		{
			throw Unreadable(value, path);
		}
	}

	private object ReadCollection(object value, Type type, object? existing, string path)
	{
		if (Arguments(type, typeof(IDictionary<,>)) is [Type keyType, Type valueType])
		{
			if (value is not IDictionary<string, object?> values)
				throw Unreadable(value, path);

			var dictionary = existing ?? CreateCollection(type, typeof(Dictionary<,>).MakeGenericType(keyType, valueType));

			foreach (var item in values)
				Add(dictionary, [keyType, valueType], [Read(item.Key, keyType, path), Read(item.Value, valueType, $"{path}.{item.Key}")]);

			return dictionary;
		}

		/*
		 * An object is not a list. One value is a list of one, which is how a query string writes it.
		 */
		if (value is IDictionary<string, object?>)
			throw Unreadable(value, path);

		var elementType = type.GetElementType() ?? Arguments(type, typeof(IEnumerable<>))?[0] ?? typeof(object);
		var elements = value is IEnumerable and not string ? GetElements(value) : [value];
		var items = elements.Select((f, i) => Read(f, elementType, $"{path}[{i}]")).ToList();

		if (type.IsArray)
		{
			var array = Array.CreateInstance(elementType, items.Count);

			for (var i = 0; i < items.Count; i++)
				array.SetValue(items[i], i);

			return array;
		}

		var result = existing ?? CreateCollection(type, typeof(List<>).MakeGenericType(elementType));

		foreach (var item in items)
			Add(result, [elementType], [item]);

		return result;
	}

	/// <summary>
	/// Creates a collection of the given type. An interface such as a read-only list has nothing to create, so the usual type stands in.
	/// </summary>
	private static object CreateCollection(Type type, Type usual)
	{
		return CreateInstance(type.IsInterface && usual.IsAssignableTo(type) ? usual : type);
	}

	private static void Add(object collection, Type[] types, object?[] values)
	{
		var method = collection.GetType().GetMethod(nameof(IList.Add), BindingFlags.Public | BindingFlags.Instance, types)
			?? throw new InvalidOperationException($"{collection.GetType().ShortName()}.{nameof(IList.Add)}");

		method.Invoke(collection, values);
	}

	private static bool IsCollection(Type type)
	{
		return type.IsArray || type.IsAssignableTo(typeof(IEnumerable));
	}

	/// <summary>
	/// Gives the type arguments with which a type implements a generic interface.
	/// </summary>
	private static Type[]? Arguments(Type type, Type definition)
	{
		return type.GetInterfaces().Prepend(type)
			.FirstOrDefault(f => f.IsGenericType && f.GetGenericTypeDefinition() == definition)?.GetGenericArguments();
	}

	private static ValidationException Unreadable(object value, string path)
	{
		var text = value switch
		{
			IDictionary => "{ }",
			IEnumerable and not string => "[ ]",
			_ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
		};

		if (text.Length > MaxValueLength)
			text = $"{text[..MaxValueLength]}...";

		return new ValidationException(string.Format(CultureInfo.InvariantCulture, RestStrings.ValUnreadableValue, path, text));
	}
}
