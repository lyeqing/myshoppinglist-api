#!/usr/bin/env python3
"""Read-only counts and identifiers for a protected operator session."""
import json
from pathlib import Path
import subprocess
import importlib.util
spec = importlib.util.spec_from_file_location('backup_format', Path(__file__).with_name('backup-format.py'))
fmt = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fmt)

def inventory(root):
    sets = fmt.timestamps(root)
    for stamp in sets:
        fmt.validate(root, stamp)
    history = fmt.verify_history(root) if (root/'history').exists() else {}
    return dict(history_packages=len(history),legacy=[s for s in sets if (root/'sets'/s/'manifest.json').exists()],
                encrypted=[s for s in sets if (root/'sets'/s/'backup.p7m').exists()],
                standalone=[p.name for p in root.glob('*.dump')],
                exports=len(list((root/'exports').glob('*.p7m'))),
                setup=[p.name for p in root.with_name('myshoppinglist-setup').iterdir()],
                references={k:sorted(p.readlink().name for p in (root/k).iterdir())
                            for k in ('daily','weekly')})

if __name__ == '__main__':
    result = inventory(fmt.ROOT)
    sql = """SELECT json_build_object('size',pg_database_size(datname),
               'clients',(SELECT count(*) FROM pg_stat_activity WHERE datname=d.datname),
               'login_roles',(SELECT count(*) FROM pg_roles WHERE rolcanlogin AND has_database_privilege(oid,d.datname,'CONNECT')),
               'slots',(SELECT count(*) FROM pg_replication_slots WHERE database=d.datname),
               'prepared',(SELECT count(*) FROM pg_prepared_xacts WHERE database=d.datname))
             FROM pg_database d WHERE datname ~ '^msl_refresh_rehearsal_[0-9]{14}$' ORDER BY datname DESC LIMIT 1"""
    result['historical_rehearsal'] = json.loads(subprocess.check_output(
        ['sudo','-n','-u','postgres','psql','-XAtd','postgres','-c',sql],timeout=15) or b'null')
    print(json.dumps(result,sort_keys=True))
