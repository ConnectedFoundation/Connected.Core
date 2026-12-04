namespace Connected.Storage.Sql.Schemas;

/// <summary>
/// Base class for schema synchronization transactions that perform database modifications.
/// </summary>
/// <remarks>
/// This abstract class provides the foundation for all schema modification operations such as
/// creating, altering, or dropping database objects. It extends <see cref="SynchronizationCommand"/>
/// and manages the execution context containing connection information, schema metadata, and
/// constraint registries. The Execute method initializes the context and delegates to the
/// derived class's OnExecute implementation to perform the actual schema operation. This pattern
/// ensures consistent context management and error handling across all schema modification
/// transactions.
/// </remarks>
internal abstract class SynchronizationTransaction
	: SynchronizationCommand
{
	/// <summary>
	/// Gets the execution context for the schema operation.
	/// </summary>
	/// <value>
	/// The <see cref="SchemaExecutionContext"/> providing access to connection resources and metadata.
	/// </value>
	protected SchemaExecutionContext Context { get; private set; } = default!;

	/// <summary>
	/// Executes the synchronization transaction with the specified context.
	/// </summary>
	/// <param name="context">The execution context containing connection and schema information.</param>
	/// <returns>A task representing the asynchronous execution operation.</returns>
	/// <remarks>
	/// This method initializes the execution context and invokes the derived class's OnExecute
	/// implementation to perform the actual schema modification operation.
	/// </remarks>
	public async Task Execute(SchemaExecutionContext context)
	{
		Context = context;

		await OnExecute();
	}

	/// <summary>
	/// Sets the execution context without executing, so a transaction can build its command text for another
	/// transaction to run as part of a batch.
	/// </summary>
	/// <param name="context">The execution context containing connection and schema information.</param>
	protected void Bind(SchemaExecutionContext context)
	{
		Context = context;
	}

	/// <summary>
	/// Performs the actual schema synchronization operation.
	/// </summary>
	/// <returns>A task representing the asynchronous operation.</returns>
	/// <remarks>
	/// Derived classes override this method to implement specific schema modification logic
	/// such as creating tables, adding columns, or modifying constraints.
	/// </remarks>
	protected virtual async Task OnExecute()
	{
		await Task.CompletedTask;
	}
}
