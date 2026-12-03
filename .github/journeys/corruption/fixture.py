import hashlib
import sqlite3
import sys
from contextlib import closing
from datetime import datetime, timedelta
from pathlib import Path


def seed(path):
    with closing(sqlite3.connect(path)) as db, db:
        db.executescript("""CREATE TABLE app_usage (
            id INTEGER PRIMARY KEY AUTOINCREMENT, date TEXT NOT NULL, process_name TEXT NOT NULL,
            app_name TEXT, start_time TEXT NOT NULL, end_time TEXT, duration INTEGER,
            is_focused INTEGER DEFAULT 0, last_updated TEXT);
            CREATE INDEX idx_app_usage_date ON app_usage(date);
            CREATE INDEX idx_app_usage_process_name ON app_usage(process_name);
            CREATE UNIQUE INDEX idx_app_usage_finalized_slice_unique
                ON app_usage(date, process_name, start_time, end_time) WHERE end_time IS NOT NULL;
            CREATE VIEW vw_daily_app_usage AS SELECT date, process_name, SUM(duration) AS total_duration_ms
                FROM app_usage GROUP BY date, process_name;
            PRAGMA user_version=2;""")
        day = datetime(2026, 5, 20, 9)
        for i in range(2000):
            start = day + timedelta(seconds=i * 20)
            end = start + timedelta(seconds=10)
            db.execute("INSERT INTO app_usage(date,process_name,app_name,start_time,end_time,duration,is_focused,last_updated) VALUES(?,?,?,?,?,10000,0,?)",
                       (start.date().isoformat(), f"App{i % 7}", "Synthetic", start.isoformat(), end.isoformat(), end.isoformat()))
        db.commit()
        assert db.execute("SELECT count(*) FROM app_usage").fetchone()[0] == 2000
        assert db.execute("PRAGMA integrity_check").fetchone()[0] == "ok"
    original = path.read_bytes()
    page_size = int.from_bytes(original[16:18], "big")
    if page_size == 1:
        page_size = 65536
    assert len(original) >= page_size
    damaged = False
    readable = 0
    for offset in range(max(0, page_size - 2048), page_size - 63, 64):
        damaged = False
        readable = 0
        data = bytearray(original)
        for i in range(64):
            data[len(data) - page_size + offset + i] ^= 0x5A
        path.write_bytes(data)
        try:
            with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
                readable = db.execute("SELECT count(*) FROM app_usage NOT INDEXED WHERE id < 1500").fetchone()[0]
                try:
                    damaged = db.execute("PRAGMA integrity_check").fetchone()[0] != "ok"
                except sqlite3.DatabaseError:
                    damaged = True
                if damaged and readable > 0:
                    break
        except sqlite3.DatabaseError:
            continue
    assert damaged and readable > 0, "could not produce a damaged page with readable rows"
    print(f"FIXTURE damaged=true readableRows={readable} sha256={hashlib.sha256(path.read_bytes()).hexdigest()}")


if __name__ == "__main__":
    seed(Path(sys.argv[1]))
