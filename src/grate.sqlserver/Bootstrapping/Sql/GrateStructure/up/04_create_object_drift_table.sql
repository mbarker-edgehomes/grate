IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID(N'{{SchemaName}}.ObjectDrift') AND type in (N'U'))
    CREATE TABLE {{SchemaName}}.ObjectDrift(
        script_name nvarchar(255) NOT NULL,
        definition_hash nvarchar(512) NOT NULL,
        CONSTRAINT PK_ObjectDrift PRIMARY KEY CLUSTERED (script_name)
    )
