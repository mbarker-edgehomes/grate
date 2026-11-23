CREATE TABLE IF NOT EXISTS {{SchemaName}}_ObjectDrift(
    script_name nvarchar(255) NOT NULL PRIMARY KEY,
    definition_hash nvarchar(512) NOT NULL
)
