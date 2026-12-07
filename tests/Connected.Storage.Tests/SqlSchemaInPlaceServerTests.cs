using Connected.Entities;
using Connected.Services;
using Connected.Storage.Schemas;
using Connected.Storage.Sql.Schemas;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using System.Collections;
using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using System.Linq.Expressions;

namespace Connected.Storage.Tests;

/// <summary>
/// Runs the SQL Server schema synchronization against the server in <c>CONNECTED_TEST_SQLSERVER</c>, to show that a
/// change ALTER TABLE can make is made in place on a populated table: the table keeps its object id, rows and
/// indexes, and nothing is copied.
/// </summary>
[TestClass]
public sealed class SqlSchemaInPlaceServerTests
{
	private const string Variable = "CONNECTED_TEST_SQLSERVER";
	private const int LargeRowCount = 1_200_000;

	[TestMethod]
	[Timeout(600_000)]
	public async Task ANullableColumnIsAddedToALargeTableWithoutACopy()
	{
		var connectionString = TestConfiguration.From(Variable);
		var name = $"sync_{Guid.NewGuid():N}";

		try
		{
			var before = Table(name, Id(), Indexed(Text("Code", 50, nullable: false)));

			await Synchronize(connectionString, before);
			await Execute(connectionString, $"""
				INSERT INTO [dbo].[{name}] ([Code])
				SELECT TOP ({LargeRowCount}) CONVERT(nvarchar(50), ROW_NUMBER() OVER (ORDER BY (SELECT NULL)))
				FROM sys.all_columns a CROSS JOIN sys.all_columns b
				""");

			var objectId = await ObjectId(connectionString, name);
			var indexes = await Scalar(connectionString, $"SELECT COUNT(*) FROM sys.indexes WHERE object_id = {objectId} AND index_id > 0");

			Assert.AreEqual(LargeRowCount, await Scalar(connectionString, $"SELECT COUNT_BIG(*) FROM [dbo].[{name}]"));

			var after = Table(name, Id(), Column("Score", DbType.Double, nullable: true), Indexed(Text("Code", 50, nullable: false)));
			var logger = new RecordingLogger();
			var watch = Stopwatch.StartNew();

			await Synchronize(connectionString, after, logger);

			watch.Stop();

			Console.WriteLine($"Synchronized a new nullable column on {LargeRowCount} rows in {watch.Elapsed}.");

			/*
			 * A recreate makes a new table and renames it, so the object id would change.
			 */
			Assert.AreEqual(objectId, await ObjectId(connectionString, name), "The table was recreated.");
			Assert.IsFalse(logger.Lines.Any(f => f.StartsWith("Recreating", StringComparison.Ordinal)), string.Join(Environment.NewLine, logger.Lines));
			Assert.AreEqual(LargeRowCount, await Scalar(connectionString, $"SELECT COUNT_BIG(*) FROM [dbo].[{name}]"));
			Assert.AreEqual(indexes, await Scalar(connectionString, $"SELECT COUNT(*) FROM sys.indexes WHERE object_id = {objectId} AND index_id > 0"));
			Assert.AreEqual(1, await Scalar(connectionString,
				$"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = '{name}' AND COLUMN_NAME = 'Score' AND DATA_TYPE = 'float' AND IS_NULLABLE = 'YES'"));
			Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(30), $"Adding a nullable column took {watch.Elapsed}.");

			/*
			 * The column went to the end of the table; the next start must still find nothing to change.
			 */
			var again = new RecordingLogger();

			await Synchronize(connectionString, after, again);

			Assert.IsTrue(again.Lines.Any(f => f.StartsWith("No changes detected", StringComparison.Ordinal)), string.Join(Environment.NewLine, again.Lines));
		}
		finally
		{
			await Execute(connectionString, $"DROP TABLE IF EXISTS [dbo].[{name}]");
		}
	}

	[TestMethod]
	public async Task ANotNullColumnWithADefaultIsAddedInPlaceAndFillsTheRows()
	{
		var connectionString = TestConfiguration.From(Variable);
		var name = $"sync_{Guid.NewGuid():N}";

		try
		{
			await Synchronize(connectionString, Table(name, Id(), Text("Code", 50, nullable: true)));
			await Execute(connectionString, $"INSERT INTO [dbo].[{name}] ([Code]) VALUES ('a'), ('b'), (NULL)");

			var objectId = await ObjectId(connectionString, name);
			var status = Column("Status", DbType.Int32, nullable: false);

			status.DefaultValue = "7";

			var logger = new RecordingLogger();

			await Synchronize(connectionString, Table(name, Id(), Text("Code", 50, nullable: true), status), logger);

			Assert.AreEqual(objectId, await ObjectId(connectionString, name), string.Join(Environment.NewLine, logger.Lines));
			Assert.AreEqual(3, await Scalar(connectionString, $"SELECT COUNT(*) FROM [dbo].[{name}] WHERE [Status] = 7"));

			var again = new RecordingLogger();

			await Synchronize(connectionString, Table(name, Id(), Text("Code", 50, nullable: true), status), again);

			Assert.IsTrue(again.Lines.Any(f => f.StartsWith("No changes detected", StringComparison.Ordinal)), string.Join(Environment.NewLine, again.Lines));
		}
		finally
		{
			await Execute(connectionString, $"DROP TABLE IF EXISTS [dbo].[{name}]");
		}
	}

	[TestMethod]
	public async Task AWidenedOrRelaxedColumnIsAlteredInPlaceAndKeepsItsDefault()
	{
		var connectionString = TestConfiguration.From(Variable);
		var name = $"sync_{Guid.NewGuid():N}";

		try
		{
			var code = Text("Code", 50, nullable: false);

			code.DefaultValue = "x";

			await Synchronize(connectionString, Table(name, Id(), code, Indexed(Text("Tag", 20, nullable: true)), Decimal("Price", 10, 2)));
			await Execute(connectionString, $"INSERT INTO [dbo].[{name}] ([Code], [Tag], [Price]) VALUES ('abc', 't', 12345678.91)");

			var objectId = await ObjectId(connectionString, name);
			var wider = Text("Code", -1, nullable: true);

			wider.DefaultValue = "x";

			var after = Table(name, Id(), wider, Indexed(Text("Tag", 40, nullable: true)), Decimal("Price", 14, 4));
			var logger = new RecordingLogger();

			await Synchronize(connectionString, after, logger);

			Assert.AreEqual(objectId, await ObjectId(connectionString, name), string.Join(Environment.NewLine, logger.Lines));
			Assert.AreEqual(1, await Scalar(connectionString, $"SELECT COUNT(*) FROM [dbo].[{name}] WHERE [Code] = 'abc' AND [Tag] = 't' AND [Price] = 12345678.91"));
			Assert.AreEqual(1, await Scalar(connectionString,
				$"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{name}' AND COLUMN_NAME = 'Code' AND CHARACTER_MAXIMUM_LENGTH = -1 AND IS_NULLABLE = 'YES' AND COLUMN_DEFAULT IS NOT NULL"));
			Assert.AreEqual(1, await Scalar(connectionString,
				$"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{name}' AND COLUMN_NAME = 'Tag' AND CHARACTER_MAXIMUM_LENGTH = 40"));
			Assert.AreEqual(1, await Scalar(connectionString,
				$"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{name}' AND COLUMN_NAME = 'Price' AND NUMERIC_PRECISION = 14 AND NUMERIC_SCALE = 4"));

			var again = new RecordingLogger();

			await Synchronize(connectionString, after, again);

			Assert.IsTrue(again.Lines.Any(f => f.StartsWith("No changes detected", StringComparison.Ordinal)), string.Join(Environment.NewLine, again.Lines));
		}
		finally
		{
			await Execute(connectionString, $"DROP TABLE IF EXISTS [dbo].[{name}]");
		}
	}

	[TestMethod]
	public async Task ANullableColumnWithADefaultGivesTheExistingRowsTheDefault()
	{
		var connectionString = TestConfiguration.From(Variable);
		var name = $"sync_{Guid.NewGuid():N}";

		try
		{
			await Synchronize(connectionString, Table(name, Id(), Text("Code", 50, nullable: true)));
			await Execute(connectionString, $"INSERT INTO [dbo].[{name}] ([Code]) VALUES ('a'), ('b')");

			var objectId = await ObjectId(connectionString, name);
			var priority = Column("Priority", DbType.Int32, nullable: true);

			priority.DefaultValue = "5";

			await Synchronize(connectionString, Table(name, Id(), Text("Code", 50, nullable: true), priority));

			Assert.AreEqual(objectId, await ObjectId(connectionString, name));
			Assert.AreEqual(2, await Scalar(connectionString, $"SELECT COUNT(*) FROM [dbo].[{name}] WHERE [Priority] = 5"));
		}
		finally
		{
			await Execute(connectionString, $"DROP TABLE IF EXISTS [dbo].[{name}]");
		}
	}

	[TestMethod]
	public async Task ANotNullColumnWithoutADefaultIsRefusedOnATableWithRowsAndTheRowsStay()
	{
		var connectionString = TestConfiguration.From(Variable);
		var name = $"sync_{Guid.NewGuid():N}";

		try
		{
			await Synchronize(connectionString, Table(name, Id(), Indexed(Text("Code", 50, nullable: true))));
			await Execute(connectionString, $"INSERT INTO [dbo].[{name}] ([Code]) VALUES ('a'), ('b')");

			var objectId = await ObjectId(connectionString, name);
			var indexes = await Scalar(connectionString, $"SELECT COUNT(*) FROM sys.indexes WHERE object_id = {objectId} AND index_id > 0");

			await Assert.ThrowsExceptionAsync<SqlException>(() =>
				Synchronize(connectionString, Table(name, Id(), Indexed(Text("Code", 50, nullable: true)), Column("Count", DbType.Int32, nullable: false))));

			Assert.AreEqual(objectId, await ObjectId(connectionString, name));
			Assert.AreEqual(2, await Scalar(connectionString, $"SELECT COUNT(*) FROM [dbo].[{name}]"));
			Assert.AreEqual(indexes, await Scalar(connectionString, $"SELECT COUNT(*) FROM sys.indexes WHERE object_id = {objectId} AND index_id > 0"));
		}
		finally
		{
			await Execute(connectionString, $"DROP TABLE IF EXISTS [dbo].[{name}]");
		}
	}

	[TestMethod]
	public async Task AFailedAlterColumnKeepsTheColumnsDefault()
	{
		var connectionString = TestConfiguration.From(Variable);
		var name = $"sync_{Guid.NewGuid():N}";
		var view = $"v_{name}";

		try
		{
			var code = Text("Code", 50, nullable: true);

			code.DefaultValue = "x";

			await Synchronize(connectionString, Table(name, Id(), code));

			/*
			 * A schema-bound view on the column makes SQL Server refuse the ALTER COLUMN after the default was dropped.
			 */
			await Execute(connectionString, $"CREATE VIEW [dbo].[{view}] WITH SCHEMABINDING AS SELECT [Code] FROM [dbo].[{name}]");

			var wider = Text("Code", 100, nullable: true);

			wider.DefaultValue = "x";

			await Assert.ThrowsExceptionAsync<SqlException>(() => Synchronize(connectionString, Table(name, Id(), wider)));

			Assert.AreEqual(1, await Scalar(connectionString,
				$"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '{name}' AND COLUMN_NAME = 'Code' AND CHARACTER_MAXIMUM_LENGTH = 50 AND COLUMN_DEFAULT IS NOT NULL"));
		}
		finally
		{
			await Execute(connectionString, $"DROP VIEW IF EXISTS [dbo].[{view}]");
			await Execute(connectionString, $"DROP TABLE IF EXISTS [dbo].[{name}]");
		}
	}

	[TestMethod]
	public async Task ANarrowedColumnRecreatesTheTableAndSaysWhy()
	{
		var connectionString = TestConfiguration.From(Variable);
		var name = $"sync_{Guid.NewGuid():N}";

		try
		{
			await Synchronize(connectionString, Table(name, Id(), Text("Code", 50, nullable: true)));
			await Execute(connectionString, $"INSERT INTO [dbo].[{name}] ([Code]) VALUES ('abc')");

			var objectId = await ObjectId(connectionString, name);
			var logger = new RecordingLogger();

			await Synchronize(connectionString, Table(name, Id(), Text("Code", 20, nullable: true)), logger);

			Assert.AreNotEqual(objectId, await ObjectId(connectionString, name));
			Assert.IsTrue(logger.Lines.Any(f => f.StartsWith("Recreating", StringComparison.Ordinal) && f.Contains("'Code'", StringComparison.Ordinal)),
				string.Join(Environment.NewLine, logger.Lines));
			Assert.AreEqual(1, await Scalar(connectionString, $"SELECT COUNT(*) FROM [dbo].[{name}] WHERE [Code] = 'abc'"));
		}
		finally
		{
			await Execute(connectionString, $"DROP TABLE IF EXISTS [dbo].[{name}]");
		}
	}

	/// <summary>Runs the synchronization the schema middleware runs for one table.</summary>
	private static async Task Synchronize(string connectionString, ISchema schema, ILogger? logger = null)
	{
		/*
		 * One connection for the whole synchronization, as the storage gives it: IDENTITY_INSERT, which a recreate
		 * sets before it copies the rows, holds only for the session that set it.
		 */
		await using var connection = new SqlConnection(connectionString);
		await connection.OpenAsync();

		var context = new SchemaExecutionContext(new DirectStorageProvider(connection), schema, connectionString);

		await new TableSynchronize(logger ?? new RecordingLogger()).Execute(context);
	}

	private static async Task<long> ObjectId(string connectionString, string name)
	{
		return await Scalar(connectionString, $"SELECT OBJECT_ID('[dbo].[{name}]')");
	}

	private static async Task<long> Scalar(string connectionString, string text)
	{
		await using var connection = new SqlConnection(connectionString);
		await connection.OpenAsync();
		await using var command = new SqlCommand(text, connection);

		return Convert.ToInt64(await command.ExecuteScalarAsync());
	}

	private static async Task Execute(string connectionString, string text)
	{
		await using var connection = new SqlConnection(connectionString);
		await connection.OpenAsync();
		await using var command = new SqlCommand(text, connection) { CommandTimeout = 0 };

		await command.ExecuteNonQueryAsync();
	}

	private static ExistingSchema Table(string name, params ISchemaColumn[] columns)
	{
		var result = new ExistingSchema { Schema = "dbo", Name = name, Type = "Table" };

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

	private static SchemaColumn Text(string name, int length, bool nullable)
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

	private static SchemaColumn Indexed(SchemaColumn column)
	{
		column.IsIndex = true;

		return column;
	}

	/// <summary>Keeps every log line, formatted, so a test can see which strategy the synchronization chose.</summary>
	private sealed class RecordingLogger : ILogger
	{
		public List<string> Lines { get; } = [];

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			Lines.Add(formatter(state, exception));
		}
	}

	/// <summary>Opens a storage that runs the schema commands straight on one open SQL Server connection.</summary>
	private sealed class DirectStorageProvider(SqlConnection connection) : IStorageProvider
	{
		public IStorage<TEntity> Open<TEntity>() where TEntity : IEntity => Open<TEntity>(StorageConnectionMode.Shared);

		public IStorage<TEntity> Open<TEntity>(StorageConnectionMode mode) where TEntity : IEntity
		{
			if (typeof(TEntity) != typeof(AdHocSchemaEntity))
				throw new NotSupportedException();

			return (IStorage<TEntity>)(object)new DirectSchemaStorage(connection);
		}
	}

	/// <summary>
	/// The part of a storage the schema synchronization uses: executing a command, selecting its one result, and
	/// opening a reader. Everything else is not supported.
	/// </summary>
	private sealed class DirectSchemaStorage(SqlConnection connection) : IStorage<AdHocSchemaEntity>
	{
		public async Task<int> Execute(IStorageContextDto dto)
		{
			await using var command = Command(connection, dto.Operation);

			return await command.ExecuteNonQueryAsync();
		}

		public async Task<AdHocSchemaEntity?> Select(IStorageContextDto dto)
		{
			await using var command = Command(connection, dto.Operation);

			var value = await command.ExecuteScalarAsync();

			return new AdHocSchemaEntity { Result = Convert.ToInt32(value) == 1 };
		}

		public async Task<IImmutableList<IDataReader>> OpenReaders(IStorageContextDto dto)
		{
			/*
			 * The synchronization closes each reader before its next command.
			 */
			var command = Command(connection, dto.Operation);

			return [await command.ExecuteReaderAsync()];
		}

		private static SqlCommand Command(SqlConnection connection, IStorageOperation operation)
		{
			var command = new SqlCommand(operation.CommandText, connection)
			{
				CommandType = operation.CommandType,
				CommandTimeout = 0
			};

			foreach (var parameter in operation.Parameters)
				command.Parameters.Add(new SqlParameter(parameter.Name, parameter.Value ?? DBNull.Value) { Direction = parameter.Direction, DbType = parameter.Type });

			return command;
		}

		public Task<IEnumerable<AdHocSchemaEntity>> Query(IStorageContextDto dto) => throw new NotSupportedException();
		public Task<AdHocSchemaEntity?> Update(AdHocSchemaEntity? entity) => throw new NotSupportedException();
		public Task<AdHocSchemaEntity?> Update<TDto>(AdHocSchemaEntity? entity, TDto dto, Func<Task<AdHocSchemaEntity?>>? concurrencyRetrying, ICallerContext caller)
			where TDto : IDto => throw new NotSupportedException();
		public Task<AdHocSchemaEntity?> Update(AdHocSchemaEntity? entity, Func<AdHocSchemaEntity, Task<AdHocSchemaEntity>> merging,
			Func<Task<AdHocSchemaEntity?>>? concurrencyRetrying, ICallerContext caller) => throw new NotSupportedException();
		public Task<AdHocSchemaEntity?> Update(AdHocSchemaEntity? entity, Func<AdHocSchemaEntity, Task<AdHocSchemaEntity>> merging,
			Func<Task<AdHocSchemaEntity?>>? concurrencyRetrying, ICallerContext caller, IEnumerable<string>? updatingProperties) => throw new NotSupportedException();
		public IImmutableList<IStorageVariable> Variables => [];
		public void AddVariable(string name, object? value) => throw new NotSupportedException();
		public void RemoveVariable(string name) => throw new NotSupportedException();
		public Type ElementType => typeof(AdHocSchemaEntity);
		public Expression Expression => throw new NotSupportedException();
		public IQueryProvider Provider => throw new NotSupportedException();
		public IEnumerator<AdHocSchemaEntity> GetEnumerator() => throw new NotSupportedException();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	}
}
