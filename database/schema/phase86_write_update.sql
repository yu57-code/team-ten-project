-- Derived structural baseline from phase84_select_update.sql.
-- Execute as postgres on imaging_ai_db.
-- Verify notices, then run COMMIT or ROLLBACK separately in this session.
BEGIN;
SET LOCAL idle_in_transaction_session_timeout = '5min';
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '60s';
SET LOCAL search_path = pg_catalog, pg_temp;
DO $phase86$
DECLARE
    account oid;
    app_role oid := to_regrole('imaging_ai_user');
    owner_role oid := to_regrole('postgres');
    direct_updates integer;
    new_names constant text[] := ARRAY[
        'display_name','last_login_at','auth_version','development_admitted','password_initialized'
    ];
    total_columns integer;
    new_columns integer;
    has_check boolean;
    normalized_index oid;
BEGIN
    IF current_database()<>'imaging_ai_db' OR current_user<>'postgres'
       OR session_user<>'postgres' OR app_role IS NULL THEN
        RAISE EXCEPTION 'Expected imaging_ai_db, postgres and imaging_ai_user';
    END IF;
    LOCK TABLE system.user_account IN SHARE ROW EXCLUSIVE MODE;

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

    IF EXISTS (
        SELECT 1 FROM pg_roles WHERE oid=app_role
          AND (rolsuper OR rolbypassrls OR rolcreaterole OR rolcreatedb OR rolreplication)
    ) OR EXISTS (SELECT 1 FROM pg_auth_members WHERE member=app_role)
      OR NOT has_database_privilege(app_role,current_database(),'CONNECT')
      OR NOT has_schema_privilege(app_role,'system','USAGE')
      OR has_schema_privilege(app_role,'system','CREATE')
      OR NOT has_table_privilege(app_role,'system.role','SELECT')
      OR has_table_privilege(app_role,'system.role','SELECT WITH GRANT OPTION')
      OR has_table_privilege(app_role,'system.role','DELETE, TRUNCATE, TRIGGER, MAINTAIN')
      OR has_any_column_privilege(app_role,'system.role','INSERT, UPDATE, REFERENCES')
      OR EXISTS (
          SELECT 1 FROM (VALUES ('SELECT'),('INSERT'),('UPDATE'),('DELETE'),
                               ('REFERENCES'),('TRIGGER'),('MAINTAIN')) p(privilege)
          WHERE NOT has_table_privilege(app_role,'system.audit_trail',p.privilege)
      ) OR has_table_privilege(app_role,'system.audit_trail','TRUNCATE')
      OR EXISTS (
          SELECT 1 FROM (VALUES ('system.user_account_user_id_seq'),
                                ('system.role_role_id_seq'),
                                ('system.audit_trail_audit_id_seq')) s(name)
          CROSS JOIN (VALUES ('SELECT'),('USAGE'),('UPDATE')) p(privilege)
          WHERE to_regclass(s.name) IS NULL
             OR NOT has_sequence_privilege(app_role,to_regclass(s.name),p.privilege)
      ) THEN
        RAISE EXCEPTION 'Unexpected application role or dependency privileges';
    END IF;

    IF EXISTS (
        SELECT 1 FROM (VALUES ('system.user_account'),('system.role'),('system.audit_trail')) e(name)
        LEFT JOIN pg_class c ON c.oid=to_regclass(e.name)
        WHERE c.oid IS NULL OR c.relowner<>owner_role OR c.relkind<>'r'
          OR c.relrowsecurity OR c.relforcerowsecurity
    ) OR NOT EXISTS (
        SELECT 1 FROM pg_attribute a WHERE a.attrelid='system.audit_trail'::regclass
          AND a.attname='report_id' AND NOT a.attnotnull AND NOT a.attisdropped
    ) OR EXISTS (
        SELECT 1 FROM pg_trigger WHERE tgrelid IN (account,'system.audit_trail'::regclass)
          AND NOT tgisinternal AND tgenabled<>'D'
    ) OR EXISTS (
        SELECT 1 FROM pg_rewrite WHERE ev_class IN (account,'system.audit_trail'::regclass)
    ) THEN
        RAISE EXCEPTION 'Unexpected ownership, RLS, triggers, rules or audit report_id';
    END IF;


    -- Run the identical ACL assertion both before and after the proposed change.
    FOR pass IN 1..2 LOOP
        SELECT count(*) INTO direct_updates
        FROM pg_attribute a CROSS JOIN LATERAL aclexplode(a.attacl) x
        WHERE a.attrelid=account AND a.attname='display_name'
          AND x.grantee=app_role AND x.grantor=owner_role
          AND x.privilege_type='UPDATE' AND NOT x.is_grantable;

        IF EXISTS (
            SELECT 1 FROM aclexplode(coalesce(
                (SELECT relacl FROM pg_class WHERE oid=account), acldefault('r',owner_role)
            )) x WHERE x.grantee<>owner_role
        ) OR EXISTS (
            SELECT 1 FROM pg_attribute a CROSS JOIN LATERAL aclexplode(a.attacl) x
            WHERE a.attrelid=account AND a.attnum>0 AND NOT a.attisdropped AND NOT (
                x.grantee=app_role AND x.grantor=owner_role AND NOT x.is_grantable
                AND (x.privilege_type='SELECT' OR (x.privilege_type='UPDATE' AND a.attname='display_name'))
            )
        ) OR EXISTS (
            SELECT 1 FROM pg_attribute a
            WHERE a.attrelid=account AND a.attnum>0 AND NOT a.attisdropped
              AND (NOT EXISTS (
                  SELECT 1 FROM aclexplode(a.attacl) x
                  WHERE x.grantee=app_role AND x.grantor=owner_role
                    AND x.privilege_type='SELECT' AND NOT x.is_grantable
              ) OR NOT has_column_privilege(app_role,account,a.attnum,'SELECT')
                OR has_column_privilege(app_role,account,a.attnum,'SELECT WITH GRANT OPTION')
                OR has_column_privilege(app_role,account,a.attnum,'INSERT')
                OR has_column_privilege(app_role,account,a.attnum,'REFERENCES')
                OR has_column_privilege(app_role,account,a.attnum,'UPDATE WITH GRANT OPTION')
                OR has_column_privilege(app_role,account,a.attnum,'UPDATE')
                    IS DISTINCT FROM (a.attname='display_name' AND direct_updates=1))
        ) OR EXISTS (
            SELECT 1 FROM (VALUES ('SELECT'),('INSERT'),('UPDATE'),('DELETE'),('TRUNCATE'),
                                 ('REFERENCES'),('TRIGGER'),('MAINTAIN')) p(privilege)
            WHERE has_table_privilege(app_role,account,p.privilege)
        ) THEN
            RAISE EXCEPTION 'Unexpected user_account ACL or grant source';
        END IF;


        IF pass=1 AND direct_updates=0 THEN
            GRANT UPDATE (display_name) ON TABLE system.user_account TO imaging_ai_user;
            RAISE NOTICE 'Phase 8.6: column grant applied in the open transaction';
        ELSIF pass=1 THEN
            RAISE NOTICE 'Phase 8.6: exact column grant already present';
        ELSIF direct_updates<>1 THEN
            RAISE EXCEPTION 'Phase 8.6: post-grant verification failed';
        END IF;
    END LOOP;
    RAISE NOTICE 'Phase 8.6 verified; manually COMMIT or ROLLBACK in this session';
END;
$phase86$;
