using Connected.Collections.Queues;
using Connected.Entities;

namespace Connected.Caching.Tests;

/// <summary>
/// Holds that a queue host can reserve a message after its optimistic dequeue update lost to a concurrent change (RA-1249).
/// The cache hands the message back typed as <see cref="IQueueMessage"/>; copying it by that interface type threw
/// <see cref="MissingMethodException"/> in every polling cycle, so the huddle expiry sweep of the Intelligence Server never ran.
/// </summary>
[TestClass]
public sealed class QueueHostReserveTests
{
	[TestMethod]
	public void AMessageReadAsTheInterfaceIsReservedAsItsOwnType()
	{
		var receipt = Guid.NewGuid();

		IQueueMessage cached = new TestQueueMessage
		{
			Id = 42,
			DequeueCount = 2,
			MaxDequeueCount = 10,
			PopInterval = 60,
			PopReceipt = receipt,
			Group = "huddle"
		};

		var before = DateTimeOffset.UtcNow;
		var reserved = QueueHost<TestQueueMessage, IQueueMessageCache>.Reserve(cached);

		Assert.IsNotNull(reserved);
		Assert.IsInstanceOfType<TestQueueMessage>(reserved);
		Assert.AreEqual(42, reserved.Id);
		Assert.AreEqual("huddle", reserved.Group, "The copy keeps the message's own values.");
		Assert.AreEqual(3, reserved.DequeueCount, "Reserving counts one more dequeue.");
		Assert.AreNotEqual(receipt, reserved.PopReceipt, "Reserving issues a new pop receipt.");
		Assert.IsTrue(reserved.NextVisible >= before.AddSeconds(60), "The message is hidden for its pop interval.");
		Assert.AreEqual(State.Update, reserved.State);
		Assert.AreEqual(2, cached.DequeueCount, "The cached message itself is not changed.");
	}

	private sealed record TestQueueMessage
		: QueueMessage
	{
	}
}
