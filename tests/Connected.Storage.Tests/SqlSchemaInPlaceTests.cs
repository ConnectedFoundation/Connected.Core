using Connected.Storage.Schemas;
using Connected.Storage.Sql.Schemas;
using System.Data;

namespace Connected.Storage.Tests;

/// <summary>
/// Pins which schema changes the SQL Server synchronization makes in place with ALTER TABLE and which recreate the
/// table, so a populated table is never copied row by row for a change ALTER TABLE can make.
/// </summary>
[TestClass]
public sealed class SqlSchemaInPlaceTests
{
	[TestMethod]
	public void ANewNullableColumnIsAddedInPlace()
	{
		var existing = Table(Id(), Text("Code", 50));
		var wanted = Table(Id(), Text("Code", 50), Column("Score", DbType.Double, nullable: true));

		Assert.IsNull(TableSynchronize.ResolveRecreateReason(wanted, existing));
		Assert.IsFalse(TableSynchronize.Matches(wanted, existing));
	}

	[TestMethod]
	public void ANewNotNullColumnWithADefaultIsAddedInPlace()
	{
		var existing = Table(Id());
		var column = Column("Status", DbType.Int32, nullable: false);

		column.DefaultValue = "0";

		Assert.IsNull(TableSynchronize.ResolveRecreateReason(Table(Id(), column), existing));
	}

	[TestMethod]
	public void ANewIdentityColumnRecreatesTheTable()
	{
		var existing = Table(Text("Code", 50));
		var reason = TableSynchronize.ResolveRecreateReason(Table(Id(), Text("Code", 50)), existing);

		Assert.IsNotNull(reason);
		StringAssert.Contains(reason, "'Id'");
	}

	[TestMethod]
	public void RemovingAnIdentityRecreatesTheTable()
	{
		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Text("Code", 50)), Table(Id(), Text("Code", 50))));
	}

	[TestMethod]
	public void DroppingAPlainColumnIsMadeInPlace()
	{
		Assert.IsNull(TableSynchronize.ResolveRecreateReason(Table(Id()), Table(Id(), Text("Code", 50))));
	}

	[TestMethod]
	public void ColumnsArePairedByNameNotByPosition()
	{
		/*
		 * A column added in place goes to the end of the table, wherever the entity declares it.
		 */
		var wanted = Table(Id(), Column("Score", DbType.Double, nullable: true), Text("Code", 50));
		var existing = Table(Id(), Text("Code", 50), Column("Score", DbType.Double, nullable: true));

		Assert.IsTrue(TableSynchronize.Matches(wanted, existing));
	}

	[TestMethod]
	public void RelaxingAColumnToNullIsMadeInPlace()
	{
		var existing = Table(Id(), Column("Score", DbType.Double, nullable: false));

		Assert.IsNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Column("Score", DbType.Double, nullable: true)), existing));
	}

	[TestMethod]
	public void MakingAColumnNotNullRecreatesTheTable()
	{
		var existing = Table(Id(), Column("Score", DbType.Double, nullable: true));

		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Column("Score", DbType.Double, nullable: false)), existing));
	}

	[TestMethod]
	[DataRow(100)]
	[DataRow(-1)]
	public void WideningAStringIsMadeInPlace(int length)
	{
		Assert.IsNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Text("Code", length)), Table(Id(), Text("Code", 50))));
	}

	[TestMethod]
	public void NarrowingAStringRecreatesTheTable()
	{
		var reason = TableSynchronize.ResolveRecreateReason(Table(Id(), Text("Code", 20)), Table(Id(), Text("Code", 50)));

		Assert.IsNotNull(reason);
		StringAssert.Contains(reason, "'Code'");
	}

	[TestMethod]
	public void ChangingATypeRecreatesTheTable()
	{
		var existing = Table(Id(), Column("Count", DbType.Int32, nullable: false));

		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Column("Count", DbType.Int64, nullable: false)), existing));
	}

	[TestMethod]
	public void AnIndexedStringIsLengthenedInPlaceButNotToMax()
	{
		var existing = Table(Id(), Indexed(Text("Code", 50)));

		Assert.IsNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Indexed(Text("Code", 100))), existing));
		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Indexed(Text("Code", -1))), existing));
	}

	[TestMethod]
	public void AnIndexedColumnKeepsItsNullabilityInPlace()
	{
		var existing = Table(Id(), Indexed(Text("Code", 50, nullable: false)));

		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Indexed(Text("Code", 50, nullable: true))), existing));
	}

	[TestMethod]
	[DataRow(12, 2, true)]
	[DataRow(12, 4, true)]
	[DataRow(10, 3, false)]
	[DataRow(8, 2, false)]
	public void ADecimalIsWidenedInPlaceOnlyWhenItKeepsItsDigits(int precision, int scale, bool inPlace)
	{
		var existing = Table(Id(), Decimal("Price", 10, 2));
		var reason = TableSynchronize.ResolveRecreateReason(Table(Id(), Decimal("Price", precision, scale)), existing);

		Assert.AreEqual(inPlace, reason is null);
	}

	[TestMethod]
	public void ANumericPrecisionChangeRecreatesTheTable()
	{
		/*
		 * numeric is written as numeric(n) with no scale, so an ALTER COLUMN would round.
		 */
		var existing = Table(Id(), Numeric("Price", 10, 2));

		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Numeric("Price", 14, 4)), existing));
	}

	[TestMethod]
	[DataRow(7, true)]
	[DataRow(3, false)]
	public void MoreFractionalSecondsAreMadeInPlace(int precision, bool inPlace)
	{
		var existing = Table(Id(), Temporal("At", DbType.DateTime2, Annotations.Entities.DateKind.DateTime2, 5));
		var wanted = Table(Id(), Temporal("At", DbType.DateTime2, Annotations.Entities.DateKind.DateTime2, precision));

		Assert.AreEqual(inPlace, TableSynchronize.ResolveRecreateReason(wanted, existing) is null);
	}

	[TestMethod]
	public void AChangedDateKindRecreatesTheTable()
	{
		var existing = Table(Id(), Temporal("At", DbType.DateTime, Annotations.Entities.DateKind.DateTime, 0));
		var wanted = Table(Id(), Temporal("At", DbType.DateTime, Annotations.Entities.DateKind.SmallDateTime, 0));

		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(wanted, existing));
	}

	[TestMethod]
	public void BinaryIsNotWidenedInPlaceButVarbinaryIs()
	{
		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Bytes("Hash", 64, Annotations.Entities.BinaryKind.Binary)),
			Table(Id(), Bytes("Hash", 32, Annotations.Entities.BinaryKind.Binary))));
		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Bytes("Hash", 32, Annotations.Entities.BinaryKind.VarBinary)),
			Table(Id(), Bytes("Hash", 32, Annotations.Entities.BinaryKind.Binary))));
		Assert.IsNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Bytes("Hash", 64, Annotations.Entities.BinaryKind.VarBinary)),
			Table(Id(), Bytes("Hash", 32, Annotations.Entities.BinaryKind.VarBinary))));
	}

	[TestMethod]
	public void AnAnsiStringBecomingUnicodeRecreatesTheTable()
	{
		var ansi = Text("Code", 50);

		ansi.DataType = DbType.AnsiString;

		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Text("Code", 50)), Table(Id(), ansi)));
	}

	[TestMethod]
	public void AMaxStringShortenedRecreatesTheTable()
	{
		Assert.IsNotNull(TableSynchronize.ResolveRecreateReason(Table(Id(), Text("Code", 4000)), Table(Id(), Text("Code", -1))));
	}

	[TestMethod]
	public void ANullableColumnWithADefaultIsAddedWithValues()
	{
		var column = Column("Priority", DbType.Int32, nullable: true);

		column.DefaultValue = "5";

		StringAssert.Contains(ColumnAdd.CommandTextFor("dbo", "item", column, "DF_dbo_item"), "DEFAULT N'5' WITH VALUES");
	}

	[TestMethod]
	public void TheDefaultAndTheAlterRunInOneTransaction()
	{
		var text = ColumnAlter.TransactionFor("ALTER TABLE [dbo].[item] DROP CONSTRAINT DF_dbo_item;\n");

		StringAssert.StartsWith(text, "BEGIN TRY");
		StringAssert.Contains(text, "BEGIN TRANSACTION;");
		StringAssert.Contains(text, "ROLLBACK TRANSACTION;");
		StringAssert.Contains(text, "THROW;");
	}

	[TestMethod]
	public void ANullableColumnIsAddedWithAnAlterTableAdd()
	{
		var text = ColumnAdd.CommandTextFor("dbo", "item", Column("Score", DbType.Double, nullable: true), null);

		StringAssert.Contains(text, "ALTER TABLE [dbo].[item]");
		StringAssert.Contains(text, "ADD [Score] [float] NULL");
		Assert.IsFalse(text.Contains("ADD COLUMN", StringComparison.OrdinalIgnoreCase), "ADD COLUMN is not T-SQL.");
		Assert.IsFalse(text.Contains("DEFAULT", StringComparison.OrdinalIgnoreCase));
	}

	[TestMethod]
	public void ADefaultIsPartOfTheAdd()
	{
		var column = Column("Status", DbType.Int32, nullable: false);

		column.DefaultValue = "0";

		var text = ColumnAdd.CommandTextFor("dbo", "item", column, "DF_dbo_item");

		StringAssert.Contains(text, "ADD [Status] [int] NOT NULL CONSTRAINT [DF_dbo_item] DEFAULT");
	}

	private static ExistingSchema Table(params ISchemaColumn[] columns)
	{
		var result = new ExistingSchema { Schema = "dbo", Name = "item", Type = "Table" };

		result.Columns.AddRange(columns);

		return result;
	}

	private static SchemaColumn Column(string name, DbType type, bool nullable)
	{
		return new SchemaColumn(null!, typeof(string).GetProperty(nameof(string.Length))!)
		{
			Name = name,
			DataType = type,
			IsNullable = nullable
		};
	}

	private static SchemaColumn Id()
	{
		var result = Column("Id", DbType.Int64, nullable: false);

		result.IsIdentity = true;
		result.IsPrimaryKey = true;
		result.IsIndex = true;
		result.IsUnique = true;

		return result;
	}

	private static SchemaColumn Text(string name, int length, bool nullable = true)
	{
		var result = Column(name, DbType.String, nullable);

		result.MaxLength = length;

		return result;
	}

	private static SchemaColumn Decimal(string name, int precision, int scale)
	{
		var result = Column(name, DbType.Decimal, nullable: false);

		result.Precision = precision;
		result.Scale = scale;

		return result;
	}

	private static SchemaColumn Numeric(string name, int precision, int scale)
	{
		var result = Decimal(name, precision, scale);

		result.DataType = DbType.VarNumeric;

		return result;
	}

	private static SchemaColumn Temporal(string name, DbType type, Annotations.Entities.DateKind kind, int precision)
	{
		var result = Column(name, type, nullable: false);

		result.DateKind = kind;
		result.DatePrecision = precision;

		return result;
	}

	private static SchemaColumn Bytes(string name, int length, Annotations.Entities.BinaryKind kind)
	{
		var result = Column(name, DbType.Binary, nullable: true);

		result.MaxLength = length;
		result.BinaryKind = kind;

		return result;
	}

	private static SchemaColumn Indexed(SchemaColumn column)
	{
		column.IsIndex = true;

		return column;
	}
}
