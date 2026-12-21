#!/usr/bin/env python3
"""Aggregate-only catalog inventory. No schema names or table contents are emitted."""
import json
import re
import subprocess

def query(db, sql):
    if db != 'MyShoppingList' and not re.fullmatch('msl_refresh_rehearsal_[0-9]{14}', db):
        raise ValueError('Unexpected database')
    result = subprocess.run(['sudo','-n','-u','postgres','psql','-XqAtw','-v','ON_ERROR_STOP=1','-d',db],
        input="BEGIN READ ONLY; SET LOCAL statement_timeout='20s';\n"+sql+"\nROLLBACK;",
        capture_output=True,text=True,timeout=45,check=True)
    return [json.loads(line) for line in result.stdout.splitlines()]

def rehearsal():
    names = query('MyShoppingList', "SELECT to_json(datname) FROM pg_database WHERE datname ~ '^msl_refresh_rehearsal_[0-9]{14}$';")
    if len(names) != 1:
        raise ValueError('Expected one reviewed rehearsal')
    return names[0]

INVENTORY = r"""
SELECT json_build_object('owner',datdba::regrole,'size',pg_database_size(datname),
  'other_clients',(SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid()),
  'grants',(SELECT json_agg(json_build_object('public',grantee=0,'privilege',privilege_type))
           FROM aclexplode(coalesce(datacl,acldefault('d',datdba)))),
  'connections',(SELECT count(*) FROM pg_roles WHERE rolcanlogin AND has_database_privilege(oid,current_database(),'CONNECT')),
  'prepared',(SELECT count(*) FROM pg_prepared_xacts WHERE database=current_database()),
  'slots',(SELECT count(*) FROM pg_replication_slots WHERE database=current_database()),
  'subscriptions',(SELECT count(*) FROM pg_subscription WHERE subdbid=d.oid),
  'publications',(SELECT count(*) FROM pg_publication),
  'migration_count',(SELECT count(*) FROM public."__EFMigrationsHistory"))
FROM pg_database d WHERE datname=current_database();

WITH test AS (SELECT oid,nspname,nspowner FROM pg_namespace WHERE nspname ~ '^codex_test_[a-f0-9]{32}$'),
rels AS (SELECT c.* FROM pg_class c JOIN test t ON t.oid=c.relnamespace),
edges AS (
 SELECT d.classid,d.objid,d.objsubid,d.refclassid,d.refobjid,d.refobjsubid
 FROM pg_depend d
 WHERE (d.refclassid='pg_class'::regclass AND d.refobjid IN (SELECT oid FROM rels))
    OR (d.refclassid='pg_namespace'::regclass AND d.refobjid IN (SELECT oid FROM test)))
SELECT json_build_object(
 'schemas',(SELECT count(*) FROM test),
 'owners',(SELECT json_agg(DISTINCT nspowner::regrole) FROM test),
 'tables',(SELECT count(*) FROM rels WHERE relkind IN ('r','p')),
 'sequences',(SELECT count(*) FROM rels WHERE relkind='S'),
 'views',(SELECT count(*) FROM rels WHERE relkind IN ('v','m')),
 'user_triggers',(SELECT count(*) FROM pg_trigger WHERE NOT tgisinternal AND tgrelid IN (SELECT oid FROM rels)),
 'functions',(SELECT count(*) FROM pg_proc WHERE pronamespace IN (SELECT oid FROM test)),
 'external_references',(SELECT count(*) FROM edges e CROSS JOIN LATERAL pg_identify_object(e.classid,e.objid,e.objsubid) o
                        WHERE o.schema IS NOT NULL AND o.schema NOT IN (SELECT nspname FROM test) AND o.schema !~ '^pg_'),
 'external_views',(SELECT count(*) FROM edges e JOIN pg_rewrite r ON e.classid='pg_rewrite'::regclass AND r.oid=e.objid
                   WHERE r.ev_class NOT IN (SELECT oid FROM rels)),
 'cross_foreign_keys',(SELECT count(*) FROM pg_constraint WHERE contype='f' AND
                      (conrelid IN (SELECT oid FROM rels)) <> (confrelid IN (SELECT oid FROM rels))),
 'function_text_hits',(SELECT count(*) FROM pg_proc WHERE prosrc LIKE '%codex_test_%'),
 'role_settings',(SELECT count(*) FROM pg_db_role_setting WHERE setdatabase IN (0,(SELECT oid FROM pg_database WHERE datname=current_database()))
                   AND array_to_string(setconfig,',') LIKE '%codex_test_%'),
 'modified_since_stats_reset',(SELECT count(*) FROM pg_stat_user_tables WHERE relid IN (SELECT oid FROM rels)
                               AND n_tup_ins+n_tup_upd+n_tup_del>0),
 'runtime_usage',(SELECT count(*) FROM test WHERE has_schema_privilege('msl_runtime',oid,'USAGE')));
"""
if __name__ == '__main__':
    for db in ('MyShoppingList', rehearsal()):
        print('primary' if db == 'MyShoppingList' else 'rehearsal',json.dumps(query(db, INVENTORY)))
