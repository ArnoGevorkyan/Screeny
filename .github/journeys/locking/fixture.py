import hashlib
import json
import sqlite3
import sys
from contextlib import closing
from datetime import date
from pathlib import Path

mode, path = sys.argv[1:]
path = Path(path)
if mode == "seed":
    with closing(sqlite3.connect(path)) as db, db:
        day = date.today().isoformat()
        start, end = f"{day}T00:10:00", f"{day}T00:20:00"
        db.execute("""CREATE TABLE app_usage (
            id INTEGER PRIMARY KEY AUTOINCREMENT, date TEXT NOT NULL, process_name TEXT NOT NULL,
            app_name TEXT, start_time TEXT NOT NULL, end_time TEXT, duration INTEGER,
            is_focused INTEGER DEFAULT 0, last_updated TEXT)""")
        db.execute("INSERT INTO app_usage VALUES (1, ?, 'JourneySeed', 'Journey Seed', ?, ?, 600000, 0, ?)",
                   (day, start, end, end))
        db.execute("PRAGMA user_version = 2")
elif mode == "hold":
    with closing(sqlite3.connect(path, timeout=8, isolation_level=None)) as db:
        db.execute("BEGIN IMMEDIATE")
        print("HOLD reserved", flush=True)
        sys.stdin.readline()
        db.execute("ROLLBACK")
elif mode == "refuse":
    with closing(sqlite3.connect(path)) as db, db:
        db.execute("""CREATE TRIGGER refuse_synthetic_visit BEFORE INSERT ON app_usage
                      BEGIN SELECT RAISE(ABORT, 'synthetic save refusal'); END""")
elif mode == "allow":
    with closing(sqlite3.connect(path)) as db, db:
        db.execute("DROP TRIGGER refuse_synthetic_visit")
elif mode == "snapshot":
    with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True, timeout=3)) as db:
        rows = db.execute("SELECT * FROM app_usage ORDER BY id").fetchall()
        visits = db.execute("""SELECT end_time > start_time AND duration >= 5000 AND duration < 30000 AND is_focused = 0
            FROM app_usage WHERE process_name COLLATE NOCASE = 'Probe'""").fetchall()
        print(json.dumps(dict(Rows=len(rows), Hash=hashlib.sha256(json.dumps(rows).encode()).hexdigest(),
                              Seeds=sum(row[2] == "JourneySeed" and row[6] == 600000 for row in rows),
                              Visits=len(visits), Finished=sum(row == (1,) for row in visits),
                              Integrity=db.execute("PRAGMA integrity_check(1)").fetchone()[0])))
else:
    raise ValueError(f"Expected seed, hold, refuse, allow or snapshot, found {mode}")
