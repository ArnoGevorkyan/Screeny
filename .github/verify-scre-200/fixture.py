import json
import sqlite3
import sys
from contextlib import closing
from datetime import date, datetime, timedelta, timezone
from pathlib import Path

TICKS_PER_SECOND = 10_000_000
IGNORED = {
    "dwm", "csrss", "services", "svchost", "winlogon", "wininit", "lsass", "smss",
    "system", "registry", "msmpeng", "securityhealthservice", "smartscreen",
    "tiworker", "usoclient", "audiodg", "explorer", "microsoft windows",
    "windows shell experience", "screeny",
}


def is_ignored(proc):
    if not proc:
        return True
    low = proc.strip().lower()
    if low.endswith(".exe"):
        low = low[:-4]
    return (
        low in IGNORED
        or low.startswith("microsoft windows")
        or low.startswith("windows ")
        or "shell experience" in low
    )


def norm_proc(proc):
    p = (proc or "").strip()
    if p.lower().endswith(".exe"):
        p = p[:-4]
    return p


def create_schema(conn):
    conn.execute("""CREATE TABLE app_usage (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        date TEXT NOT NULL,
        process_name TEXT NOT NULL,
        app_name TEXT,
        start_time TEXT NOT NULL,
        end_time TEXT,
        duration INTEGER,
        is_focused INTEGER DEFAULT 0,
        last_updated TEXT)""")
    conn.execute("PRAGMA user_version = 2")


def iso_utc(d, hh, mm, ss=0):
    return f"{d}T{hh:02d}:{mm:02d}:{ss:02d}.0000000+00:00"


def insert_visits(conn, rows):
    conn.executemany("""INSERT INTO app_usage
        (date, process_name, app_name, start_time, end_time, duration, is_focused, last_updated)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?)""", rows)


def build_local_rows(today, specs):
    rows = []
    for days_ago, proc, name, hhmm, secs in specs:
        d = today - timedelta(days=days_ago)
        start = datetime.fromisoformat(f"{d}T{hhmm}:00")
        end = start + timedelta(seconds=secs)
        rows.append((
            str(d), proc, name, start.isoformat(), end.isoformat(),
            round(secs * 1000, 3), 0, end.isoformat()
        ))
    return rows


def seed_rangelist(db):
    db.parent.mkdir(parents=True, exist_ok=True)
    today = date.today()
    # Multi-day seeded visits with repeated apps so "Time by app" and "Individual visits" differ clearly.
    specs = [
        (0, "SeedEditor", "Seed Editor", "01:00", 40),
        (0, "SeedNotes", "Seed Notes", "01:10", 12),
        (1, "SeedEditor", "Seed Editor", "09:00", 50),
        (1, "SeedBrowser", "Seed Browser", "10:00", 45),
        (1, "Idle / Away", "Idle / Away", "11:00", 30),
        (2, "SeedNotes", "Seed Notes", "12:00", 35),
        (3, "SeedBrowser", "Seed Browser", "13:00", 25),
        (10, "SeedThirty", "Seed Month App", "14:00", 120),
        (20, "SeedThirty", "Seed Month App", "15:00", 60),
    ]
    with closing(sqlite3.connect(db)) as conn, conn:
        create_schema(conn)
        insert_visits(conn, build_local_rows(today, specs))
    print(f"Seeded {len(specs)} rows for rangelist-tray on {today}")


def seed_cache(db):
    db.parent.mkdir(parents=True, exist_ok=True)
    today = date.today()
    d1 = today - timedelta(days=1)
    d2 = today - timedelta(days=2)
    d3 = today - timedelta(days=3)
    rows = [
        # Yesterday: 10:00-10:20 UTC (20m)
        (str(d1), "CacheAlpha", "Cache Alpha", iso_utc(d1, 10, 0), iso_utc(d1, 10, 20), 20 * 60 * 1000, 0, iso_utc(d1, 10, 20)),
        # D-2: 14:00-14:30 UTC (30m) - used for TZ shift (2 PM UTC -> 11 PM Tokyo UTC+9)
        (str(d2), "CacheBeta", "Cache Beta", iso_utc(d2, 14, 0), iso_utc(d2, 14, 30), 30 * 60 * 1000, 0, iso_utc(d2, 14, 30)),
        # D-3: 09:00-09:10 UTC (10m)
        (str(d3), "CacheGamma", "Cache Gamma", iso_utc(d3, 9, 0), iso_utc(d3, 9, 10), 10 * 60 * 1000, 0, iso_utc(d3, 9, 10)),
        # Today: 01:00-01:05 UTC (5m)
        (str(today), "CacheToday", "Cache Today", iso_utc(today, 1, 0), iso_utc(today, 1, 5), 5 * 60 * 1000, 0, iso_utc(today, 1, 5)),
    ]
    with closing(sqlite3.connect(db)) as conn, conn:
        create_schema(conn)
        insert_visits(conn, rows)
    print(f"Seeded {len(rows)} UTC rows for cache-invalidation on {today}")


def external_write(db):
    today = date.today()
    d1 = today - timedelta(days=1)
    d2 = today - timedelta(days=2)
    rows = [
        (str(d2), "ExtAdded", "External Added App", iso_utc(d2, 16, 0), iso_utc(d2, 16, 45), 45 * 60 * 1000, 0, iso_utc(d2, 16, 45)),
        (str(d1), "ExtYest", "External Yesterday App", iso_utc(d1, 15, 0), iso_utc(d1, 15, 20), 20 * 60 * 1000, 0, iso_utc(d1, 15, 20)),
    ]
    with closing(sqlite3.connect(db, timeout=10.0)) as conn, conn:
        insert_visits(conn, rows)
    print(f"Externally inserted 2 historical rows into {db}")


def seed_tray_race(db):
    db.parent.mkdir(parents=True, exist_ok=True)
    today = date.today()
    rows = []
    # Seed 25,000 short finalized rows across days 1..28 so ReadRangeVisitRows on Last 30 days takes ~50-100ms
    # (realistic multi-week desktop ledger), plus 4 listed visits so UIA row verification is crisp.
    for day_offset in range(1, 29):
        d = today - timedelta(days=day_offset)
        base = datetime.fromisoformat(f"{d}T08:00:00")
        for i in range(900):
            st = base + timedelta(seconds=i * 3)
            et = st + timedelta(seconds=2)
            rows.append((str(d), f"NoiseApp{i % 12}", f"Noise App {i % 12}", st.isoformat(), et.isoformat(), 2000, 0, et.isoformat()))
    # Add 4 listed visits >= 5s
    listed_specs = [
        (1, "SeedEditor", "Seed Editor", "01:00", 60),
        (2, "SeedBrowser", "Seed Browser", "01:00", 45),
        (3, "SeedNotes", "Seed Notes", "01:00", 30),
        (0, "SeedEditor", "Seed Editor", "01:00", 20),
    ]
    rows.extend(build_local_rows(today, listed_specs))
    with closing(sqlite3.connect(db)) as conn, conn:
        create_schema(conn)
        insert_visits(conn, rows)
    print(f"Seeded {len(rows)} rows for tray-restore-race on {today}")


def seed_ui_edges(db):
    db.parent.mkdir(parents=True, exist_ok=True)
    today = date.today()
    # 320-char mixed-script unbreakable app name with no running process (triggers FontIcon fallback)
    long_name = (
        "UnbreakableAdversarialApp_"
        + ("A" * 80)
        + "_日本語テスト_"
        + ("界" * 30)
        + "_العربية_"
        + "Հայերեն_"
        + "\U0001F680_"
        + ("Z" * 150)
    )
    # Leave Yesterday EMPTY so we can inspect MostUsed="None" + EmptyHistoryText cleanly!
    specs = [
        (0, "ShortX", "X", "01:00", 20),
        (2, "LongUnresolvedApp", long_name, "10:00", 1800),
        (2, "ShortX", "X", "11:00", 120),
        (3, "LongUnresolvedApp", long_name, "09:00", 900),
        (4, "NoIconBeta", "Unresolved Fallback App", "08:00", 300),
        (12, "MonthEdgeApp", "Month Edge App", "08:00", 600),
    ]
    with closing(sqlite3.connect(db)) as conn, conn:
        create_schema(conn)
        insert_visits(conn, build_local_rows(today, specs))
    print(f"Seeded {len(specs)} adversarial UI rows on {today}; long_name_len={len(long_name)}")


def oracle(db):
    today = date.today()
    yesterday = today - timedelta(days=1)
    selections = [
        ("Today", today, today, False),
        ("Yesterday", yesterday, yesterday, False),
        ("Last 7 days", today - timedelta(days=6), today, True),
        ("Last 30 days", today - timedelta(days=29), today, True),
    ]
    with closing(sqlite3.connect(db.resolve().as_uri() + "?mode=ro", uri=True)) as conn:
        all_rows = conn.execute(
            "SELECT id, date, process_name, coalesce(app_name, process_name), start_time, end_time, duration, is_focused FROM app_usage ORDER BY date ASC, start_time ASC, id ASC"
        ).fetchall()

    def build_report(label, start, end, ranked):
        s_str, e_str = str(start), str(end)
        active_ticks = 0
        idle_ticks = 0
        active_days = set()
        by_proc = {}
        active_by_proc = {}
        visits = []
        for rid, rdate, proc, app_name, st, et, dur_ms, focused in all_rows:
            if et is None or rdate < s_str or rdate > e_str:
                continue
            if is_ignored(proc):
                continue
            ticks = int(round((dur_ms or 0) * 10000))
            if ticks <= 0:
                continue
            np = norm_proc(proc)
            key = np.lower()
            is_idle = key == "idle / away"
            display = app_name if (app_name and app_name.strip()) else np
            if is_idle:
                idle_ticks += ticks
            else:
                active_ticks += ticks
                active_days.add(rdate)
                if key not in active_by_proc:
                    active_by_proc[key] = [np, display, 0]
                active_by_proc[key][2] += ticks
            if key not in by_proc:
                by_proc[key] = [np, display, 0]
            by_proc[key][2] += ticks
            if ticks >= 5 * TICKS_PER_SECOND:
                visits.append((ticks, display, np, rdate, st, rid))

        ranked_apps = [
            {"Process": v[0], "Name": v[1], "Seconds": v[2] // TICKS_PER_SECOND}
            for v in sorted(by_proc.values(), key=lambda x: (-x[2], x[0].lower()))
            if v[2] >= 5 * TICKS_PER_SECOND
        ]
        if active_by_proc:
            top = sorted(active_by_proc.values(), key=lambda x: (-x[2], x[0].lower()))[0]
            most_used = {"Process": top[0], "Name": top[1], "Seconds": top[2] // TICKS_PER_SECOND}
        else:
            most_used = {"Process": "", "Name": "None", "Seconds": 0}
        visits_sorted = [
            {"Process": v[2], "Name": v[1], "Seconds": v[0] // TICKS_PER_SECOND, "Date": v[3], "Id": v[5]}
            for v in sorted(visits, key=lambda x: -x[0])
        ]
        avg = (active_ticks // (max(1, len(active_days)) * TICKS_PER_SECOND)) if active_days else 0
        return {
            "Label": label,
            "Start": s_str,
            "End": e_str,
            "Ranked": ranked,
            "Seconds": active_ticks // TICKS_PER_SECOND,
            "IdleSeconds": idle_ticks // TICKS_PER_SECOND,
            "AverageSeconds": avg,
            "MostUsed": most_used,
            "Apps": ranked_apps,
            "Visits": visits_sorted,
        }

    fixtures = [
        {"Id": rid, "Date": rdate, "Process": proc, "AppName": app_name, "Start": st, "End": et, "Seconds": (dur_ms or 0) / 1000.0, "Focused": focused}
        for rid, rdate, proc, app_name, st, et, dur_ms, focused in all_rows
        if proc and proc.lower().startswith("dogfoodfixture")
    ]
    out = {
        "TotalRows": len(all_rows),
        "Reports": [build_report(*sel) for sel in selections],
        "Fixtures": fixtures,
    }
    print(json.dumps(out))


mode, path = sys.argv[1], Path(sys.argv[2])
if mode == "seed-rangelist-tray":
    seed_rangelist(path)
elif mode == "seed-cache-invalidation":
    seed_cache(path)
elif mode == "seed-ui-a11y-edges":
    seed_ui_edges(path)
elif mode == "seed-tray-restore-race":
    seed_tray_race(path)
elif mode == "external-write":
    external_write(path)
elif mode == "oracle":
    oracle(path)
else:
    raise ValueError(f"Unknown mode: {mode}")
