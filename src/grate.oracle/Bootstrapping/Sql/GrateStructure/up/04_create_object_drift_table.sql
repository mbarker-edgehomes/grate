DECLARE
    table_exists EXCEPTION;
    PRAGMA EXCEPTION_INIT (table_exists, -955);
BEGIN
    EXECUTE IMMEDIATE 'CREATE TABLE {{SchemaName}}_ObjectDrift (
        script_name VARCHAR2(255) NOT NULL PRIMARY KEY,
        definition_hash VARCHAR2(512) NOT NULL
    )';
EXCEPTION
    WHEN table_exists THEN NULL;
END;
