using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace grate.SqlServer.Migration;

/// <summary>
/// Scripts a SQL Server database as T-SQL batches separated by GO.
/// </summary>
public static class SqlServerSchemaExporter
{
    /// <summary>
    /// Writes CREATE statements for user schemas, sequences, types, tables, indexes,
    /// foreign keys, views, functions, procedures, triggers and synonyms.
    /// The caller owns <paramref name="output"/> and this method does not dispose it.
    /// </summary>
    public static Task ExportAsync(
        string connectionString,
        TextWriter output,
        CancellationToken cancellationToken = default) =>
        ExportAsync(connectionString, output, options: null, cancellationToken);

    /// <summary>
    /// Writes CREATE statements for the selected SQL Server schema objects.
    /// The caller owns <paramref name="output"/> and this method does not dispose it.
    /// </summary>
    public static async Task ExportAsync(
        string connectionString,
        TextWriter output,
        SqlServerSchemaExportOptions? options,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
        }

        ArgumentNullException.ThrowIfNull(output);

        await using var connection = new SqlConnection(connectionString);
        if (!string.IsNullOrWhiteSpace(options?.AccessToken))
        {
            connection.AccessToken = options.AccessToken;
        }

        await connection.OpenAsync(cancellationToken);
        var catalog = await ReadCatalogAsync(connection, cancellationToken);
        var filter = SchemaFilter(options);
        WriteScript(output, catalog, filter);
        await output.FlushAsync(cancellationToken);
    }

    private static async Task<Catalog> ReadCatalogAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var database = await ReadAsync(connection, """
            SELECT DB_NAME() AS DatabaseName, collation_name AS CollationName
            FROM sys.databases
            WHERE database_id = DB_ID()
            """, reader => new DatabaseRow(reader.GetString(0), reader.GetString(1)), cancellationToken);

        var schemas = await ReadAsync(connection, """
            SELECT s.name
            FROM sys.schemas AS s
            INNER JOIN sys.database_principals AS p ON p.principal_id = s.principal_id
            WHERE p.is_fixed_role = 0
              AND s.name NOT IN (N'dbo', N'guest', N'INFORMATION_SCHEMA', N'sys')
            ORDER BY s.name
            """, reader => reader.GetString(0), cancellationToken);

        var sequences = await ReadAsync(connection, """
            SELECT
                SCHEMA_NAME(seq.schema_id) AS SchemaName,
                seq.name AS ObjectName,
                TYPE_NAME(seq.system_type_id) AS TypeName,
                CAST(seq.precision AS int) AS Precision,
                CAST(seq.scale AS int) AS Scale,
                CONVERT(nvarchar(100), seq.start_value) AS StartValue,
                CONVERT(nvarchar(100), seq.increment) AS Increment,
                CONVERT(nvarchar(100), seq.minimum_value) AS MinimumValue,
                CONVERT(nvarchar(100), seq.maximum_value) AS MaximumValue,
                CAST(seq.is_cycling AS bit) AS IsCycling,
                CAST(seq.is_cached AS bit) AS IsCached,
                seq.cache_size AS CacheSize
            FROM sys.sequences AS seq
            """, reader => new SequenceRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetBoolean(9),
                reader.GetBoolean(10),
                reader.IsDBNull(11) ? null : reader.GetInt32(11)), cancellationToken);

        var types = await ReadAsync(connection, """
            SELECT
                SCHEMA_NAME(t.schema_id) AS SchemaName,
                t.name AS TypeName,
                CAST(t.is_table_type AS bit) AS IsTableType,
                CAST(t.is_assembly_type AS bit) AS IsAssemblyType,
                CAST(t.max_length AS int) AS MaxLength,
                CAST(t.precision AS int) AS Precision,
                CAST(t.scale AS int) AS Scale,
                CAST(t.is_nullable AS bit) AS IsNullable,
                TYPE_NAME(t.system_type_id) AS SystemTypeName,
                tt.type_table_object_id AS TableObjectId
            FROM sys.types AS t
            LEFT JOIN sys.table_types AS tt ON tt.user_type_id = t.user_type_id
            WHERE t.is_user_defined = 1
              AND SCHEMA_NAME(t.schema_id) <> N'sys'
            """, reader => new TypeRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetBoolean(2),
                reader.GetBoolean(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetBoolean(7),
                reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetInt32(9)), cancellationToken);

        var tables = await ReadAsync(connection, """
            SELECT
                t.object_id AS ObjectId,
                SCHEMA_NAME(t.schema_id) AS SchemaName,
                t.name AS ObjectName,
                CAST(t.temporal_type AS int) AS TemporalType,
                OBJECT_SCHEMA_NAME(t.history_table_id) AS HistorySchema,
                OBJECT_NAME(t.history_table_id) AS HistoryName,
                CAST(t.is_memory_optimized AS bit) AS IsMemoryOptimized,
                CAST(t.is_filetable AS bit) AS IsFileTable,
                CAST(CASE WHEN EXISTS (
                    SELECT 1
                    FROM sys.external_tables AS external_table
                    WHERE external_table.object_id = t.object_id
                ) THEN 1 ELSE 0 END AS bit) AS IsExternal
            FROM sys.tables AS t
            WHERE t.is_ms_shipped = 0
            """, reader => new TableRow(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                OptionalString(reader, 4),
                OptionalString(reader, 5),
                reader.GetBoolean(6),
                reader.GetBoolean(7),
                reader.GetBoolean(8)), cancellationToken);

        var columns = await ReadAsync(connection, """
            SELECT
                c.object_id AS ObjectId,
                c.column_id AS ColumnId,
                c.name AS ColumnName,
                TYPE_NAME(c.user_type_id) AS TypeName,
                SCHEMA_NAME(ut.schema_id) AS TypeSchema,
                CAST(ut.is_user_defined AS bit) AS IsUserDefined,
                TYPE_NAME(c.system_type_id) AS SystemTypeName,
                CAST(c.max_length AS int) AS MaxLength,
                CAST(c.precision AS int) AS Precision,
                CAST(c.scale AS int) AS Scale,
                CAST(c.is_nullable AS bit) AS IsNullable,
                CAST(c.is_identity AS bit) AS IsIdentity,
                CAST(c.is_computed AS bit) AS IsComputed,
                CAST(c.is_rowguidcol AS bit) AS IsRowGuidCol,
                CAST(c.is_sparse AS bit) AS IsSparse,
                CAST(c.is_hidden AS bit) AS IsHidden,
                CAST(c.generated_always_type AS int) AS GeneratedAlwaysType,
                c.collation_name AS CollationName,
                CONVERT(nvarchar(100), ic.seed_value) AS IdentitySeed,
                CONVERT(nvarchar(100), ic.increment_value) AS IdentityIncrement,
                cc.definition AS ComputedDefinition,
                CAST(CASE WHEN cc.is_persisted = 1 THEN 1 ELSE 0 END AS bit) AS IsPersisted,
                dc.name AS DefaultName,
                dc.definition AS DefaultDefinition
            FROM sys.columns AS c
            INNER JOIN sys.types AS ut ON ut.user_type_id = c.user_type_id
            LEFT JOIN sys.identity_columns AS ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id
            LEFT JOIN sys.computed_columns AS cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            LEFT JOIN sys.default_constraints AS dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id
            WHERE c.object_id IN (
                SELECT tables.object_id FROM sys.tables AS tables WHERE tables.is_ms_shipped = 0
                UNION ALL
                SELECT table_types.type_table_object_id FROM sys.table_types AS table_types
            )
            ORDER BY c.object_id, c.column_id
            """, static reader => new ColumnRow(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetBoolean(5),
                reader.GetString(6),
                reader.GetInt32(7),
                reader.GetInt32(8),
                reader.GetInt32(9),
                reader.GetBoolean(10),
                reader.GetBoolean(11),
                reader.GetBoolean(12),
                reader.GetBoolean(13),
                reader.GetBoolean(14),
                reader.GetBoolean(15),
                reader.GetInt32(16),
                OptionalString(reader, 17),
                OptionalString(reader, 18),
                OptionalString(reader, 19),
                OptionalString(reader, 20),
                reader.GetBoolean(21),
                OptionalString(reader, 22),
                OptionalString(reader, 23)), cancellationToken);

        var periods = await ReadAsync(connection, """
            SELECT
                p.object_id AS ObjectId,
                COL_NAME(p.object_id, p.start_column_id) AS StartColumn,
                COL_NAME(p.object_id, p.end_column_id) AS EndColumn
            FROM sys.periods AS p
            """, reader => new PeriodRow(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)), cancellationToken);

        var keys = await ReadAsync(connection, """
            SELECT
                i.object_id AS ObjectId,
                i.index_id AS IndexId,
                i.name AS ConstraintName,
                CAST(i.is_primary_key AS bit) AS IsPrimaryKey,
                i.type_desc AS TypeDesc,
                COL_NAME(ic.object_id, ic.column_id) AS ColumnName,
                CAST(ic.is_descending_key AS bit) AS IsDescending
            FROM sys.indexes AS i
            INNER JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            WHERE (i.is_primary_key = 1 OR i.is_unique_constraint = 1)
              AND ic.is_included_column = 0
              AND ic.column_id > 0
              AND i.object_id IN (
                  SELECT tables.object_id FROM sys.tables AS tables WHERE tables.is_ms_shipped = 0
                  UNION ALL
                  SELECT table_types.type_table_object_id FROM sys.table_types AS table_types
              )
            ORDER BY i.object_id, i.index_id, ic.key_ordinal
            """, reader => new KeyRow(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetBoolean(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetBoolean(6)), cancellationToken);

        var checks = await ReadAsync(connection, """
            SELECT parent_object_id AS ObjectId, name AS ConstraintName, definition AS Definition
            FROM sys.check_constraints
            WHERE is_ms_shipped = 0
            ORDER BY parent_object_id, name
            """, reader => new CheckRow(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)), cancellationToken);

        var indexes = await ReadAsync(connection, """
            SELECT
                i.object_id AS ObjectId,
                i.index_id AS IndexId,
                SCHEMA_NAME(o.schema_id) AS SchemaName,
                o.name AS TableName,
                i.name AS IndexName,
                CAST(i.is_unique AS bit) AS IsUnique,
                CAST(i.type AS int) AS IndexType,
                i.filter_definition AS FilterDefinition,
                CAST(ic.is_included_column AS bit) AS IsIncluded,
                CAST(ic.is_descending_key AS bit) AS IsDescending,
                COL_NAME(ic.object_id, ic.column_id) AS ColumnName
            FROM sys.indexes AS i
            INNER JOIN sys.objects AS o ON o.object_id = i.object_id
            INNER JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            WHERE o.is_ms_shipped = 0
              AND o.type IN ('U', 'V', 'TT')
              AND i.is_primary_key = 0
              AND i.is_unique_constraint = 0
              AND i.type > 0
              AND i.is_hypothetical = 0
              AND i.name IS NOT NULL
              AND ic.column_id > 0
            ORDER BY i.object_id, i.index_id, ic.index_column_id
            """, reader => new IndexRow(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetBoolean(5),
                reader.GetInt32(6),
                OptionalString(reader, 7),
                reader.GetBoolean(8),
                reader.GetBoolean(9),
                reader.GetString(10)), cancellationToken);

        var foreignKeys = await ReadAsync(connection, """
            SELECT
                fk.object_id AS ObjectId,
                fk.parent_object_id AS ParentObjectId,
                fk.referenced_object_id AS ReferencedObjectId,
                fk.name AS ConstraintName,
                SCHEMA_NAME(fk.schema_id) AS SchemaName,
                OBJECT_NAME(fk.parent_object_id) AS TableName,
                OBJECT_SCHEMA_NAME(fk.referenced_object_id) AS ReferencedSchema,
                OBJECT_NAME(fk.referenced_object_id) AS ReferencedTable,
                fk.delete_referential_action_desc AS DeleteAction,
                fk.update_referential_action_desc AS UpdateAction,
                COL_NAME(fkc.parent_object_id, fkc.parent_column_id) AS ParentColumn,
                COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) AS ReferencedColumn
            FROM sys.foreign_keys AS fk
            INNER JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
            WHERE fk.is_ms_shipped = 0
            ORDER BY fk.object_id, fkc.constraint_column_id
            """, reader => new ForeignKeyRow(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.GetString(11)), cancellationToken);

        var modules = await ReadAsync(connection, """
            SELECT
                o.object_id AS ObjectId,
                SCHEMA_NAME(o.schema_id) AS SchemaName,
                o.name AS ObjectName,
                o.type AS ObjectType,
                m.definition AS Definition,
                CAST(m.uses_ansi_nulls AS bit) AS UsesAnsiNulls,
                CAST(m.uses_quoted_identifier AS bit) AS UsesQuotedIdentifier
            FROM sys.objects AS o
            INNER JOIN sys.sql_modules AS m ON m.object_id = o.object_id
            WHERE o.is_ms_shipped = 0
              AND o.type IN ('V', 'P', 'FN', 'IF', 'TF', 'TR')
            """, reader => new ModuleRow(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                OptionalString(reader, 4),
                reader.GetBoolean(5),
                reader.GetBoolean(6)), cancellationToken);

        var dependencies = await ReadAsync(connection, """
            SELECT d.referencing_id AS ReferencingId, d.referenced_id AS ReferencedId
            FROM sys.sql_expression_dependencies AS d
            WHERE d.referenced_id IS NOT NULL
              AND d.referencing_id <> d.referenced_id
            """, reader => (reader.GetInt32(0), reader.GetInt32(1)), cancellationToken);

        var triggerParents = await ReadAsync(connection, """
            SELECT tr.object_id AS ObjectId, tr.parent_id AS ParentId
            FROM sys.triggers AS tr
            WHERE tr.parent_class = 1
              AND tr.parent_id <> 0
            """, reader => (reader.GetInt32(0), reader.GetInt32(1)), cancellationToken);

        var synonyms = await ReadAsync(connection, """
            SELECT
                syn.object_id AS ObjectId,
                SCHEMA_NAME(syn.schema_id) AS SchemaName,
                syn.name AS ObjectName,
                syn.base_object_name AS BaseObjectName
            FROM sys.synonyms AS syn
            """, reader => new SynonymRow(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3)), cancellationToken);

        return new Catalog(
            database[0].DatabaseName,
            database[0].CollationName,
            schemas,
            sequences,
            types,
            tables,
            columns,
            periods,
            GroupKeys(keys),
            checks,
            GroupIndexes(indexes),
            GroupForeignKeys(foreignKeys),
            modules,
            dependencies,
            triggerParents,
            synonyms);
    }

    private static void WriteScript(TextWriter writer, Catalog catalog, HashSet<string>? schemaFilter)
    {
        var exportable = new HashSet<string>(catalog.Schemas, StringComparer.OrdinalIgnoreCase) { "dbo" };
        bool Take(string schema) => exportable.Contains(schema) && (schemaFilter is null || schemaFilter.Contains(schema));

        var columnsByObject = catalog.Columns.GroupBy(column => column.ObjectId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ColumnRow>)group.ToList());
        var keysByObject = catalog.Keys.GroupBy(key => key.ObjectId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<KeyModel>)group.ToList());
        var checksByObject = catalog.Checks.GroupBy(check => check.ObjectId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<CheckRow>)group.ToList());
        var periods = catalog.Periods.ToDictionary(period => period.ObjectId);

        var tables = new List<TableModel>();
        foreach (var row in catalog.Tables.Where(table => Take(table.SchemaName)))
        {
            columnsByObject.TryGetValue(row.ObjectId, out var columns);
            keysByObject.TryGetValue(row.ObjectId, out var keys);
            checksByObject.TryGetValue(row.ObjectId, out var checks);
            periods.TryGetValue(row.ObjectId, out var period);
            var columnList = columns ?? [];
            tables.Add(new TableModel
            {
                ObjectId = row.ObjectId,
                SchemaName = row.SchemaName,
                ObjectName = row.ObjectName,
                TemporalType = row.TemporalType,
                HistorySchema = row.HistorySchema,
                HistoryName = row.HistoryName,
                PeriodStart = period?.StartColumn,
                PeriodEnd = period?.EndColumn,
                Columns = columnList,
                Keys = keys ?? [],
                Checks = checks ?? [],
                SkipReason = SkipReason(row, columnList)
            });
        }

        tables.Sort(CompareObjects);
        var tablesById = tables.ToDictionary(table => table.ObjectId);
        var emittedTables = tables.Where(table => table.SkipReason is null).ToDictionary(table => table.ObjectId);

        var tableTypes = new List<TableTypeModel>();
        var aliasTypes = new List<TypeRow>();
        foreach (var type in catalog.Types.Where(type => Take(type.SchemaName)))
        {
            if (type.IsTableType && type.TableObjectId is int tableObjectId)
            {
                columnsByObject.TryGetValue(tableObjectId, out var columns);
                keysByObject.TryGetValue(tableObjectId, out var keys);
                checksByObject.TryGetValue(tableObjectId, out var checks);
                tableTypes.Add(new TableTypeModel
                {
                    ObjectId = tableObjectId,
                    SchemaName = type.SchemaName,
                    ObjectName = type.TypeName,
                    Columns = columns ?? [],
                    Keys = keys ?? [],
                    Checks = checks ?? []
                });
            }
            else if (!type.IsTableType)
            {
                aliasTypes.Add(type);
            }
        }

        aliasTypes.Sort(CompareObjects);
        tableTypes.Sort(CompareObjects);
        var tableTypeIds = tableTypes.Select(type => type.ObjectId).ToHashSet();

        var modules = catalog.Modules.Where(module => Take(module.SchemaName))
            .Select(module => new ModuleModel(module))
            .ToDictionary(module => module.ObjectId);
        var synonyms = catalog.Synonyms.Where(synonym => Take(synonym.SchemaName))
            .Select(synonym => new SynonymModel(synonym))
            .ToDictionary(synonym => synonym.ObjectId, synonym => (IScriptObject)synonym);
        var scriptObjects = new Dictionary<int, IScriptObject>(modules.Count + synonyms.Count);
        foreach (var module in modules.Values)
        {
            scriptObjects.Add(module.ObjectId, module);
        }

        foreach (var synonym in synonyms.Values)
        {
            scriptObjects.Add(synonym.ObjectId, synonym);
        }

        var tableIndexes = new List<IndexModel>();
        var viewIndexes = new Dictionary<int, List<IndexModel>>();
        var tableTypeIndexes = new Dictionary<int, List<IndexModel>>();
        foreach (var index in catalog.Indexes.Where(index => Take(index.SchemaName)))
        {
            if (emittedTables.ContainsKey(index.ObjectId))
            {
                tableIndexes.Add(index);
            }
            else if (modules.ContainsKey(index.ObjectId))
            {
                if (!viewIndexes.TryGetValue(index.ObjectId, out var list))
                {
                    list = [];
                    viewIndexes.Add(index.ObjectId, list);
                }

                list.Add(index);
            }
            else if (tableTypeIds.Contains(index.ObjectId))
            {
                if (!tableTypeIndexes.TryGetValue(index.ObjectId, out var list))
                {
                    list = [];
                    tableTypeIndexes.Add(index.ObjectId, list);
                }

                list.Add(index);
            }
        }

        writer.WriteLine($"-- Exported by grate from database {Quote(catalog.DatabaseName)}.");
        writer.WriteLine("-- Batches are separated by GO.");
        writer.WriteLine("-- Included: user schemas, sequences, alias types, table types, tables,");
        writer.WriteLine("-- primary keys, unique and check constraints, indexes, foreign keys, views,");
        writer.WriteLine("-- functions, procedures, triggers and synonyms.");
        writer.WriteLine("-- Not included: data, security, filegroups, partitions, columnstore indexes,");
        writer.WriteLine("-- memory-optimized tables, graph tables, ledger tables, filetables,");
        writer.WriteLine("-- external tables and encrypted modules.");
        writer.WriteLine("-- Disabled constraints and indexes are scripted in their enabled form.");
        writer.WriteLine("GO");

        foreach (var schema in catalog.Schemas.Where(Take))
        {
            writer.WriteLine($"CREATE SCHEMA {Quote(schema)};");
            writer.WriteLine("GO");
        }

        foreach (var sequence in catalog.Sequences.Where(sequence => Take(sequence.SchemaName)).Order(CompareObjects))
        {
            WriteSequence(writer, sequence);
        }

        foreach (var type in aliasTypes)
        {
            WriteAliasType(writer, type);
        }

        foreach (var tableType in tableTypes)
        {
            tableTypeIndexes.TryGetValue(tableType.ObjectId, out var extraIndexes);
            WriteTableType(writer, tableType, extraIndexes ?? [], catalog.CollationName);
        }

        foreach (var table in tables)
        {
            if (table.SkipReason is not null)
            {
                writer.WriteLine($"-- Skipped {table.SkipReason}: {Quote(table.SchemaName)}.{Quote(table.ObjectName)}");
                writer.WriteLine("GO");
                continue;
            }

            WriteTable(writer, table, catalog.CollationName);
        }

        foreach (var index in tableIndexes)
        {
            WriteIndex(writer, index, forView: false);
        }

        foreach (var foreignKey in catalog.ForeignKeys)
        {
            if (!tablesById.TryGetValue(foreignKey.ParentObjectId, out var parent) || parent.SkipReason is not null)
            {
                continue;
            }

            if (tablesById.TryGetValue(foreignKey.ReferencedObjectId, out var referenced) && referenced.SkipReason is not null)
            {
                writer.WriteLine($"-- Skipped foreign key {Quote(foreignKey.Name)} because {Quote(referenced.SchemaName)}.{Quote(referenced.ObjectName)} was not scripted.");
                writer.WriteLine("GO");
                continue;
            }

            writer.WriteLine(FormatForeignKey(foreignKey));
            writer.WriteLine("GO");
        }

        var ordered = OrderObjects(scriptObjects, catalog.Dependencies, catalog.TriggerParents);
        for (var index = 0; index < ordered.Objects.Count; index++)
        {
            if (index == ordered.CycleStart)
            {
                writer.WriteLine("-- Circular references remain. The following objects are scripted in name order and may need to be created together.");
                writer.WriteLine("GO");
            }

            switch (ordered.Objects[index])
            {
                case ModuleModel module:
                    WriteModule(writer, module);
                    if (module.ObjectType == "V" && viewIndexes.TryGetValue(module.ObjectId, out var indexes))
                    {
                        foreach (var viewIndex in indexes)
                        {
                            WriteIndex(writer, viewIndex, forView: true);
                        }
                    }

                    break;
                case SynonymModel synonym:
                    writer.WriteLine($"CREATE SYNONYM {Quote(synonym.SchemaName)}.{Quote(synonym.ObjectName)} FOR {synonym.BaseObjectName};");
                    writer.WriteLine("GO");
                    break;
            }
        }
    }

    private static void WriteSequence(TextWriter writer, SequenceRow sequence)
    {
        var typeName = sequence.TypeName.Equals("decimal", StringComparison.OrdinalIgnoreCase)
            || sequence.TypeName.Equals("numeric", StringComparison.OrdinalIgnoreCase)
            ? FormatSystemType(sequence.TypeName, maxLength: 0, sequence.Precision, sequence.Scale)
            : Quote(sequence.TypeName);
        var cycle = sequence.IsCycling ? "CYCLE" : "NO CYCLE";
        var cache = sequence.IsCached
            ? sequence.CacheSize is > 0
                ? "CACHE " + sequence.CacheSize.Value.ToString(CultureInfo.InvariantCulture)
                : "CACHE"
            : "NO CACHE";
        writer.WriteLine($"CREATE SEQUENCE {Quote(sequence.SchemaName)}.{Quote(sequence.ObjectName)}");
        writer.WriteLine($"    AS {typeName}");
        writer.WriteLine($"    START WITH {sequence.StartValue}");
        writer.WriteLine($"    INCREMENT BY {sequence.Increment}");
        writer.WriteLine($"    MINVALUE {sequence.MinimumValue}");
        writer.WriteLine($"    MAXVALUE {sequence.MaximumValue}");
        writer.WriteLine($"    {cycle}");
        writer.WriteLine($"    {cache};");
        writer.WriteLine("GO");
    }

    private static void WriteAliasType(TextWriter writer, TypeRow type)
    {
        if (type.IsAssemblyType)
        {
            writer.WriteLine($"-- Skipped assembly type: {Quote(type.SchemaName)}.{Quote(type.TypeName)}");
            writer.WriteLine("GO");
            return;
        }

        var nullability = type.IsNullable ? "NULL" : "NOT NULL";
        writer.WriteLine(
            $"CREATE TYPE {Quote(type.SchemaName)}.{Quote(type.TypeName)} FROM {FormatSystemType(type.SystemTypeName, type.MaxLength, type.Precision, type.Scale)} {nullability};");
        writer.WriteLine("GO");
    }

    private static void WriteTableType(
        TextWriter writer,
        TableTypeModel tableType,
        IReadOnlyList<IndexModel> extraIndexes,
        string databaseCollation)
    {
        var lines = BodyLines(tableType.Columns, tableType.Keys, tableType.Checks, databaseCollation, period: null, nameConstraints: false);
        foreach (var index in extraIndexes)
        {
            if (index.IndexType is not (1 or 2) || index.Keys.Count == 0)
            {
                writer.WriteLine($"-- Skipped index {Quote(index.Name)} (type {index.IndexType.ToString(CultureInfo.InvariantCulture)}) on {Quote(tableType.SchemaName)}.{Quote(tableType.ObjectName)}");
                writer.WriteLine("GO");
                continue;
            }

            lines.Add("    " + FormatInlineIndex(index));
        }

        WriteBody(writer, $"CREATE TYPE {Quote(tableType.SchemaName)}.{Quote(tableType.ObjectName)} AS TABLE", lines, ");");
    }

    private static void WriteTable(TextWriter writer, TableModel table, string databaseCollation)
    {
        var lines = BodyLines(
            table.Columns,
            table.Keys,
            table.Checks,
            databaseCollation,
            table.PeriodStart is null || table.PeriodEnd is null
                ? null
                : (table.PeriodStart, table.PeriodEnd),
            nameConstraints: true);
        var closing = table.TemporalType == 2
            ? $") WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = {Quote(Required(table.HistorySchema, table.ObjectName, "history schema"))}.{Quote(Required(table.HistoryName, table.ObjectName, "history table"))}));"
            : ");";
        WriteBody(writer, $"CREATE TABLE {Quote(table.SchemaName)}.{Quote(table.ObjectName)}", lines, closing);
    }

    private static List<string> BodyLines(
        IReadOnlyList<ColumnRow> columns,
        IReadOnlyList<KeyModel> keys,
        IReadOnlyList<CheckRow> checks,
        string? databaseCollation,
        (string Start, string End)? period,
        bool nameConstraints)
    {
        var lines = new List<string>();
        foreach (var column in columns.OrderBy(column => column.ColumnId))
        {
            lines.Add("    " + FormatColumn(column, databaseCollation));
        }

        if (period is (string start, string end))
        {
            lines.Add($"    PERIOD FOR SYSTEM_TIME ({Quote(start)}, {Quote(end)})");
        }

        foreach (var key in keys)
        {
            lines.Add("    " + (nameConstraints ? FormatKey(key) : FormatTableTypeKey(key)));
        }

        foreach (var check in checks)
        {
            if (string.IsNullOrWhiteSpace(check.Definition))
            {
                continue;
            }

            lines.Add(nameConstraints
                ? $"    CONSTRAINT {Quote(check.Name)} CHECK {check.Definition}"
                : $"    CHECK {check.Definition}");
        }

        if (lines.Count == 0)
        {
            throw new InvalidOperationException("Cannot script a table or table type that has no columns.");
        }

        return lines;
    }

    private static void WriteBody(TextWriter writer, string preamble, IReadOnlyList<string> lines, string closing)
    {
        writer.WriteLine(preamble);
        writer.WriteLine("(");
        for (var index = 0; index < lines.Count; index++)
        {
            var suffix = index == lines.Count - 1 ? "" : ",";
            writer.WriteLine(lines[index] + suffix);
        }

        writer.WriteLine(closing);
        writer.WriteLine("GO");
    }

    private static void WriteModule(TextWriter writer, ModuleModel module)
    {
        if (string.IsNullOrWhiteSpace(module.Definition))
        {
            writer.WriteLine($"-- Skipped encrypted module: {Quote(module.SchemaName)}.{Quote(module.ObjectName)}");
            writer.WriteLine("GO");
            return;
        }

        writer.WriteLine("SET ANSI_NULLS " + (module.UsesAnsiNulls ? "ON" : "OFF"));
        writer.WriteLine("GO");
        writer.WriteLine("SET QUOTED_IDENTIFIER " + (module.UsesQuotedIdentifier ? "ON" : "OFF"));
        writer.WriteLine("GO");
        writer.Write(module.Definition.Trim());
        writer.WriteLine();
        writer.WriteLine("GO");
    }

    private static void WriteIndex(TextWriter writer, IndexModel index, bool forView)
    {
        var statement = FormatCreateIndex(index);
        if (statement is null)
        {
            writer.WriteLine($"-- Skipped index {Quote(index.Name)} (type {index.IndexType.ToString(CultureInfo.InvariantCulture)}) on {Quote(index.SchemaName)}.{Quote(index.TableName)}");
            writer.WriteLine("GO");
            return;
        }

        if (forView)
        {
            writer.WriteLine("SET NUMERIC_ROUNDABORT OFF");
            writer.WriteLine("GO");
            writer.WriteLine("SET ANSI_NULLS, ANSI_PADDING, ANSI_WARNINGS, CONCAT_NULL_YIELDS_NULL, ARITHABORT, QUOTED_IDENTIFIER ON");
            writer.WriteLine("GO");
        }

        writer.WriteLine(statement);
        writer.WriteLine("GO");
    }

    private static string FormatColumn(ColumnRow column, string? databaseCollation)
    {
        if (column.IsComputed)
        {
            if (string.IsNullOrWhiteSpace(column.ComputedDefinition))
            {
                throw new InvalidOperationException($"Computed column {column.Name} has no definition.");
            }

            var persisted = column.IsPersisted ? " PERSISTED" : "";
            var notNull = column.IsPersisted && !column.IsNullable ? " NOT NULL" : "";
            return $"{Quote(column.Name)} AS {column.ComputedDefinition}{persisted}{notNull}";
        }

        var builder = new StringBuilder();
        builder.Append(Quote(column.Name));
        builder.Append(' ');
        builder.Append(FormatColumnType(column));
        if (column.CollationName is not null
            && databaseCollation is not null
            && !column.CollationName.Equals(databaseCollation, StringComparison.OrdinalIgnoreCase))
        {
            builder.Append(" COLLATE ");
            builder.Append(column.CollationName);
        }

        if (column.IsSparse)
        {
            builder.Append(" SPARSE");
        }

        if (column.IsIdentity)
        {
            if (string.IsNullOrWhiteSpace(column.IdentitySeed) || string.IsNullOrWhiteSpace(column.IdentityIncrement))
            {
                throw new InvalidOperationException($"Identity column {column.Name} has no seed.");
            }

            builder.Append(" IDENTITY(");
            builder.Append(column.IdentitySeed);
            builder.Append(", ");
            builder.Append(column.IdentityIncrement);
            builder.Append(')');
        }

        if (column.GeneratedAlwaysType == 1)
        {
            builder.Append(" GENERATED ALWAYS AS ROW START");
        }
        else if (column.GeneratedAlwaysType == 2)
        {
            builder.Append(" GENERATED ALWAYS AS ROW END");
        }

        if (column.IsHidden && column.GeneratedAlwaysType is 1 or 2)
        {
            builder.Append(" HIDDEN");
        }

        builder.Append(column.IsNullable ? " NULL" : " NOT NULL");
        if (column.IsRowGuidCol)
        {
            builder.Append(" ROWGUIDCOL");
        }

        if (!string.IsNullOrWhiteSpace(column.DefaultDefinition))
        {
            if (string.IsNullOrWhiteSpace(column.DefaultName))
            {
                throw new InvalidOperationException($"Column {column.Name} has a default without a name.");
            }

            builder.Append(" CONSTRAINT ");
            builder.Append(Quote(column.DefaultName));
            builder.Append(" DEFAULT ");
            builder.Append(column.DefaultDefinition);
        }

        return builder.ToString();
    }

    private static string FormatColumnType(ColumnRow column)
    {
        if (!column.IsUserDefined)
        {
            return FormatSystemType(column.SystemTypeName, column.MaxLength, column.Precision, column.Scale);
        }

        return column.TypeSchema.Equals("sys", StringComparison.OrdinalIgnoreCase)
            ? Quote(column.TypeName)
            : $"{Quote(column.TypeSchema)}.{Quote(column.TypeName)}";
    }

    private static string FormatSystemType(string systemTypeName, int maxLength, int precision, int scale)
    {
        var name = Quote(systemTypeName);
        switch (systemTypeName.ToLowerInvariant())
        {
            case "varchar":
            case "char":
            case "varbinary":
            case "binary":
                return $"{name}({FormatLength(maxLength, unicode: false)})";
            case "nvarchar":
            case "nchar":
                return $"{name}({FormatLength(maxLength, unicode: true)})";
            case "decimal":
            case "numeric":
                return $"{name}({precision.ToString(CultureInfo.InvariantCulture)},{scale.ToString(CultureInfo.InvariantCulture)})";
            case "datetime2":
            case "datetimeoffset":
            case "time":
                return $"{name}({scale.ToString(CultureInfo.InvariantCulture)})";
            case "float":
                return precision == 53
                    ? name
                    : $"{name}({precision.ToString(CultureInfo.InvariantCulture)})";
            default:
                return name;
        }
    }

    private static string FormatLength(int maxLength, bool unicode)
    {
        if (maxLength < 0)
        {
            return "max";
        }

        var length = unicode ? maxLength / 2 : maxLength;
        return length.ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatKey(KeyModel key)
    {
        var kind = key.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE";
        var clustering = key.TypeDesc.Equals("CLUSTERED", StringComparison.OrdinalIgnoreCase)
            ? "CLUSTERED"
            : "NONCLUSTERED";
        var columns = string.Join(", ", key.Columns.Select(column =>
            $"{Quote(column.Column)} {(column.Descending ? "DESC" : "ASC")}"));
        return $"CONSTRAINT {Quote(key.Name)} {kind} {clustering} ({columns})";
    }

    private static string FormatTableTypeKey(KeyModel key)
    {
        var kind = key.IsPrimaryKey ? "PRIMARY KEY" : "UNIQUE";
        var clustering = key.TypeDesc.Equals("CLUSTERED", StringComparison.OrdinalIgnoreCase)
            ? "CLUSTERED"
            : "NONCLUSTERED";
        var columns = string.Join(", ", key.Columns.Select(column =>
            $"{Quote(column.Column)} {(column.Descending ? "DESC" : "ASC")}"));
        return $"{kind} {clustering} ({columns})";
    }

    private static string FormatInlineIndex(IndexModel index)
    {
        var clustering = index.IndexType == 1 ? "CLUSTERED " : "NONCLUSTERED ";
        var keys = string.Join(", ", index.Keys.Select(key =>
            $"{Quote(key.Column)} {(key.Descending ? "DESC" : "ASC")}"));
        var include = index.Included.Count == 0
            ? ""
            : " INCLUDE (" + string.Join(", ", index.Included.Select(Quote)) + ")";
        var filter = string.IsNullOrWhiteSpace(index.Filter) ? "" : " WHERE " + index.Filter;
        return $"INDEX {Quote(index.Name)} {clustering}({keys}){include}{filter}";
    }

    private static string? FormatCreateIndex(IndexModel index)
    {
        if (index.IndexType is not (1 or 2) || index.Keys.Count == 0)
        {
            return null;
        }

        var unique = index.IsUnique ? "UNIQUE " : "";
        var clustering = index.IndexType == 1 ? "CLUSTERED " : "NONCLUSTERED ";
        var keys = string.Join(", ", index.Keys.Select(key =>
            $"{Quote(key.Column)} {(key.Descending ? "DESC" : "ASC")}"));
        var include = index.Included.Count == 0
            ? ""
            : " INCLUDE (" + string.Join(", ", index.Included.Select(Quote)) + ")";
        var filter = string.IsNullOrWhiteSpace(index.Filter) ? "" : " WHERE " + index.Filter;
        return $"CREATE {unique}{clustering}INDEX {Quote(index.Name)} ON {Quote(index.SchemaName)}.{Quote(index.TableName)} ({keys}){include}{filter};";
    }

    private static string FormatForeignKey(ForeignKeyModel foreignKey)
    {
        var parentColumns = string.Join(", ", foreignKey.ParentColumns.Select(Quote));
        var referencedColumns = string.Join(", ", foreignKey.ReferencedColumns.Select(Quote));
        return "ALTER TABLE "
            + $"{Quote(foreignKey.SchemaName)}.{Quote(foreignKey.TableName)} WITH CHECK ADD CONSTRAINT {Quote(foreignKey.Name)} "
            + $"FOREIGN KEY ({parentColumns}) REFERENCES {Quote(foreignKey.ReferencedSchema)}.{Quote(foreignKey.ReferencedTable)} ({referencedColumns})"
            + FormatAction("DELETE", foreignKey.DeleteAction)
            + FormatAction("UPDATE", foreignKey.UpdateAction)
            + ";";
    }

    private static string FormatAction(string kind, string action) => action.ToUpperInvariant() switch
    {
        "CASCADE" => $" ON {kind} CASCADE",
        "SET_NULL" => $" ON {kind} SET NULL",
        "SET_DEFAULT" => $" ON {kind} SET DEFAULT",
        _ => ""
    };

    private static OrderedObjects OrderObjects(
        IReadOnlyDictionary<int, IScriptObject> objects,
        IReadOnlyList<(int Referencing, int Referenced)> dependencies,
        IReadOnlyList<(int Trigger, int Parent)> triggerParents)
    {
        var incoming = objects.Keys.ToDictionary(id => id, _ => 0);
        var outgoing = objects.Keys.ToDictionary(id => id, _ => new List<int>());
        var edges = new HashSet<(int From, int To)>();

        void AddEdge(int from, int to)
        {
            if (from == to || !objects.ContainsKey(from) || !objects.ContainsKey(to) || !edges.Add((from, to)))
            {
                return;
            }

            outgoing[from].Add(to);
            incoming[to]++;
        }

        foreach (var (referencing, referenced) in dependencies)
        {
            AddEdge(referenced, referencing);
        }

        foreach (var (trigger, parent) in triggerParents)
        {
            AddEdge(parent, trigger);
        }

        var ready = incoming.Where(pair => pair.Value == 0).Select(pair => pair.Key).ToList();
        var emitted = new List<IScriptObject>(objects.Count);
        var seen = new HashSet<int>();
        while (ready.Count > 0)
        {
            ready.Sort((left, right) => CompareObjects(objects[left], objects[right]));
            var id = ready[0];
            ready.RemoveAt(0);
            if (!seen.Add(id))
            {
                continue;
            }

            emitted.Add(objects[id]);
            foreach (var next in outgoing[id])
            {
                incoming[next]--;
                if (incoming[next] == 0)
                {
                    ready.Add(next);
                }
            }
        }

        var cycleStart = emitted.Count;
        var leftover = objects.Values.Where(scriptObject => !seen.Contains(scriptObject.ObjectId)).Order(CompareObjects).ToList();
        emitted.AddRange(leftover);
        return new OrderedObjects(emitted, cycleStart);
    }

    private static string? SkipReason(TableRow table, IReadOnlyList<ColumnRow> columns)
    {
        if (table.TemporalType == 1)
        {
            return "system-versioned history table";
        }

        if (table.IsMemoryOptimized)
        {
            return "memory-optimized table";
        }

        if (table.IsFileTable)
        {
            return "filetable";
        }

        if (table.IsExternal)
        {
            return "external table";
        }

        if (columns.Any(column => column.Name is "$node_id" or "$edge_id"))
        {
            return "graph table";
        }

        if (columns.Any(column => column.GeneratedAlwaysType > 2))
        {
            return "ledger table";
        }

        return null;
    }

    private static List<KeyModel> GroupKeys(IReadOnlyList<KeyRow> rows)
    {
        var keys = new List<KeyModel>();
        var byId = new Dictionary<(int ObjectId, int IndexId), KeyModel>();
        foreach (var row in rows)
        {
            if (!byId.TryGetValue((row.ObjectId, row.IndexId), out var key))
            {
                key = new KeyModel
                {
                    ObjectId = row.ObjectId,
                    Name = row.ConstraintName,
                    IsPrimaryKey = row.IsPrimaryKey,
                    TypeDesc = row.TypeDesc
                };
                byId.Add((row.ObjectId, row.IndexId), key);
                keys.Add(key);
            }

            key.Columns.Add((row.ColumnName, row.IsDescending));
        }

        return keys;
    }

    private static List<IndexModel> GroupIndexes(IReadOnlyList<IndexRow> rows)
    {
        var indexes = new List<IndexModel>();
        var byId = new Dictionary<(int ObjectId, int IndexId), IndexModel>();
        foreach (var row in rows)
        {
            if (!byId.TryGetValue((row.ObjectId, row.IndexId), out var index))
            {
                index = new IndexModel
                {
                    ObjectId = row.ObjectId,
                    SchemaName = row.SchemaName,
                    TableName = row.TableName,
                    Name = row.IndexName,
                    IsUnique = row.IsUnique,
                    IndexType = row.IndexType,
                    Filter = row.FilterDefinition
                };
                byId.Add((row.ObjectId, row.IndexId), index);
                indexes.Add(index);
            }

            if (row.IsIncluded)
            {
                index.Included.Add(row.ColumnName);
            }
            else
            {
                index.Keys.Add((row.ColumnName, row.IsDescending));
            }
        }

        return indexes;
    }

    private static List<ForeignKeyModel> GroupForeignKeys(IReadOnlyList<ForeignKeyRow> rows)
    {
        var foreignKeys = new List<ForeignKeyModel>();
        var byId = new Dictionary<int, ForeignKeyModel>();
        foreach (var row in rows)
        {
            if (!byId.TryGetValue(row.ObjectId, out var foreignKey))
            {
                foreignKey = new ForeignKeyModel
                {
                    ParentObjectId = row.ParentObjectId,
                    ReferencedObjectId = row.ReferencedObjectId,
                    Name = row.ConstraintName,
                    SchemaName = row.SchemaName,
                    TableName = row.TableName,
                    ReferencedSchema = row.ReferencedSchema,
                    ReferencedTable = row.ReferencedTable,
                    DeleteAction = row.DeleteAction,
                    UpdateAction = row.UpdateAction
                };
                byId.Add(row.ObjectId, foreignKey);
                foreignKeys.Add(foreignKey);
            }

            foreignKey.ParentColumns.Add(row.ParentColumn);
            foreignKey.ReferencedColumns.Add(row.ReferencedColumn);
        }

        return foreignKeys;
    }

    private static async Task<List<T>> ReadAsync<T>(
        SqlConnection connection,
        string sql,
        Func<SqlDataReader, T> map,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    private static string? OptionalString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static string Required(string? value, string objectName, string description)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"System-versioned table {objectName} has no {description}.");
        }

        return value;
    }

    private static HashSet<string>? SchemaFilter(SqlServerSchemaExportOptions? options)
    {
        if (options?.Schemas is not { Count: > 0 })
        {
            return null;
        }

        return new HashSet<string>(
            options.Schemas.Where(schema => !string.IsNullOrWhiteSpace(schema)),
            StringComparer.OrdinalIgnoreCase);
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static int CompareObjects(IScriptObject left, IScriptObject right) =>
        CompareObjects(left.SchemaName, left.ObjectName, right.SchemaName, right.ObjectName);

    private static int CompareObjects(TableModel left, TableModel right) =>
        CompareObjects(left.SchemaName, left.ObjectName, right.SchemaName, right.ObjectName);

    private static int CompareObjects(TableTypeModel left, TableTypeModel right) =>
        CompareObjects(left.SchemaName, left.ObjectName, right.SchemaName, right.ObjectName);

    private static int CompareObjects(TypeRow left, TypeRow right) =>
        CompareObjects(left.SchemaName, left.TypeName, right.SchemaName, right.TypeName);

    private static int CompareObjects(SequenceRow left, SequenceRow right) =>
        CompareObjects(left.SchemaName, left.ObjectName, right.SchemaName, right.ObjectName);

    private static int CompareObjects(string leftSchema, string leftName, string rightSchema, string rightName)
    {
        var schemaOrder = string.Compare(leftSchema, rightSchema, StringComparison.OrdinalIgnoreCase);
        return schemaOrder != 0
            ? schemaOrder
            : string.Compare(leftName, rightName, StringComparison.OrdinalIgnoreCase);
    }

    private static IOrderedEnumerable<T> Order<T>(this IEnumerable<T> source, Comparison<T> comparison) =>
        source.OrderBy(item => item, Comparer<T>.Create(comparison));

    private sealed class Catalog(
        string databaseName,
        string collationName,
        List<string> schemas,
        List<SequenceRow> sequences,
        List<TypeRow> types,
        List<TableRow> tables,
        List<ColumnRow> columns,
        List<PeriodRow> periods,
        List<KeyModel> keys,
        List<CheckRow> checks,
        List<IndexModel> indexes,
        List<ForeignKeyModel> foreignKeys,
        List<ModuleRow> modules,
        List<(int Referencing, int Referenced)> dependencies,
        List<(int Trigger, int Parent)> triggerParents,
        List<SynonymRow> synonyms)
    {
        public string DatabaseName { get; } = databaseName;
        public string CollationName { get; } = collationName;
        public List<string> Schemas { get; } = schemas;
        public List<SequenceRow> Sequences { get; } = sequences;
        public List<TypeRow> Types { get; } = types;
        public List<TableRow> Tables { get; } = tables;
        public List<ColumnRow> Columns { get; } = columns;
        public List<PeriodRow> Periods { get; } = periods;
        public List<KeyModel> Keys { get; } = keys;
        public List<CheckRow> Checks { get; } = checks;
        public List<IndexModel> Indexes { get; } = indexes;
        public List<ForeignKeyModel> ForeignKeys { get; } = foreignKeys;
        public List<ModuleRow> Modules { get; } = modules;
        public List<(int Referencing, int Referenced)> Dependencies { get; } = dependencies;
        public List<(int Trigger, int Parent)> TriggerParents { get; } = triggerParents;
        public List<SynonymRow> Synonyms { get; } = synonyms;
    }

    private sealed record DatabaseRow(string DatabaseName, string CollationName);

    private sealed record SequenceRow(
        string SchemaName,
        string ObjectName,
        string TypeName,
        int Precision,
        int Scale,
        string StartValue,
        string Increment,
        string MinimumValue,
        string MaximumValue,
        bool IsCycling,
        bool IsCached,
        int? CacheSize);

    private sealed record TypeRow(
        string SchemaName,
        string TypeName,
        bool IsTableType,
        bool IsAssemblyType,
        int MaxLength,
        int Precision,
        int Scale,
        bool IsNullable,
        string SystemTypeName,
        int? TableObjectId);

    private sealed record TableRow(
        int ObjectId,
        string SchemaName,
        string ObjectName,
        int TemporalType,
        string? HistorySchema,
        string? HistoryName,
        bool IsMemoryOptimized,
        bool IsFileTable,
        bool IsExternal);

    private sealed record ColumnRow(
        int ObjectId,
        int ColumnId,
        string Name,
        string TypeName,
        string TypeSchema,
        bool IsUserDefined,
        string SystemTypeName,
        int MaxLength,
        int Precision,
        int Scale,
        bool IsNullable,
        bool IsIdentity,
        bool IsComputed,
        bool IsRowGuidCol,
        bool IsSparse,
        bool IsHidden,
        int GeneratedAlwaysType,
        string? CollationName,
        string? IdentitySeed,
        string? IdentityIncrement,
        string? ComputedDefinition,
        bool IsPersisted,
        string? DefaultName,
        string? DefaultDefinition);

    private sealed record PeriodRow(int ObjectId, string StartColumn, string EndColumn);

    private sealed record KeyRow(
        int ObjectId,
        int IndexId,
        string ConstraintName,
        bool IsPrimaryKey,
        string TypeDesc,
        string ColumnName,
        bool IsDescending);

    private sealed record CheckRow(int ObjectId, string Name, string Definition);

    private sealed record IndexRow(
        int ObjectId,
        int IndexId,
        string SchemaName,
        string TableName,
        string IndexName,
        bool IsUnique,
        int IndexType,
        string? FilterDefinition,
        bool IsIncluded,
        bool IsDescending,
        string ColumnName);

    private sealed record ForeignKeyRow(
        int ObjectId,
        int ParentObjectId,
        int ReferencedObjectId,
        string ConstraintName,
        string SchemaName,
        string TableName,
        string ReferencedSchema,
        string ReferencedTable,
        string DeleteAction,
        string UpdateAction,
        string ParentColumn,
        string ReferencedColumn);

    private sealed record ModuleRow(
        int ObjectId,
        string SchemaName,
        string ObjectName,
        string ObjectType,
        string? Definition,
        bool UsesAnsiNulls,
        bool UsesQuotedIdentifier);

    private sealed record SynonymRow(int ObjectId, string SchemaName, string ObjectName, string BaseObjectName);

    private sealed class TableModel
    {
        public int ObjectId { get; init; }
        public required string SchemaName { get; init; }
        public required string ObjectName { get; init; }
        public int TemporalType { get; init; }
        public string? HistorySchema { get; init; }
        public string? HistoryName { get; init; }
        public string? PeriodStart { get; init; }
        public string? PeriodEnd { get; init; }
        public required IReadOnlyList<ColumnRow> Columns { get; init; }
        public required IReadOnlyList<KeyModel> Keys { get; init; }
        public required IReadOnlyList<CheckRow> Checks { get; init; }
        public string? SkipReason { get; init; }
    }

    private sealed class TableTypeModel
    {
        public int ObjectId { get; init; }
        public required string SchemaName { get; init; }
        public required string ObjectName { get; init; }
        public required IReadOnlyList<ColumnRow> Columns { get; init; }
        public required IReadOnlyList<KeyModel> Keys { get; init; }
        public required IReadOnlyList<CheckRow> Checks { get; init; }
    }

    private sealed class KeyModel
    {
        public int ObjectId { get; init; }
        public required string Name { get; init; }
        public bool IsPrimaryKey { get; init; }
        public required string TypeDesc { get; init; }
        public List<(string Column, bool Descending)> Columns { get; } = [];
    }

    private sealed class IndexModel
    {
        public int ObjectId { get; init; }
        public required string SchemaName { get; init; }
        public required string TableName { get; init; }
        public required string Name { get; init; }
        public bool IsUnique { get; init; }
        public int IndexType { get; init; }
        public string? Filter { get; init; }
        public List<(string Column, bool Descending)> Keys { get; } = [];
        public List<string> Included { get; } = [];
    }

    private sealed class ForeignKeyModel
    {
        public int ParentObjectId { get; init; }
        public int ReferencedObjectId { get; init; }
        public required string Name { get; init; }
        public required string SchemaName { get; init; }
        public required string TableName { get; init; }
        public required string ReferencedSchema { get; init; }
        public required string ReferencedTable { get; init; }
        public required string DeleteAction { get; init; }
        public required string UpdateAction { get; init; }
        public List<string> ParentColumns { get; } = [];
        public List<string> ReferencedColumns { get; } = [];
    }

    private interface IScriptObject
    {
        int ObjectId { get; }
        string SchemaName { get; }
        string ObjectName { get; }
    }

    private sealed class ModuleModel : IScriptObject
    {
        public ModuleModel(ModuleRow row)
        {
            ObjectId = row.ObjectId;
            SchemaName = row.SchemaName;
            ObjectName = row.ObjectName;
            ObjectType = row.ObjectType.Trim();
            Definition = row.Definition;
            UsesAnsiNulls = row.UsesAnsiNulls;
            UsesQuotedIdentifier = row.UsesQuotedIdentifier;
        }

        public int ObjectId { get; }
        public string SchemaName { get; }
        public string ObjectName { get; }
        public string ObjectType { get; }
        public string? Definition { get; }
        public bool UsesAnsiNulls { get; }
        public bool UsesQuotedIdentifier { get; }
    }

    private sealed class SynonymModel : IScriptObject
    {
        public SynonymModel(SynonymRow row)
        {
            ObjectId = row.ObjectId;
            SchemaName = row.SchemaName;
            ObjectName = row.ObjectName;
            BaseObjectName = row.BaseObjectName;
        }

        public int ObjectId { get; }
        public string SchemaName { get; }
        public string ObjectName { get; }
        public string BaseObjectName { get; }
    }

    private sealed record OrderedObjects(IReadOnlyList<IScriptObject> Objects, int CycleStart);
}

/// <summary>
/// Limits a SQL Server schema export. A null or empty schema list exports every user schema.
/// </summary>
public sealed record SqlServerSchemaExportOptions
{
    public IReadOnlyCollection<string>? Schemas { get; init; }

    /// <summary>
    /// Azure SQL access token. When set, it is applied to the connection instead of SQL authentication in the connection string.
    /// </summary>
    public string? AccessToken { get; init; }
}
