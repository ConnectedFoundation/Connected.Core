using Connected.Services;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace Connected.Reflection.Merging;

internal abstract class Merger
{
	protected static bool IsArray(PropertyInfo property)
	{
		var fullName = typeof(IEnumerable).FullName;

		if (fullName is null)
			return false;

		return property.PropertyType.IsArray || property.PropertyType.GetInterface(fullName) is not null;
	}

	protected static List<object> GetElements(object collection)
	{
		IEnumerator? en = null;

		if (collection is Array array)
			en = array.GetEnumerator();
		else if (collection is IEnumerable enm)
			en = enm.GetEnumerator();

		var result = new List<object>();

		if (en is null)
			return result;

		while (en.MoveNext())
			result.Add(en.Current);

		return result;
	}

	/// <summary>
	/// Creates an object of the given type, or of the type registered for it when it is an interface.
	/// </summary>
	protected static object CreateInstance(Type propertyType)
	{
		if (propertyType.IsInterface)
			return Dto.Factory.Create(propertyType) ?? throw new NullReferenceException(SR.ErrInterfaceNoImplementation);

		return Activator.CreateInstance(propertyType) ?? throw new NullReferenceException(SR.ErrCannotCreateInstance);
	}
}
