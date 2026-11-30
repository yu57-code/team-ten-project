-- Execute as postgres on imaging_ai_db. This script only inspects metadata,
-- effective privileges and counts. It does not test business inserts.
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '60s';
SET LOCAL search_path = pg_catalog, pg_temp;

DO $phase8$
DECLARE
    account oid;
    new_names constant text[] := ARRAY[
        'display_name','last_login_at','auth_version','development_admitted','password_initialized'
    ];
    total_columns integer;
    new_columns integer;
    new_select_count integer;
    direct_select_count integer;
    has_check boolean;
    normalized_index oid;
BEGIN

    IF current_database() <> 'imaging_ai_db' OR current_user <> 'postgres'
       OR to_regrole('imaging_ai_user') IS NULL THEN
        RAISE EXCEPTION 'Expected imaging_ai_db, postgres and an existing imaging_ai_user';
    END IF;

    IF EXISTS (
        SELECT 1 FROM (VALUES ('clinical',9,9),('system',8,7)) e(schema_name,tables,sequences)
        WHERE (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
               WHERE n.nspname=e.schema_name AND c.relkind IN ('r','p')) <> e.tables
           OR (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
               WHERE n.nspname=e.schema_name AND c.relkind='S') <> e.sequences
    ) THEN
        RAISE EXCEPTION 'Expected clinical 9 tables/9 sequences and system 8 tables/7 sequences';
    END IF;

    account := to_regclass('system.user_account');
    IF NOT EXISTS (
        SELECT 1 FROM pg_class c WHERE c.oid=account AND c.relkind='r'
          AND pg_get_userbyid(c.relowner)='postgres'
    ) OR EXISTS (SELECT 1 FROM pg_inherits WHERE inhparent=account OR inhrelid=account) THEN
        RAISE EXCEPTION 'Unexpected account table, owner or inheritance';
    END IF;

    IF EXISTS (
        SELECT 1 FROM (VALUES
            ('user_id','bigint',true,'d',NULL::text),
            ('username','character varying(100)',true,'',NULL),
            ('password_hash','text',true,'',NULL),
            ('role_id','bigint',true,'',NULL),
            ('secondary_role_id','bigint',false,'',NULL),
            ('created_at','timestamp with time zone',true,'','CURRENT_TIMESTAMP'),
            ('is_active','boolean',true,'','true'),
            ('email','character varying(254)',false,'',NULL),
            ('email_verified_at','timestamp with time zone',false,'',NULL)
        ) e(name,type_name,required,identity_kind,def)
        LEFT JOIN pg_attribute a ON a.attrelid=account AND a.attname=e.name
            AND a.attnum>0 AND NOT a.attisdropped
        LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
        WHERE a.attnum IS NULL OR format_type(a.atttypid,a.atttypmod)<>e.type_name
           OR a.attnotnull<>e.required OR a.attidentity::text<>e.identity_kind
           OR a.attgenerated<>'' OR pg_get_expr(d.adbin,d.adrelid) IS DISTINCT FROM e.def
           OR NOT has_column_privilege('imaging_ai_user',account,a.attnum,'SELECT')
    ) THEN
        RAISE EXCEPTION 'Phase 7 account columns or their effective SELECT differ';
    END IF;

    IF EXISTS (
        SELECT 1 FROM (VALUES
            ('user_account_pkey','p','PRIMARY KEY (user_id)'),
            ('user_account_username_key','u','UNIQUE (username)'),
            ('fk_user_role','f','FOREIGN KEY (role_id) REFERENCES system.role(role_id)'),
            ('fk_user_secondary_role','f','FOREIGN KEY (secondary_role_id) REFERENCES system.role(role_id)'),
            ('ck_user_account_distinct_roles','c','secondary_role_idISNULLORsecondary_role_id<>role_id'),
            ('ck_user_account_email_nonblank','c',
                $expected$emailISNULLORlengthemail::text>0ANDemail::text!~'[[:space:][:cntrl:]]'::text$expected$),
            ('ck_user_account_email_verified_requires_email','c','email_verified_atISNULLORemailISNOTNULL')
        ) e(name,kind,definition)
        LEFT JOIN pg_constraint k ON k.conrelid=account AND k.conname=e.name
        LEFT JOIN pg_index i ON i.indexrelid=k.conindid
        WHERE k.oid IS NULL OR k.contype::text<>e.kind OR NOT k.convalidated
           OR (CASE WHEN e.kind='c' THEN regexp_replace(pg_get_expr(k.conbin,k.conrelid),'[()[:space:]]','','g')
                    ELSE pg_get_constraintdef(k.oid) END) IS DISTINCT FROM e.definition
           OR (e.kind IN ('p','u','f') AND
               (i.indexrelid IS NULL OR NOT (i.indisunique AND i.indisvalid AND i.indisready AND i.indislive)))
    ) THEN
        RAISE EXCEPTION 'A Phase 7 account constraint or supporting index differs';
    END IF;


    IF EXISTS (
        SELECT 1 FROM (VALUES
            ('system.role','role_pkey','p','PRIMARY KEY (role_id)'),
            ('system.role','role_role_code_key','u','UNIQUE (role_code)'),
            ('system.audit_trail','audit_trail_pkey','p','PRIMARY KEY (audit_id)'),
            ('system.audit_trail','fk_audit_trail_actor_id','f',
                'FOREIGN KEY (actor_id) REFERENCES system.user_account(user_id)'),
            ('system.audit_trail','fk_audit_trail_report_id','f',
                'FOREIGN KEY (report_id) REFERENCES clinical.clinical_report(report_id)'),
            ('clinical.clinical_report','fk_clinical_report_uploaded_by','f',
                'FOREIGN KEY (uploaded_by) REFERENCES system.user_account(user_id)'),
            ('clinical.case_result','fk_case_result_reviewed_by','f',
                'FOREIGN KEY (reviewed_by) REFERENCES system.user_account(user_id)'),
            ('system.exception_queue','fk_exception_queue_assigned_user_id','f',
                'FOREIGN KEY (assigned_user_id) REFERENCES system.user_account(user_id)'),
            ('system.review_record','fk_review_record_reviewer_id','f',
                'FOREIGN KEY (reviewer_id) REFERENCES system.user_account(user_id)')
        ) e(relation,name,kind,definition)
        LEFT JOIN pg_constraint k ON k.conrelid=to_regclass(e.relation) AND k.conname=e.name
        LEFT JOIN pg_index i ON i.indexrelid=k.conindid
        WHERE k.oid IS NULL OR k.contype::text<>e.kind OR NOT k.convalidated
           OR pg_get_constraintdef(k.oid) IS DISTINCT FROM e.definition
           OR i.indexrelid IS NULL OR NOT (i.indisunique AND i.indisvalid AND i.indisready AND i.indislive)
    ) THEN
        RAISE EXCEPTION 'A related primary key, unique constraint or foreign key differs';
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid
        JOIN pg_am am ON am.oid=c.relam
        WHERE i.indrelid=account AND i.indexrelid=to_regclass('system.ux_user_account_email_normalized')
          AND am.amname='btree' AND i.indisunique AND i.indisvalid AND i.indisready AND i.indislive
          AND i.indnatts=1 AND i.indnkeyatts=1 AND i.indkey[0]=0
          AND regexp_replace(pg_get_indexdef(i.indexrelid,1,false),'[()[:space:]]','','g')='loweremail::text'
          AND regexp_replace(pg_get_expr(i.indpred,i.indrelid),'[()[:space:]]','','g')='emailISNOTNULL'
    ) THEN
        RAISE EXCEPTION 'Phase 7 normalized Email index differs or is invalid';
    END IF;

    IF EXISTS (
        SELECT 1 FROM (VALUES ('SELECT'),('INSERT'),('UPDATE'),('DELETE'),('TRUNCATE'),
                             ('REFERENCES'),('TRIGGER'),('MAINTAIN')) p(privilege)
        WHERE has_table_privilege('imaging_ai_user',account,p.privilege)
    ) OR EXISTS (
        SELECT 1 FROM pg_attribute a
        CROSS JOIN (VALUES ('INSERT'),('UPDATE'),('REFERENCES')) p(privilege)
        WHERE a.attrelid=account AND a.attnum>0 AND NOT a.attisdropped
          AND has_column_privilege('imaging_ai_user',account,a.attnum,p.privilege)
    ) OR EXISTS (
        SELECT 1 FROM (VALUES ('INSERT'),('UPDATE'),('DELETE'),('TRUNCATE'),
                             ('REFERENCES'),('TRIGGER'),('MAINTAIN'),('SELECT WITH GRANT OPTION')) p(privilege)
        WHERE has_table_privilege('imaging_ai_user','system.role',p.privilege)
    ) OR EXISTS (
        SELECT 1 FROM pg_attribute a
        CROSS JOIN (VALUES ('INSERT'),('UPDATE'),('REFERENCES'),('SELECT WITH GRANT OPTION')) p(privilege)
        WHERE a.attrelid='system.role'::regclass AND a.attnum>0 AND NOT a.attisdropped
          AND has_column_privilege('imaging_ai_user',a.attrelid,a.attnum,p.privilege)
    ) OR NOT has_table_privilege('imaging_ai_user','system.role','SELECT')
      OR NOT has_schema_privilege('imaging_ai_user','system','USAGE')
      OR NOT has_database_privilege('imaging_ai_user',current_database(),'CONNECT') THEN
        RAISE EXCEPTION 'Effective application account ACL differs from the Phase 7 boundary';
    END IF;

    SELECT count(*), count(*) FILTER (WHERE attname::text=ANY(new_names))
      INTO total_columns, new_columns
    FROM pg_attribute WHERE attrelid=account AND attnum>0 AND NOT attisdropped;
    SELECT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conrelid=account AND conname='ck_user_account_auth_version_positive')
      INTO has_check;
    normalized_index := to_regclass('system.ux_user_account_username_normalized');

    IF normalized_index IS NOT NULL AND EXISTS (
        SELECT 1 FROM pg_index WHERE indexrelid=normalized_index
          AND NOT (indisvalid AND indisready AND indislive)
    ) THEN
        RAISE EXCEPTION 'Normalized Username index is invalid, not ready or not live; review it manually';
    END IF;

    IF total_columns<>14 OR new_columns<>5 OR NOT has_check OR normalized_index IS NULL THEN
        RAISE EXCEPTION 'Phase 8 not complete: total columns %, new columns %, CHECK %, index %',
            total_columns,new_columns,has_check,normalized_index IS NOT NULL;
    END IF;

    IF EXISTS (
        SELECT 1 FROM (VALUES
            ('display_name','character varying(100)',false,NULL::text),
            ('last_login_at','timestamp with time zone',false,NULL),
            ('auth_version','bigint',true,'1'),
            ('development_admitted','boolean',true,'false'),
            ('password_initialized','boolean',true,'false')
        ) e(name,type_name,required,def)
        LEFT JOIN pg_attribute a ON a.attrelid=account AND a.attname=e.name
            AND a.attnum>0 AND NOT a.attisdropped
        LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
        WHERE a.attnum IS NULL OR format_type(a.atttypid,a.atttypmod)<>e.type_name
           OR a.attnotnull<>e.required OR a.attidentity<>'' OR a.attgenerated<>''
           OR (CASE WHEN e.name='auth_version'
                          AND pg_get_expr(d.adbin,d.adrelid) IN ('1::bigint', $one$'1'::bigint$one$)
                    THEN '1' ELSE pg_get_expr(d.adbin,d.adrelid) END) IS DISTINCT FROM e.def
    ) THEN
        RAISE EXCEPTION 'A Phase 8 column has an incompatible type, nullability or default';
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint k WHERE k.conrelid=account
          AND k.conname='ck_user_account_auth_version_positive' AND k.contype='c' AND k.convalidated
          AND regexp_replace(pg_get_expr(k.conbin,k.conrelid),'[()[:space:]]','','g')='auth_version>0'
    ) THEN
        RAISE EXCEPTION 'Phase 8 version CHECK differs or is not validated';
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_index i JOIN pg_class c ON c.oid=i.indexrelid
        JOIN pg_am am ON am.oid=c.relam
        WHERE i.indrelid=account AND i.indexrelid=normalized_index AND am.amname='btree'
          AND i.indisunique AND i.indisvalid AND i.indisready AND i.indislive AND i.indimmediate
          AND i.indnatts=1 AND i.indnkeyatts=1 AND i.indkey[0]=0
          AND i.indpred IS NULL AND i.indcollation[0]='pg_catalog."C"'::regcollation
          AND replace(replace(regexp_replace(pg_get_indexdef(i.indexrelid,1,false),
                  '[()[:space:]]','','g'),'pg_catalog.',''),'::text','')='lowerusernameCOLLATE"C"'
    ) THEN
        RAISE EXCEPTION 'Phase 8 normalized Username index has an incompatible definition';
    END IF;

    SELECT count(*) FILTER (WHERE has_column_privilege('imaging_ai_user', account, a.attnum, 'SELECT')),
           count(*) FILTER (WHERE EXISTS (
               SELECT 1 FROM aclexplode(a.attacl) x
               WHERE x.grantee=to_regrole('imaging_ai_user')
                 AND x.grantor=to_regrole('postgres')
                 AND x.privilege_type='SELECT' AND NOT x.is_grantable
           ))
      INTO new_select_count, direct_select_count
    FROM pg_attribute a
    WHERE a.attrelid=account AND a.attnum>0 AND NOT a.attisdropped
      AND a.attname::text=ANY(new_names);

    IF new_select_count NOT IN (0,5) OR direct_select_count<>new_select_count
       OR EXISTS (
           SELECT 1 FROM pg_attribute a CROSS JOIN LATERAL aclexplode(a.attacl) x
           WHERE a.attrelid=account AND a.attnum>0 AND NOT a.attisdropped
             AND a.attname::text=ANY(new_names)
             AND NOT (x.grantee=to_regrole('imaging_ai_user') AND x.grantor=to_regrole('postgres')
                      AND x.privilege_type='SELECT' AND NOT x.is_grantable)
       ) THEN
        RAISE EXCEPTION 'Phase 8 column SELECT is partial or has an unexpected ACL source or grant option';
    END IF;

    IF EXISTS (
        SELECT 1 FROM system.user_account
        GROUP BY lower(username COLLATE pg_catalog."C") HAVING count(*)>1
    ) THEN
        RAISE EXCEPTION 'Normalized Username duplicate group exists';
    END IF;

    RAISE NOTICE 'Phase 8 structure verified with %',
        CASE new_select_count WHEN 0 THEN 'Phase 8.2 ACL baseline' ELSE 'Phase 8.4 ACL baseline' END;
END;
$phase8$;

SELECT current_database(), current_user, current_setting('transaction_read_only') AS read_only;
SELECT n.nspname, count(*) FILTER (WHERE c.relkind IN ('r','p')) AS tables,
       count(*) FILTER (WHERE c.relkind='S') AS sequences
FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
WHERE n.nspname IN ('clinical','system') AND c.relkind IN ('r','p','S')
GROUP BY n.nspname ORDER BY n.nspname;

SELECT count(*) AS account_count FROM system.user_account;
SELECT count(*) AS username_collision_groups FROM (
    SELECT 1 FROM system.user_account
    GROUP BY lower(username COLLATE pg_catalog."C") HAVING count(*)>1
) duplicates;

SELECT a.attname, format_type(a.atttypid,a.atttypmod) AS column_type, a.attnotnull,
       has_column_privilege('imaging_ai_user',a.attrelid,a.attnum,'SELECT') AS app_select,
       has_column_privilege('imaging_ai_user',a.attrelid,a.attnum,'INSERT') AS app_insert,
       has_column_privilege('imaging_ai_user',a.attrelid,a.attnum,'UPDATE') AS app_update,
       has_column_privilege('imaging_ai_user',a.attrelid,a.attnum,'REFERENCES') AS app_references
FROM pg_attribute a WHERE a.attrelid='system.user_account'::regclass
 AND a.attnum>0 AND NOT a.attisdropped ORDER BY a.attnum;

SELECT c.oid::regclass AS relation,p.privilege,
       has_table_privilege('imaging_ai_user',c.oid,p.privilege) AS effective
FROM pg_class c CROSS JOIN (VALUES ('SELECT'),('INSERT'),('UPDATE'),('DELETE'),('TRUNCATE'),
    ('REFERENCES'),('TRIGGER'),('MAINTAIN')) p(privilege)
WHERE c.oid IN ('system.user_account'::regclass,'system.role'::regclass,'system.audit_trail'::regclass)
ORDER BY 1,2;

SELECT n.nspname, pg_get_userbyid(n.nspowner) AS owner,
       has_schema_privilege('imaging_ai_user',n.oid,'USAGE') AS app_usage,
       has_schema_privilege('imaging_ai_user',n.oid,'CREATE') AS app_create
FROM pg_namespace n WHERE n.nspname IN ('clinical','system','public','imaging_ai') ORDER BY 1;
SELECT has_database_privilege('imaging_ai_user',current_database(),'CONNECT') AS app_connect,
       has_database_privilege('imaging_ai_user',current_database(),'CREATE') AS app_create,
       has_database_privilege('imaging_ai_user',current_database(),'TEMP') AS app_temp;

SELECT c.oid::regclass AS sequence, pg_get_userbyid(c.relowner) AS owner,
       has_sequence_privilege('imaging_ai_user',c.oid,'SELECT') AS app_select,
       has_sequence_privilege('imaging_ai_user',c.oid,'USAGE') AS app_usage,
       has_sequence_privilege('imaging_ai_user',c.oid,'UPDATE') AS app_update
FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
WHERE n.nspname IN ('clinical','system') AND c.relkind='S' ORDER BY 1;
ROLLBACK;
