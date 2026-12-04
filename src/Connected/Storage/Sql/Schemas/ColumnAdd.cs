using Connected.Storage.Schemas;
using System.Text;

namespace Connected.Storage.Sql.Schemas;

/// <summary>
/// Adds a new column to an existing database table.
/// </summary>
/// <remarks>
/// This transaction generates and executes the ALTER TABLE ADD statement for adding a new column to a table,
/// with its default constraint in the same statement. SQL Server adds a nullable column as a metadata-only
/// change, without touching the rows; a NOT NULL column can only be added to a table with rows when it carries a
/// default, which fills the existing rows, so the default has to be part of the ADD rather than added after it. A
/// nullable column with a default is added WITH VALUES, so its existing rows get the default too.
/// After adding the column it creates the primary key constraint if the column is the primary key.
/// </remarks>
internal class ColumnAdd(ISchemaColumn column)
	: ColumnTransaction(column)
{
	/// <inheritdoc/>
	protected override async Task OnExecute()
	{
		/*
		 * Name the default constraint the same way DefaultAdd does, so a later DefaultDrop finds it.
		 */
		var defaultName = string.IsNullOrWhiteSpace(Column.DefaultValue)
			? null
			: Context.GenerateConstraintName(Context.Schema.Schema, Context.Schema.Name, ConstraintNameType.Default);

		await Context.Execute(CommandTextFor(Context.Schema.Schema, Context.Schema.Name, Column, defaultName));

		/*
		 * If the column is designated as a primary key, create the primary key constraint.
		 */
		if (Column.IsPrimaryKey)
			await new PrimaryKeyAdd(Column).Execute(Context);
	}

	/// <summary>
	/// Builds the ALTER TABLE ADD statement for a column.
	/// </summary>
	/// <param name="schema">The table's schema.</param>
	/// <param name="table">The table's name.</param>
	/// <param name="column">The column to add.</param>
	/// <param name="defaultName">The name of the column's default constraint, or <c>null</c> when it has no default.</param>
	/// <returns>The statement, with the default constraint inline when the column has one, so existing rows get the default.</returns>
	internal static string CommandTextFor(string schema, string table, ISchemaColumn column, string? defaultName)
	{
		var text = new StringBuilder();

		text.AppendLine($"ALTER TABLE {Escape(schema, table)}");
		text.Append($"ADD {CreateColumnCommandText(column)}");

		if (defaultName is not null)
		{
			text.Append($"CONSTRAINT {Escape(defaultName)} DEFAULT {SchemaExtensions.ParseDefaultValue(column.DefaultValue)}");

			/*
			 * Without WITH VALUES SQL Server leaves the existing rows of a nullable column NULL; the rows get the
			 * default, as they did when such a change recreated the table. A NOT NULL column is filled either way.
			 */
			if (column.IsNullable)
				text.Append(" WITH VALUES");
		}

		text.AppendLine();

		return text.ToString();
	}
}
