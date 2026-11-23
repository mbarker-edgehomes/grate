DECLARE
    table_exists EXCEPTION;
    PRAGMA EXCEPTION_INIT (table_exists, -955);
BEGIN
    EXECUTE IMMEDIATE 'CREATE TABLE {{SchemaName}}_ObjectDrift (
        script_name VARCHAR2(255) NOT NULL,
        definition_hash VARCHAR2(512) NOT NULL,
        CONSTRAINT PK_ObjectDrift PRIMARY KEY (script_name)
    )';
EXCEPTION
    WHEN table_exists THEN NULL;
END;
