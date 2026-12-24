using Connected.Net.Rest.OpenApi.Documentation;
using Connected.Reflection;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;

namespace Connected.Net.Rest.OpenApi.Generation;

/// <summary>
/// Builds <see cref="OpenApiSchema"/> instances from CLR types via reflection, registering
/// complex (Dto) types as reusable components keyed by type so recursive graphs terminate.
/// </summary>
internal sealed class OpenApiSchemaBuilder(IDictionary<string, OpenApiSchema> components, XmlDocumentationProvider documentation, DtoImplementations implementations)
{
	private readonly Dictionary<Type, OpenApiSchema> _references = [];

	public OpenApiSchema Build(Type type)
	{
		type = Nullable.GetUnderlyingType(type) ?? type;

		if (TryBuildPrimitive(type, out var primitive))
			return primitive;

		if (TryBuildDictionary(type, out var dictionary))
			return dictionary;

		if (TryBuildEnumerable(type, out var array))
			return array;

		return BuildReference(type);
	}

	/// <summary>
	/// What is known about a field: what it is for, its rules, and what its values mean. The contract's comment comes first;
	/// the implementing class's stands in where the contract has none.
	/// </summary>
	/// <param name="contract">The type an operation takes or returns.</param>
	/// <param name="property">Its property.</param>
	public string? Describe(Type contract, PropertyInfo property)
	{
		var text = documentation.GetDescription(property);

		if (text is null && implementations.FindProperty(contract, property) is PropertyInfo implementing)
			text = documentation.GetDescription(implementing);

		return XmlDocumentationProvider.Join([text, documentation.GetValueDescriptions(property.PropertyType), OffsetRule(property.PropertyType)]);
	}

	/// <summary>
	/// How a moment has to be written; null for a field of any other type. It holds for every such field, so it is said here
	/// and not in each comment. A moment without its offset is not refused: it is read as the server's local time.
	/// </summary>
	private static string? OffsetRule(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(DateTimeOffset)
		? "Written with its offset from UTC, for example 2026-01-31T06:00:00+01:00. Without the offset it is read in the server's time zone, which may not be the sender's."
		: null;

	/// <summary>
	/// Whether a request without the field is refused, by the contract or by the class the request is validated against.
	/// </summary>
	/// <param name="contract">The type an operation takes.</param>
	/// <param name="property">Its property.</param>
	public bool IsRequired(Type contract, PropertyInfo property) => implementations.FindAttribute<RequiredAttribute>(contract, property) is not null;

	private static bool TryBuildPrimitive(Type type, out OpenApiSchema schema)
	{
		if (type == typeof(string) || type == typeof(char))
		{
			schema = new OpenApiSchema { Type = "string" };
			return true;
		}

		if (type == typeof(Guid))
		{
			schema = new OpenApiSchema { Type = "string", Format = "uuid" };
			return true;
		}

		if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
		{
			schema = new OpenApiSchema { Type = "string", Format = "date-time" };
			return true;
		}

		/*
		 * A day and a time of day are read from text. Without these two they would be described by the parts of their
		 * .NET type, and a request written that way arrives without the value.
		 */
		if (type == typeof(DateOnly))
		{
			schema = new OpenApiSchema { Type = "string", Format = "date" };
			return true;
		}

		if (type == typeof(TimeOnly))
		{
			schema = new OpenApiSchema { Type = "string", Format = "time" };
			return true;
		}

		if (type == typeof(TimeSpan))
		{
			schema = new OpenApiSchema { Type = "string", Format = "duration" };
			return true;
		}

		if (type == typeof(bool))
		{
			schema = new OpenApiSchema { Type = "boolean" };
			return true;
		}

		if (type.IsEnum)
		{
			schema = new OpenApiSchema
			{
				Type = "string",
				Enum = [.. Enum.GetNames(type).Select(f => (IOpenApiAny)new OpenApiString(f))]
			};
			return true;
		}

		if (type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) || type == typeof(int) || type == typeof(uint))
		{
			schema = new OpenApiSchema { Type = "integer", Format = "int32" };
			return true;
		}

		if (type == typeof(long) || type == typeof(ulong))
		{
			schema = new OpenApiSchema { Type = "integer", Format = "int64" };
			return true;
		}

		if (type == typeof(float))
		{
			schema = new OpenApiSchema { Type = "number", Format = "float" };
			return true;
		}

		if (type == typeof(double) || type == typeof(decimal))
		{
			schema = new OpenApiSchema { Type = "number", Format = "double" };
			return true;
		}

		if (type == typeof(object) || type == typeof(void))
		{
			schema = new OpenApiSchema { Type = "object" };
			return true;
		}

		schema = null!;
		return false;
	}

	/// <summary>
	/// A dictionary is written as one JSON object, its keys as the names of the fields. It has to be recognised before the
	/// enumerables, because it is also a list of pairs, and a request that sends it as a list arrives without any of them.
	/// </summary>
	private bool TryBuildDictionary(Type type, out OpenApiSchema schema)
	{
		var dictionary = new[] { type }.Concat(type.GetInterfaces())
			.FirstOrDefault(f => f.IsGenericType && (f.GetGenericTypeDefinition() == typeof(IDictionary<,>) || f.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)));

		if (dictionary is null)
		{
			schema = null!;
			return false;
		}

		var value = dictionary.GetGenericArguments()[1];

		schema = new OpenApiSchema
		{
			Type = "object",
			/*
			 * A value of any type is described by an empty schema; "object" would rule out text and numbers.
			 */
			AdditionalProperties = value == typeof(object) ? new OpenApiSchema() : Build(value)
		};

		return true;
	}

	private bool TryBuildEnumerable(Type type, out OpenApiSchema schema)
	{
		if (type != typeof(string) && type.IsArray && type.GetElementType() is Type elementType)
		{
			schema = new OpenApiSchema { Type = "array", Items = Build(elementType) };
			return true;
		}

		if (type != typeof(string) && type.IsGenericType)
		{
			var enumerableInterface = new[] { type }.Concat(type.GetInterfaces())
				.FirstOrDefault(f => f.IsGenericType && f.GetGenericTypeDefinition() == typeof(IEnumerable<>));

			if (enumerableInterface is not null)
			{
				schema = new OpenApiSchema { Type = "array", Items = Build(enumerableInterface.GetGenericArguments()[0]) };
				return true;
			}
		}

		if (type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type))
		{
			schema = new OpenApiSchema { Type = "array", Items = new OpenApiSchema { Type = "object" } };
			return true;
		}

		schema = null!;
		return false;
	}

	private OpenApiSchema BuildReference(Type type)
	{
		if (_references.TryGetValue(type, out var existing))
			return existing;

		var id = SchemaId(type);
		var reference = new OpenApiSchema { Reference = new OpenApiReference { Type = ReferenceType.Schema, Id = id } };

		/*
		 * Register the reference before walking properties so that a Dto graph referencing
		 * itself (directly or transitively) terminates instead of recursing forever.
		 */
		_references[type] = reference;

		var schema = new OpenApiSchema
		{
			Type = "object",
			Properties = new Dictionary<string, OpenApiSchema>(),
			Description = documentation.GetSummary(type)
		};

		components[id] = schema;

		foreach (var property in type.GetInheritedProperites().DistinctBy(f => f.Name))
		{
			if (property.GetIndexParameters().Length > 0)
				continue;

			var propertySchema = Build(property.PropertyType);

			ApplyPropertyConstraints(type, property, propertySchema, schema);

			schema.Properties[property.Name.ToCamelCase()] = propertySchema;
		}

		return reference;
	}

	private void ApplyPropertyConstraints(Type contract, PropertyInfo property, OpenApiSchema propertySchema, OpenApiSchema owner)
	{
		/*
		 * OpenAPI 3.0 treats $ref as an exclusive keyword, so constraints only apply to
		 * schemas built inline (primitives, enums, arrays) rather than component references.
		 */
		if (propertySchema.Reference is null)
		{
			propertySchema.Nullable = property.IsNullable();
 
			if (Describe(contract, property) is string description)
				propertySchema.Description = description;

			if (implementations.FindAttribute<MaxLengthAttribute>(contract, property) is MaxLengthAttribute maxLength && maxLength.Length > 0)
				propertySchema.MaxLength = maxLength.Length;

			if (implementations.FindAttribute<StringLengthAttribute>(contract, property) is StringLengthAttribute stringLength)
				propertySchema.MaxLength = stringLength.MaximumLength;
		}

		if (IsRequired(contract, property))
			owner.Required.Add(property.Name.ToCamelCase());
	}

	private static string SchemaId(Type type)
	{
		if (!type.IsGenericType)
			return type.ToFriendlyName();

		return $"{type.Name.Split('`')[0]}Of{string.Join('_', type.GetGenericArguments().Select(SchemaId))}";
	}
}
