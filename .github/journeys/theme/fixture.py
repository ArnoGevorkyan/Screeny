import sqlite3
import sys
from contextlib import closing
from datetime import date, datetime, timedelta


visits = [
    (0, "JourneyEdit", 1, 1260),
    (0, "JourneyWeb", 2, 420),
    (0, "JourneyEdit", 3, 600),
    (0, "JourneyWeb", 4, 3),
    (0, "JourneyOther", 6, 600),
    (1, "JourneyRead", 0, 18 * 3600 + 23 * 60 + 17),
    (1, "JourneyEdit", 19, 2100),
    (3, "JourneyEdit", 10, 2700),
    (6, "JourneyWeb", 9, 1500),
]

today = date.today()
with closing(sqlite3.connect(sys.argv[1])) as db, db:
    db.execute("""CREATE TABLE app_usage (
        id INTEGER PRIMARY KEY AUTOINCREMENT, date TEXT NOT NULL, process_name TEXT NOT NULL,
        app_name TEXT, start_time TEXT NOT NULL, end_time TEXT, duration INTEGER,
        is_focused INTEGER DEFAULT 0, last_updated TEXT)""")
    for days_ago, process, hour, seconds in visits:
        day = today - timedelta(days=days_ago)
        start = datetime.combine(day, datetime.min.time()).replace(hour=hour)
        end = start + timedelta(seconds=seconds)
        db.execute("""INSERT INTO app_usage
            (date, process_name, app_name, start_time, end_time, duration, is_focused, last_updated)
            VALUES (?, ?, ?, ?, ?, ?, 0, ?)""",
            (str(day), process, process, start.isoformat(), end.isoformat(), seconds * 1000, end.isoformat()))
    db.execute("PRAGMA user_version = 2")
