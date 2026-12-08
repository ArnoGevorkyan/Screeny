import json
import sqlite3
import sys
from contextlib import closing
from datetime import date, datetime, timedelta
from pathlib import Path

BROWSER = ("Journey Browser — International Research and Translation Workspace — "
           "Regional Publications, Reference Collections and Accessibility Review")

VISITS = [
    (0, "JourneyEdit", "Journey Editor", "01:00", 1260.0006),
    (0, "JourneyWeb", BROWSER, "02:00", 420),
    (0, "JourneyEdit", "Journey Editor", "03:00", 599.9994),
    (0, "JourneyWeb", BROWSER, "04:00", 3),
    (0, "JourneyOpen", "Journey Open", "05:00", None),
    (0, "IdleWorkshop", "Idle Workshop", "05:10", 7),
    (0, "Idle / Away", "Idle / Away", "06:00", 8 * 3600),
    (1, "JourneyRead", "Journey Reader — International Publications, Research and Translation Studio — "
        "多言語の新聞と雑誌のアーカイブ — Sammlung historischer Veröffentlichungen und Übersetzungen — "
        "Bibliothèque des éditions régionales et des documents de référence", "00:10", 18 * 3600 + 23 * 60 + 17),
    (1, "JourneyEdit", "Journey Editor", "19:00", 2100),
    (1, "iDLeRPG", "Idle RPG", "20:00", 7),
    (1, "Idle / Away", "Idle / Away", "21:10", 1800),
    (1, "iDlE / aWaY", "Idle / Away", "20:20", 6),
    (2, "Idle / Away", "Idle / Away", "09:00", 120),
    (3, "JourneyEdit", "Journey Editor", "10:00", 2700),
    (6, "JourneyWeb", BROWSER, "09:00", 1500),
    (7, "JourneyMail", "Journey Mail", "09:00", 3300),
    (29, "JourneyThirty", "Journey Thirtieth", "09:00", 780),
    (32, "JourneyOld", "Journey Old", "09:00", 9000),
    (-1, "JourneyFuture", "Journey Future", "09:00", 7200),
]
TICKS_PER_SECOND = 10_000_000
SUM_TICKS = "sum(cast(round(duration * 10000) as integer))"


def seed(db):
    db.parent.mkdir(exist_ok=False)
    today = date.today()
    rows = []
    for days_ago, process, name, time, seconds in VISITS:
        day = today - timedelta(days=days_ago)
        start = datetime.fromisoformat(f"{day}T{time}")
        end = None if seconds is None else start + timedelta(seconds=seconds)
        rows.append((str(day), process, name, start.isoformat(), end and end.isoformat(),
                     60000 if seconds is None else round(seconds * TICKS_PER_SECOND) / 10000,
                     int(end is None), (end or start).isoformat()))
    with closing(sqlite3.connect(db)) as connection, connection:
        connection.execute("""CREATE TABLE app_usage (
            id INTEGER PRIMARY KEY AUTOINCREMENT, date TEXT NOT NULL, process_name TEXT NOT NULL,
            app_name TEXT, start_time TEXT NOT NULL, end_time TEXT, duration INTEGER,
            is_focused INTEGER DEFAULT 0, last_updated TEXT)""")
        connection.executemany("""INSERT INTO app_usage
            (date, process_name, app_name, start_time, end_time, duration, is_focused, last_updated)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?)""", rows)
        connection.execute("PRAGMA user_version = 2")
    print(f"Seeded {len(rows)} synthetic visits for local date {today}")


def reports(db):
    today = date.today()
    yesterday = today - timedelta(days=1)
    selections = [
        ("Today", today, today, False),
        ("Yesterday", yesterday, yesterday, False),
        ("Last 7 days", today - timedelta(days=6), today, True),
        ("This month", today.replace(day=1), today, True),
        ("Last 30 days", today - timedelta(days=29), today, True),
        ("Last 7 days first day", today - timedelta(days=6), today - timedelta(days=6), False),
        ("Last 30 days first day", today - timedelta(days=29), today - timedelta(days=29), False),
    ]
    with closing(sqlite3.connect(db.resolve().as_uri() + "?mode=ro", uri=True)) as connection:
        for label, start, end, ranked in selections:
            where = "WHERE end_time IS NOT NULL AND date BETWEEN ? AND ? AND process_name COLLATE NOCASE != 'Screeny'"
            active = f"{where} AND process_name COLLATE NOCASE != 'Idle / Away'"
            bounds = (str(start), str(end))
            total, days = connection.execute(f"SELECT {SUM_TICKS}, count(DISTINCT date) FROM app_usage {active}", bounds).fetchone()
            idle, = connection.execute(f"""SELECT coalesce({SUM_TICKS}, 0) FROM app_usage {where}
                AND process_name COLLATE NOCASE = 'Idle / Away'""", bounds).fetchone()
            apps = connection.execute(f"""SELECT coalesce(app_name, process_name), {SUM_TICKS} AS ticks
                FROM app_usage {where} GROUP BY process_name COLLATE NOCASE
                HAVING ticks >= ? ORDER BY ticks DESC, process_name COLLATE NOCASE""",
                (*bounds, 5 * TICKS_PER_SECOND)).fetchall()
            top_name, top_ticks = connection.execute(f"""SELECT coalesce(app_name, process_name), {SUM_TICKS} AS ticks
                FROM app_usage {active} GROUP BY process_name COLLATE NOCASE
                ORDER BY ticks DESC, process_name COLLATE NOCASE LIMIT 1""", bounds).fetchone()
            yield dict(Label=label, Start=str(start), End=str(end), Ranked=ranked,
                       Seconds=total // TICKS_PER_SECOND, IdleSeconds=idle // TICKS_PER_SECOND,
                       AverageSeconds=total // (days * TICKS_PER_SECOND),
                       MostUsed=dict(Name=top_name, Seconds=top_ticks // TICKS_PER_SECOND),
                       Apps=[dict(Name=name, Seconds=ticks // TICKS_PER_SECOND) for name, ticks in apps])


mode, path = sys.argv[1:]
db = Path(path)
if mode == "seed":
    seed(db)
elif mode == "reports":
    print(json.dumps(list(reports(db))))
else:
    raise ValueError(f"Expected seed or reports, found {mode}")
