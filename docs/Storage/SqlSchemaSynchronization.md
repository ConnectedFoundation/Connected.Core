# SQL Server schema synchronization

With `startOptions=synchronizeSchemas`, each entity's table is brought to the entity's schema when the application starts
(`TableSynchronize` in `src/Connected/Storage/Sql/Schemas`). It does one of three things for each table:

| Table state | Action |
|---|---|
| Missing | Create it. |
| Matches the entity | Nothing; logs "No changes detected". |
| Differs, and every difference can be made in place | Alter it with `ALTER TABLE` (`TableAlter`). |
| Differs in a way `ALTER TABLE` cannot make | Recreate it (`TableRecreate`), and log the reason at Information level. |

Columns are paired by name, not by position. A column added in place goes to the end of the table, wherever the entity
declares it, and the next start still finds the table unchanged.

## Made in place

- **A new column** that is not an identity: `ALTER TABLE ... ADD`. A nullable column is a metadata-only change: no row is
  read or written, whatever the size of the table. A column with a default gets the constraint in the same statement. A
  NOT NULL column can only be added to a table that has rows if it has a default, which fills the existing rows.
- **A dropped column** that is not an identity.
- **A column relaxed from NOT NULL to NULL.**
- **A widened column**, with the same type:
  - a longer `varchar`, `nvarchar` or `varbinary`, or `MAX`;
  - a `decimal` or `numeric` that keeps at least as many digits before and after the point;
  - a time type with more fractional-second digits.

  If the column has a default, the default is dropped before the `ALTER COLUMN` and added again after it, because SQL
  Server refuses most `ALTER COLUMN`s on a column bound to a default.
- **Indexes** that are new or whose columns changed.

An indexed column is only lengthened in place, and never to `MAX`; it keeps its nullability. SQL Server refuses any
other `ALTER COLUMN` on an indexed column.

## Recreated

Everything else recreates the table. That means creating a new table, copying every row into it, dropping the old table,
renaming the new one, and adding the primary key and indexes again. The cost grows with the table's data. These changes
need a recreate:

- an identity column added, removed, or turned on or off;
- a column's type or kind changed (for example `int` to `bigint`, or `datetime` to `datetime2`);
- a column narrowed, or a decimal that loses digits;
- a column made NOT NULL;
- a change to a primary key or version column, or a change to an indexed column other than lengthening it.

The log line names the column and the change, for example:

```
Recreating table 'dbo.item' because column 'Code' changes from String(50) NULL to String(20) NULL, which cannot be altered in place.
```

## Tests

- `tests/Connected.Storage.Tests/SqlSchemaInPlaceTests.cs`: which changes are made in place and which recreate.
- `tests/Connected.Storage.Tests/SqlSchemaInPlaceServerTests.cs` (needs `CONNECTED_TEST_SQLSERVER`): adds a nullable
  column to a 1,200,000-row table and checks that the table keeps its object id, rows and indexes. It also covers adding
  a NOT NULL column with a default, widening and relaxing columns that have defaults and indexes, and a narrowing that
  recreates the table and logs why.
