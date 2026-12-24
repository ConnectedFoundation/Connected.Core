using Connected.Reflection.Merging;
using System.Text;
using System.Text.Json;

namespace Connected.Reflection;

public static class Serializer
{
	private static readonly JsonSerializerOptions _options;

	static Serializer()
	{
		_options = new JsonSerializerOptions
		{
			AllowTrailingCommas = true,
			IncludeFields = false,
			IgnoreReadOnlyFields = false,
			IgnoreReadOnlyProperties = true,
			PropertyNameCaseInsensitive = true,
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			WriteIndented = true
		};
	}

	internal static JsonSerializerOptions SerializerOptions => _options;

	public static async Task<T?> Deserialize<T>(string value)
	{
		using var ms = new MemoryStream(Encoding.UTF8.GetBytes(value));

		ms.Seek(0, SeekOrigin.Begin);

		return await JsonSerializer.DeserializeAsync<T>(ms, _options);
	}

	public static async Task<string?> Serialize(object value)
	{
		using var ms = new MemoryStream();

		await System.Text.Json.JsonSerializer.SerializeAsync(ms, value, JsonSerializerOptions.Default);

		ms.Seek(0, SeekOrigin.Begin);

		return Encoding.UTF8.GetString(ms.ToArray());
	}

	public static T Merge<T>(T destination, params object?[] sources)
	{
		if (destination is null)
			return destination;

		if (sources is null || sources.Length == 0)
			return destination;

		new ObjectMerger().Merge(destination, sources);

		return destination;
	}

	/// <summary>
	/// Writes the values of a request into an object. Unlike <see cref="Merge{T}(T, object?[])"/>, a value that cannot be read is refused.
	/// </summary>
	/// <param name="destination">The object to write to.</param>
	/// <param name="request">The values by the name of their field.</param>
	/// <returns>The object written to.</returns>
	/// <exception cref="System.ComponentModel.DataAnnotations.ValidationException">Thrown when a value cannot be read; the message names the field and the value.</exception>
	internal static T MergeRequest<T>(T destination, IDictionary<string, object?> request)
	{
		if (destination is not null)
			new RequestMerger().Merge(destination, request);

		return destination;
	}

	public static T Merge<T>(params object?[] sources)
	{
		var instance = Activator.CreateInstance<T>();

		return Merge(instance, sources);
	}
}
