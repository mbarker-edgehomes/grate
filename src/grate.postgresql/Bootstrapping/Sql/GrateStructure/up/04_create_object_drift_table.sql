CREATE TABLE IF NOT EXISTS "{{SchemaName}}"."ObjectDrift"(
    script_name varchar(255) NOT NULL,
    definition_hash varchar(512) NOT NULL,
    CONSTRAINT PK_ObjectDrift PRIMARY KEY (script_name)
);
