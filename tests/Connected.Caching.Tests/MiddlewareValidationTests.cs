using Connected.Annotations;
using System.Reflection;

namespace Connected.Caching.Tests;

/// <summary>
/// Which middlewares a call takes, and that asking does not read a type's attributes again on every call.
/// </summary>
[TestClass]
public class MiddlewareValidationTests
{
	[TestMethod]
	public void ATypesAttributesAreReadOnce()
	{
		// The test host reads every type's attributes while it looks for tests; count from here.
		CountingAttribute.Read = 0;

		var context = new Context(typeof(Sender), "Insert");

		for (var i = 0; i < 3; i++)
			Assert.IsTrue(Validate(context, typeof(Counted)));

		Assert.AreEqual(1, CountingAttribute.Read);
	}

	[TestMethod]
	public void AMiddlewareBoundToAMethodIsTakenForThatSenderAndMethodOnly()
	{
		for (var i = 0; i < 2; i++)
		{
			Assert.IsTrue(Validate(new Context(typeof(Sender), "Insert"), typeof(Bound)));
			Assert.IsTrue(Validate(new Context(new Sender(), "Insert"), typeof(Bound)));
			Assert.IsFalse(Validate(new Context(typeof(Sender), "Delete"), typeof(Bound)));
			Assert.IsFalse(Validate(new Context(typeof(string), "Insert"), typeof(Bound)));
			Assert.IsTrue(Validate(new Context(typeof(string), "Insert"), typeof(Unbound)));
			Assert.IsTrue(Validate(null, typeof(Bound)));
		}
	}

	private static bool Validate(ICallerContext? context, Type type)
	{
		var service = Type.GetType("Connected.Services.MiddlewareService, Connected", true)!;

		return (bool)service.GetMethod("Validate", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [context, type])!;
	}

	private sealed record Context(object? Sender, string? Method) : ICallerContext;

	private sealed class Sender : IValidationSender;

	[AttributeUsage(AttributeTargets.Class)]
	private sealed class CountingAttribute : Attribute
	{
		public static int Read;

		public CountingAttribute() => Read++;
	}

	[Counting]
	private sealed class Counted;

	[Middleware<IValidationSender>("Insert")]
	private sealed class Bound;

	private sealed class Unbound;
}

/// <summary>The component a test middleware binds to.</summary>
internal interface IValidationSender;
