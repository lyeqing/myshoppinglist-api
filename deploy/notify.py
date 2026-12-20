#!/usr/bin/env python3
"""Bounded, database-independent SMTP notifications; no credential/error output."""
from email.message import EmailMessage
from contextlib import closing
import os
from pathlib import Path
import smtplib
import sqlite3
import ssl
import sys
import time

STATE = Path('/var/lib/myshoppinglist/monitor/incidents.sqlite3')
SIGNALS = {'website', 'api', 'database', 'disk', 'memory', 'services', 'certificate', 'backup', 'backup_job', 'monitor_job', 'notification_test', 'integrity', 'recipient', 'windows', 'retention'}

def observe(states, path=STATE, now=None):
    now = time.time() if now is None else now
    if not set(states) <= SIGNALS:
        raise ValueError('Unknown monitoring signal')
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    with closing(sqlite3.connect(path, timeout=10)) as db, db:
        db.execute('CREATE TABLE IF NOT EXISTS incidents (name TEXT PRIMARY KEY, healthy INTEGER NOT NULL, changed REAL NOT NULL)')
        db.execute('CREATE TABLE IF NOT EXISTS outbox (id INTEGER PRIMARY KEY, name TEXT NOT NULL, healthy INTEGER NOT NULL, created REAL NOT NULL, attempts INTEGER NOT NULL DEFAULT 0, due REAL NOT NULL, sent INTEGER NOT NULL DEFAULT 0)')
        db.execute('BEGIN IMMEDIATE')
        for table in ('incidents', 'outbox'):
            if 'severity' not in {r[1] for r in db.execute(f'PRAGMA table_info({table})')}:
                db.execute(f"ALTER TABLE {table} ADD COLUMN severity TEXT NOT NULL DEFAULT 'CRITICAL'")
                db.execute(f"UPDATE {table} SET severity='OK' WHERE healthy=1")
        for name, value in states.items():
            level = ('OK' if value else 'CRITICAL') if isinstance(value, bool) else value
            if level not in ('OK','WARNING','CRITICAL'):
                raise ValueError('Unknown severity')
            healthy = int(level == 'OK')
            old = db.execute('SELECT severity,changed FROM incidents WHERE name=?', (name,)).fetchone()
            repeat = old and not healthy and old[0] == level and now - old[1] >= 86400
            if repeat and db.execute('SELECT 1 FROM outbox WHERE name=? AND sent=0', (name,)).fetchone():
                continue
            if (old is None and not healthy) or (old and old[0] != level) or repeat:
                # A flapping signal must not generate unbounded queued mail while SMTP is down.
                queued = db.execute('SELECT count(*) FROM outbox WHERE name=? AND sent=0', (name,)).fetchone()[0]
                if queued >= 20:
                    # Keep the opening signal and latest observed state, in that order.
                    db.execute('DELETE FROM outbox WHERE name=? AND sent=0 AND id!=(SELECT min(id) FROM outbox WHERE name=? AND sent=0)', (name, name))
                db.execute('INSERT INTO outbox(name,healthy,created,due,severity) VALUES(?,?,?,?,?)', (name, healthy, now, now, level))
            if not old or old[0] != level or repeat:
                db.execute('INSERT OR REPLACE INTO incidents(name,healthy,changed,severity) VALUES(?,?,?,?)', (name, healthy, now, level))
        db.execute('DELETE FROM outbox WHERE sent=1 AND created<?', (now - 30 * 86400,))

def smtp_send(name, healthy, level='CRITICAL'):
    if name not in SIGNALS:
        raise ValueError('Unknown monitoring signal')
    host, user, password = (os.environ.get('MSL_SMTP_' + key, '') for key in ('HOST', 'USERNAME', 'PASSWORD'))
    if not host or not user or not password:
        raise ValueError('SMTP not configured')
    message = EmailMessage()
    message['From'], message['To'] = 'noreply@myshoppinglist.win', 'dev@myshoppinglist.win'
    state = 'RECOVERED' if healthy else level
    if name == 'notification_test':
        state = 'TEST ' + state
    message['Subject'] = f'MyShoppingList VPS: {name} {state}'
    message.set_content(f'Signal: {name}\nState: {state}\nCheck the protected production runbook and current host state.\nNo customer data is included.\n' + ('This is an explicitly requested preparation test.\n' if name == 'notification_test' else ''))
    with smtplib.SMTP(host, 587, timeout=15) as smtp:
        smtp.ehlo()
        smtp.starttls(context=ssl.create_default_context())
        smtp.ehlo()
        smtp.login(user, password)
        smtp.send_message(message)

def deliver(path=STATE, sender=smtp_send, now=None):
    now = time.time() if now is None else now
    with closing(sqlite3.connect(path, timeout=10)) as db, db:
        for _ in range(5):
            db.execute('BEGIN IMMEDIATE')
            # Preserve transition order per signal, including during SMTP outages.
            row = db.execute('SELECT o.id,o.name,o.healthy,o.attempts,o.severity FROM outbox o WHERE o.sent=0 AND o.due<=? AND NOT EXISTS (SELECT 1 FROM outbox earlier WHERE earlier.name=o.name AND earlier.id<o.id AND earlier.sent=0) ORDER BY o.id LIMIT 1', (now,)).fetchone()
            if row is None:
                db.commit()
                break
            ident, name, healthy, attempts, level = row
            db.execute('UPDATE outbox SET attempts=attempts+1,due=? WHERE id=?', (now + 900, ident))
            db.commit()
            try:
                if level == 'WARNING':
                    sender(name, False, level)
                else:
                    sender(name, bool(healthy))
            except Exception:
                continue
            db.execute('UPDATE outbox SET sent=1 WHERE id=?', (ident,))
            db.commit()
        pending = db.execute('SELECT count(*) FROM outbox WHERE sent=0').fetchone()[0]
    return pending == 0

def main():
    os.umask(0o077)
    if sys.argv[1:] == ['--test']:
        smtp_send('notification_test', False)
        print('Preparation test accepted by SMTP; inbox receipt must be confirmed separately.')
        return 0
    if len(sys.argv) == 3 and sys.argv[1] == '--failed-unit':
        signals = {'myshoppinglist-backup.service': 'backup_job', 'myshoppinglist-monitor.service': 'monitor_job'}
        observe({signals[sys.argv[2]]: False})
    elif sys.argv[1:]:
        raise ValueError('Invalid notification invocation')
    return 0 if deliver() else 1

if __name__ == '__main__':
    try:
        sys.exit(main())
    except Exception:
        raise SystemExit('Notification failed; no secrets logged. Check protected SMTP configuration/state.')
