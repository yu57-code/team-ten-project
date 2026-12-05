-- If the update is still open, issue ROLLBACK by itself on that original
-- connection. Do not run this diagnostic in the open update transaction.
-- After COMMIT, run this read-only diagnostic in a fresh Query Tool.
-- A clean diagnostic still requires an application/deployment dependency review
-- and separate approval for a hand-written recovery. There is no automatic DROP.
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '60s';
SET LOCAL search_path = pg_catalog, pg_temp;
SELECT 1 / ((current_database()='imaging_ai_db' AND current_user='postgres'
              AND current_setting('transaction_read_only')='on')::integer) AS expected_target;

SELECT a.attname, format_type(a.atttypid,a.atttypmod) AS column_type
FROM pg_attribute a WHERE a.attrelid='system.user_account'::regclass
 AND a.attnum>0 AND NOT a.attisdropped AND a.attname IN (
 'display_name','last_login_at','auth_version','development_admitted','password_initialized')
ORDER BY a.attnum;

-- to_jsonb permits this read even if only some Phase 8 columns exist.
-- Only the five Phase 8 fields are projected, and only counts are emitted.
WITH flags AS (
    SELECT row_data->'display_name' AS display_name,
           row_data->'last_login_at' AS last_login_at,
           row_data->'auth_version' AS auth_version,
           row_data->'development_admitted' AS development_admitted,
           row_data->'password_initialized' AS password_initialized
    FROM system.user_account u CROSS JOIN LATERAL (SELECT to_jsonb(u) AS row_data) j
)
SELECT count(*) AS account_count,
       count(*) FILTER (WHERE display_name IS DISTINCT FROM 'null'::jsonb
                         OR last_login_at IS DISTINCT FROM 'null'::jsonb
                         OR auth_version IS DISTINCT FROM '1'::jsonb
                         OR development_admitted IS DISTINCT FROM 'false'::jsonb
                         OR password_initialized IS DISTINCT FROM 'false'::jsonb)
          AS accounts_with_non_default_or_missing_fields
FROM flags;

WITH account_columns AS (
    SELECT a.attrelid,a.attnum FROM pg_attribute a
    WHERE a.attrelid='system.user_account'::regclass AND a.attnum>0 AND NOT a.attisdropped
      AND a.attname IN ('display_name','last_login_at','auth_version','development_admitted','password_initialized')
)
SELECT d.deptype,pg_describe_object(d.classid,d.objid,d.objsubid) AS dependent,
       pg_describe_object(d.refclassid,d.refobjid,d.refobjsubid) AS referenced
FROM pg_depend d WHERE d.refclassid='pg_class'::regclass AND (
    EXISTS (SELECT 1 FROM account_columns a WHERE a.attrelid=d.refobjid AND a.attnum=d.refobjsubid)
    OR d.refobjid=to_regclass('system.ux_user_account_username_normalized')
    OR (d.refobjid='system.user_account'::regclass AND d.refobjsubid=0)
) ORDER BY dependent,referenced;
SELECT p.oid::regprocedure AS potential_routine
FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
WHERE n.nspname NOT IN ('pg_catalog','information_schema') AND p.prokind IN ('f','p')
 AND lower(p.prosrc) ~ '(display_name|last_login_at|auth_version|development_admitted|password_initialized|ux_user_account_username_normalized)'
ORDER BY 1;

SELECT 'STOP: committed changes require separate approval and a reviewed recovery plan' AS decision;
ROLLBACK;
