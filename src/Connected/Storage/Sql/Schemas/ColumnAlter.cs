using Connected.Storage.Schemas;
using System.Text;

namespace Connected.Storage.Sql.Schemas;

/// <summary>
/// Alters an existing database column to match a new definition.
/// </summary>
/// <remarks>
/// This transaction handles column modifications by comparing the existing column definition
/// with the desired column definition and executing the necessary DDL operations to align them.
/// It manages widening a column, relaxing it to NULL, default value
/// modifications, and primary key constraint alterations. The operation follows a specific
/// sequence: drop existing defaults, alter column structure, add new defaults, and manage
/// primary key constraints to ensure referential integrity is maintained throughout the process.
/// </remarks>
internal class ColumnAlter(ISchemaColumn column, ExistingSchema existing, ISchemaColumn existingColumn)
	: ColumnTransaction(column)
{
	/// <inheritdoc/>
	protected override async Task OnExecute()
	{
		/*
		 * Compare columns and exit early if no changes are detected.
		 */
		if (ColumnComparer.Default.Equals(existingColumn, Column))
			return;

		var ed = SchemaExtensions.ParseDefaultValue(existingColumn.DefaultValue);
		var nd = SchemaExtensions.ParseDefaultValue(Column.DefaultValue);
		var defaultChanged = !string.Equals(ed, nd, StringComparison.Ordinal);
		var structural = TableSynchronize.HasStructuralChange(Column, existingColumn);

		/*
		 * Drop the existing default constraint if it differs from the new default, or if the column's structure
		 * changes: SQL Server refuses ALTER COLUMN on a column bound to a default except for some length, precision
		 * and scale changes, so the default is taken off and put back around the ALTER.
		 */
		var dropDefault = !string.IsNullOrWhiteSpace(existingColumn.DefaultValue) && (defaultChanged || structural);

		/*
		 * The statements go to the server as one batch in one transaction that rolls back on any error: if the ALTER COLUMN
		 * fails (statistics, an index or a schema-bound view on the column), the dropped default comes back instead
		 * of being lost.
		 */
		var batch = new StringBuilder();

		if (dropDefault && new DefaultDrop(Column).CommandTextFor(Context) is string drop)
			batch.AppendLine(drop);

		/*
		 * ALTER COLUMN if the stored definition has changed: data type, nullability, length, version tracking,
		 * precision, scale or fractional seconds. TableSynchronize sends only changes that keep every stored value
		 * here (a column relaxed to NULL or widened); the others go to a recreate.
		 */
		if (structural)
			batch.AppendLine(CommandText);

		/*
		 * Add the default constraint if it was dropped or has changed, and the column declares one.
		 */
		if ((dropDefault || defaultChanged) && nd is not null)
			batch.AppendLine(new DefaultAdd(Column, Context.Schema.Name).CommandTextFor(Context));

		if (batch.Length > 0)
			await Context.Execute(TransactionFor(batch.ToString()));

		/*
		 * Handle primary key constraint changes by adding or removing as needed.
		 */
		if (!existingColumn.IsPrimaryKey && Column.IsPrimaryKey)
			await new PrimaryKeyAdd(Column).Execute(Context);
		else if (existingColumn.IsPrimaryKey && !Column.IsPrimaryKey)
			await new PrimaryKeyRemove(existing, existingColumn).Execute(Context);
	}

	/// <summary>
	/// Gets the DDL command text for altering the column.
	/// </summary>
	/// <value>
	/// The ALTER TABLE ALTER COLUMN statement with new column definition.
	/// </value>
	private string CommandText
	{
		get
		{
			var text = new StringBuilder();

			text.AppendLine($"ALTER TABLE {Escape(Context.Schema.Schema, Context.Schema.Name)}");
			text.AppendLine($"ALTER COLUMN {CreateColumnCommandText(Column)}");

			return text.ToString();
		}
	}

	/// <summary>
	/// Wraps statements in one transaction that rolls back as a whole when any of them fails.
	/// </summary>
	/// <param name="statements">The statements, one per line.</param>
	/// <returns>The batch.</returns>
	/// <remarks>
	/// TRY/CATCH rather than XACT_ABORT, which would stay set for the rest of the session. Inside a transaction the
	/// storage already holds, BEGIN and COMMIT only nest, and the rollback ends that transaction too, which the
	/// rethrown error would end anyway.
	/// </remarks>
	internal static string TransactionFor(string statements)
	{
		var text = new StringBuilder();

		text.AppendLine("BEGIN TRY");
		text.AppendLine("BEGIN TRANSACTION;");
		text.Append(statements);
		text.AppendLine("COMMIT TRANSACTION;");
		text.AppendLine("END TRY");
		text.AppendLine("BEGIN CATCH");
		text.AppendLine("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;");
		text.AppendLine("THROW;");
		text.AppendLine("END CATCH");

		return text.ToString();
	}
}
