using Connected.Annotations.Entities;
using Connected.Storage.Schemas;
using Microsoft.Extensions.Logging;
using System.Data;

namespace Connected.Storage.Sql.Schemas;

/// <summary>
/// Synchronizes a database table with its target schema definition.
/// </summary>
/// <remarks>
/// This transaction serves as the main entry point for table schema synchronization operations.
/// It checks whether the table exists and creates it if not. Otherwise it loads the existing schema and changes
/// the table in place with ALTER TABLE wherever it can: adding or dropping a column that is not an identity,
/// relaxing a column to NULL, widening a column, and adding or dropping indexes. The table is recreated (a new
/// table, a copy of every row, a drop and a rename) only for a change that cannot be made in place, such as an
/// identity change or a narrowed or retyped column, and the reason is logged. A recreate's cost grows with the
/// table's data, so a populated table is never recreated for a change ALTER TABLE can make.
/// </remarks>
internal class TableSynchronize(ILogger logger)
	: TableTransaction
{
	private ExistingSchema? _existingSchema = null;

	/// <summary>
	/// Gets or sets a value indicating whether the table exists in the database.
	/// </summary>
	private bool TableExists { get; set; }

	/// <inheritdoc/>
	protected override async Task OnExecute()
	{
		/*
		 * Check if the table already exists in the database.
		 */
		TableExists = await new TableExists().Execute(Context);

		/*
		 * If table doesn't exist, create it with the target schema.
		 */
		if (!TableExists)
		{
			logger.LogDebug("Creating table '{Schema}.{Name}' as it does not exist.", Context.Schema.Schema, Context.Schema.Name);

			await new TableCreate(false).Execute(Context);
			return;
		}

		/*
		 * Load the existing schema metadata from the database.
		 */
		_existingSchema = new ExistingSchema
		{
			Name = Context.Schema.Name,
			Schema = Context.Schema.Schema,
			Type = Context.Schema.Type
		};

		await _existingSchema.Load(Context);

		Context.ExistingSchema = _existingSchema;

		/*
		 * Choose the appropriate synchronization strategy based on the type of changes required.
		 * A table is recreated only when a change cannot be made in place; the reason is logged
		 * because a recreate copies every row and its cost grows with the table's data.
		 */
		if (ResolveRecreateReason(Context.Schema, _existingSchema) is string reason)
		{
			logger.LogInformation("Recreating table '{Schema}.{Name}' because {Reason}.", Context.Schema.Schema, Context.Schema.Name, reason);

			await new TableRecreate(_existingSchema).Execute(Context);
		}
		else if (!Matches(Context.Schema, _existingSchema))
		{
			logger.LogDebug("Altering table '{Schema}.{Name}' in place.", Context.Schema.Schema, Context.Schema.Name);

			await new TableAlter(logger, _existingSchema).Execute(Context);
		}
		else
			logger.LogDebug("No changes detected for table '{Schema}.{Name}'. No synchronization actions required.", Context.Schema.Schema, Context.Schema.Name);
	}

	/// <summary>
	/// Determines whether the existing table already matches the target schema.
	/// </summary>
	/// <param name="target">The schema the entity declares.</param>
	/// <param name="existing">The schema read back from the database.</param>
	/// <returns><c>true</c> if every target column has an equal existing column of the same name and no other columns exist.</returns>
	/// <remarks>
	/// Columns are paired by name, not by position: a column added in place goes to the end of the table, whatever
	/// its position in the entity, so a positional comparison would take the table as changed at every start.
	/// </remarks>
	internal static bool Matches(ISchema target, ISchema existing)
	{
		if (target.Columns.Count != existing.Columns.Count)
			return false;

		foreach (var column in target.Columns)
		{
			if (FindColumn(existing, column.Name) is not ISchemaColumn current)
				return false;

			if (column is not IEquatable<ISchemaColumn> equatable || !equatable.Equals(current))
				return false;
		}

		return true;
	}

	/// <summary>
	/// Determines whether the table must be recreated to reach the target schema, and why.
	/// </summary>
	/// <param name="target">The schema the entity declares.</param>
	/// <param name="existing">The schema read back from the database.</param>
	/// <returns>
	/// <c>null</c> when every change can be made in place with ALTER TABLE; otherwise the reason the table has to be
	/// recreated, naming the column and the change.
	/// </returns>
	/// <remarks>
	/// Made in place: adding a column that is not an identity, dropping a column that is not an identity, relaxing a
	/// column from NOT NULL to NULL, and widening a column without changing its type (see <see cref="CanAlterInPlace"/>).
	/// Everything else needs a recreate: adding, removing or changing an identity, changing a column's type or kind,
	/// narrowing it, making it NOT NULL, or changing a primary key or version column.
	/// </remarks>
	internal static string? ResolveRecreateReason(ISchema target, ISchema existing)
	{
		foreach (var column in target.Columns)
		{
			/*
			 * A new column is added in place unless it is an identity, whose values the existing rows would have
			 * to be given.
			 */
			if (FindColumn(existing, column.Name) is not ISchemaColumn current)
			{
				if (column.IsIdentity)
					return $"identity column '{column.Name}' is new";

				continue;
			}

			if (current.IsIdentity != column.IsIdentity)
				return $"column '{column.Name}' {(column.IsIdentity ? "becomes" : "is no longer")} an identity";

			if (!HasStructuralChange(column, current))
				continue;

			if (!CanAlterInPlace(column, current))
				return $"column '{column.Name}' changes from {Describe(current)} to {Describe(column)}, which cannot be altered in place";
		}

		/*
		 * A dropped column is removed in place unless it is an identity.
		 */
		foreach (var current in existing.Columns)
		{
			if (current.IsIdentity && FindColumn(target, current.Name) is null)
				return $"identity column '{current.Name}' is removed";
		}

		return null;
	}

	/// <summary>
	/// Determines whether a column's stored definition differs between the existing and the target schema.
	/// </summary>
	/// <param name="column">The target column.</param>
	/// <param name="existing">The existing column of the same name.</param>
	/// <returns><c>true</c> if type, kind, length, nullability, version, precision or scale differ.</returns>
	internal static bool HasStructuralChange(ISchemaColumn column, ISchemaColumn existing)
	{
		return column.DataType != existing.DataType
			|| column.MaxLength != existing.MaxLength
			|| column.IsNullable != existing.IsNullable
			|| column.IsVersion != existing.IsVersion
			|| column.Precision != existing.Precision
			|| column.Scale != existing.Scale
			|| column.DateKind != existing.DateKind
			|| column.BinaryKind != existing.BinaryKind
			|| column.DatePrecision != existing.DatePrecision;
	}

	/// <summary>
	/// Determines whether a changed column can be brought to its target definition with ALTER COLUMN.
	/// </summary>
	/// <param name="column">The target column.</param>
	/// <param name="existing">The existing column of the same name.</param>
	/// <returns><c>true</c> if the change only widens the column or relaxes it to NULL, so no stored value can be lost.</returns>
	/// <remarks>
	/// <para>The type and its kind stay the same, and the column is no identity, primary key or version column.</para>
	/// <para>Allowed: NOT NULL to NULL; a longer variable-length string or binary, or MAX; a decimal that keeps at least
	/// as many digits before and after the point; a time with more fractional digits.</para>
	/// <para>SQL Server refuses ALTER COLUMN on an indexed column except to lengthen a variable-length column to a
	/// size other than MAX, so an indexed column is only widened that way and keeps its nullability.</para>
	/// </remarks>
	internal static bool CanAlterInPlace(ISchemaColumn column, ISchemaColumn existing)
	{
		if (column.IsIdentity || existing.IsIdentity || column.IsPrimaryKey || existing.IsPrimaryKey || column.IsVersion || existing.IsVersion)
			return false;

		if (column.DataType != existing.DataType || column.DateKind != existing.DateKind || column.BinaryKind != existing.BinaryKind)
			return false;

		/*
		 * NULL to NOT NULL fails on any row that holds a null, so it is never made in place.
		 */
		if (!column.IsNullable && existing.IsNullable)
			return false;

		if (column.MaxLength != existing.MaxLength && !IsWider(column, existing))
			return false;

		/*
		 * Decimals keep their digits before and after the point; temporal types keep their fractional digits.
		 */
		if (column.Precision != existing.Precision || column.Scale != existing.Scale)
		{
			/*
			 * Only decimal: a VarNumeric column is written as numeric(n) with no scale (ResolveColumnLength), so an
			 * ALTER COLUMN to its declared precision and scale would round or fail.
			 */
			if (column.DataType != DbType.Decimal)
				return false;

			if (column.Scale < existing.Scale || column.Precision - column.Scale < existing.Precision - existing.Scale)
				return false;
		}

		if (column.DatePrecision < existing.DatePrecision)
			return false;

		/*
		 * An indexed column may only be lengthened, not to MAX, and keeps its nullability.
		 */
		if (existing.IsIndex)
		{
			if (column.IsNullable != existing.IsNullable || column.MaxLength == -1)
				return false;

			if (column.Precision != existing.Precision || column.Scale != existing.Scale || column.DatePrecision != existing.DatePrecision)
				return false;
		}

		return true;
	}

	/// <summary>
	/// Determines whether the target column is a longer variable-length string or binary than the existing one.
	/// </summary>
	private static bool IsWider(ISchemaColumn column, ISchemaColumn existing)
	{
		var variable = column.DataType is DbType.String or DbType.AnsiString
			|| (column.DataType == DbType.Binary && column.BinaryKind == BinaryKind.VarBinary);

		if (!variable || existing.MaxLength == -1)
			return false;

		return column.MaxLength == -1 || column.MaxLength > existing.MaxLength;
	}

	/// <summary>
	/// Describes a column's stored definition for a log line.
	/// </summary>
	private static string Describe(ISchemaColumn column)
	{
		var length = column.MaxLength == -1 ? "(max)" : column.MaxLength > 0 ? $"({column.MaxLength})" : string.Empty;
		var precision = column.DataType is DbType.Decimal or DbType.VarNumeric ? $"({column.Precision},{column.Scale})" : string.Empty;

		return $"{column.DataType}{length}{precision} {(column.IsNullable ? "NULL" : "NOT NULL")}";
	}

	/// <summary>
	/// Finds a column of the schema by name, ignoring case.
	/// </summary>
	private static ISchemaColumn? FindColumn(ISchema schema, string name)
	{
		return schema.Columns.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
	}
}
