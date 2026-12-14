import hashlib
import json
import re
import sqlite3
import sys
import tempfile
from contextlib import closing
from datetime import datetime, timedelta, timezone
from pathlib import Path


APPS = {"trackersmokea", "trackersmokeb"}
NAMES = APPS | {"idle / away"}
FIXTURE_LABEL = "Screeny Tracking Fixture"
DASHBOARD_IGNORED_PROCESSES = {
    "dwm", "csrss", "services", "svchost", "winlogon", "wininit", "lsass", "smss", "system", "registry",
    "msmpeng", "securityhealthservice", "smartscreen", "tiworker", "usoclient", "audiodg", "explorer", "screeny",
}
EPOCH = datetime(1970, 1, 1, tzinfo=timezone.utc)
MICROSECOND = timedelta(microseconds=1)
TICKS_PER_MS = 10_000
TIME = re.compile(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.(\d{1,7}))?[+-]\d\d:\d\d")


def ticks(text):
    match = TIME.fullmatch(text)
    if match is None:
        raise ValueError()
    fraction = (match[1] or "").ljust(7, "0")
    return ((datetime.fromisoformat(text) - EPOCH) // MICROSECOND) * 10 + int(fraction[-1])


def format_duration(total_ticks, headline=False):
    seconds = total_ticks // (1000 * TICKS_PER_MS)
    hours, remainder = divmod(seconds, 3600)
    minutes, seconds = divmod(remainder, 60)
    if headline and hours >= 24:
        days, hours = divmod(hours, 24)
        return f"{days}d {hours}h {minutes}m"
    if hours:
        return f"{hours}h {minutes}m {seconds}s"
    return f"{minutes}m {seconds}s" if minutes else f"{seconds}s"


def check_paused_dashboard(rows, dashboard):
    totals = dict(a=0, otherActive=0, idle=0, ignored=0)
    for _, day, process, _, _, _, duration, _, _ in rows:
        process_key = process.casefold()
        if day != dashboard["day"]:
            if process_key == "trackersmokea":
                return f"FAIL ShortReturnDay expected={dashboard['day']} found={day}"
            continue
        name = process.replace(" (x86)", "").replace(" (x64)", "").strip().casefold()
        if (not name or name in DASHBOARD_IGNORED_PROCESSES or
                name.startswith(("microsoft windows", "windows ")) or "shell experience" in name):
            bucket = "ignored"
        elif process_key == "idle / away":
            bucket = "idle"
        else:
            bucket = "a" if process_key == "trackersmokea" else "otherActive"
        totals[bucket] += round(duration * TICKS_PER_MS)

    row = format_duration(totals["a"])
    headline = format_duration(min(totals["a"] + totals["otherActive"], 86_400_000 * TICKS_PER_MS), headline=True)
    mismatches = []
    if not dashboard["fixtureRow"] or dashboard["row"] != row:
        mismatches.append("row")
    if dashboard["headline"] != headline:
        mismatches.append("headline")
    if dashboard["selection"] != "Today" or dashboard["date"] != dashboard["expectedDate"]:
        mismatches.append("date")
    if dashboard["status"] != "Paused":
        mismatches.append("pause")
    if not mismatches:
        return f"MATCH row={row} headline={headline}"

    observed = {key: dashboard[key] for key in ("row", "headline", "fixtureRow", "selection", "date", "status")}
    for field in ("row", "headline"):
        if observed[field] is not None and not re.fullmatch(r"\d+[dhms](?: \d+[dhms])*", observed[field]):
            observed[field] = "<unexpected>"
    return "MISMATCH " + json.dumps({
        "day": dashboard["day"], "expected": {"row": row, "headline": headline, "date": dashboard["expectedDate"]},
        "observed": observed, "ticks": totals, "mismatches": mismatches,
    }, separators=(",", ":"))


def observe(path, expected):
    if not path.is_file():
        return "WAIT"
    if expected.get("rolloverMarker"):
        with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=rw", timeout=3, uri=True)) as db, db:
            db.execute("""INSERT INTO app_usage
                (date, process_name, app_name, start_time, end_time, duration, is_focused)
                VALUES ('2024-02-28', 'SyntheticMarker', 'Synthetic Marker',
                    '2024-02-28T12:00:00.0000000+00:00', '2024-02-28T12:03:00.0000000+00:00', 180000, 0)""")
        return "MARKER"
    try:
        with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", timeout=0.25, uri=True)) as db:
            version, = db.execute("PRAGMA user_version").fetchone()
            if version in (0, 1):
                return "WAIT"
            if version != 2:
                return "FAIL Schema"
            rows = db.execute("""SELECT id, date, process_name, app_name, start_time, end_time,
                                 duration, is_focused, last_updated FROM app_usage ORDER BY id""").fetchall()
    except sqlite3.Error as error:
        primary = (getattr(error, "sqlite_errorcode", 0) or 0) & 255
        return "WAIT" if primary in (sqlite3.SQLITE_BUSY, sqlite3.SQLITE_LOCKED) else "FAIL LedgerRead"

    timeline = []
    offsets = {}
    for _, day, name, label, start, end, duration, focused, _ in rows:
        if end is None or focused != 0:
            return f"FAIL PersistedOpen expected=end-and-unfocused found=end:{end!r},focused:{focused!r}"
        if not isinstance(name, str) or not name.strip():
            return "FAIL ProcessIdentity"
        if name.casefold() in APPS and label != FIXTURE_LABEL:
            return f"FAIL AppLabel expected={FIXTURE_LABEL!r} found={label!r}"
        try:
            s, e = ticks(start), ticks(end)
        except (TypeError, ValueError, OverflowError):
            return "FAIL MalformedTime"
        if day != start[:10] or e <= s or type(duration) not in (int, float) or not 0 <= duration <= 86_400_000:
            return "FAIL InvalidSlice"
        if round(duration * TICKS_PER_MS) != min(e - s, 86_400_000 * TICKS_PER_MS):
            return "FAIL InvalidDuration"
        timeline.append((s, e, name.casefold(), duration))
        if "zone" in expected:
            offsets[s, e] = tuple(datetime.fromisoformat(value).utcoffset() // timedelta(minutes=1) for value in (start, end))

    if "clock" in expected:
        return observe_clock(timeline, expected["clock"])
    if "zone" in expected:
        return observe_zone(timeline, offsets, expected["zone"])

    if "shortReturn" in expected:
        count = expected["shortReturn"]
        if count == 0:
            visits = [(name, ms) for _, _, name, ms in timeline if name in APPS]
            return f"FAIL ShortReturnSetup expected=no-target-visits found={visits}" if visits else "SHORT 0s"
        durations = [row[3] for row in timeline if row[2] == "trackersmokea"]
        if len(durations) < count:
            return "WAIT"
        if len(durations) != count or not 3000 <= durations[0] < 5000 or (count == 2 and durations[1] < 6000):
            return f"FAIL ShortReturn expected=one-short-and-one-long-visit found={durations}"
        if "dashboard" in expected:
            return check_paused_dashboard(rows, expected["dashboard"])
        total_ticks = sum(round(duration * TICKS_PER_MS) for duration in durations)
        return f"SHORT {format_duration(total_ticks)}"

    timeline = [row[:3] for row in timeline]
    timeline.sort()
    if any(cur[0] < prev[1] for prev, cur in zip(timeline, timeline[1:])):
        return "FAIL Overlap"
    screeny_from = ticks(expected["screenyFrom"]) if expected["screenyFrom"] is not None else None
    observation_from = ticks(expected["observationFrom"])
    visits = [item for item in timeline if (item[2] in NAMES and item[1] > observation_from) or
              (item[2] == "screeny" and screeny_from is not None and item[0] >= screeny_from)]
    for start, end, name in visits:
        if start < observation_from:
            return f"FAIL CrossedMeasurementStart expected=start>={observation_from} found={name}:{start}..{end}"
    wanted = expected["visits"]
    if len(visits) > len(wanted):
        return f"FAIL ExtraOwnedSlice expected=count:{len(wanted)} found=count:{len(visits)}"
    for row, visit in zip(visits, wanted):
        start, end, name = row
        if name != visit["Name"].casefold():
            return f"FAIL WrongOwnedSequence expected={visit['Name']!r} found={name!r}"
        if not (ticks(visit["Start"]["Min"]) <= start <= ticks(visit["Start"]["Max"]) and
                ticks(visit["End"]["Min"]) <= end <= ticks(visit["End"]["Max"])):
            return f"FAIL WrongOwnedTiming expected={visit!r} found=start:{start},end:{end}"
    if len(visits) < len(wanted):
        return "WAIT"
    if any(cur[2] == "idle / away" and prev[2] in APPS and cur[0] != prev[1]
           for prev, cur in zip(visits, visits[1:])):
        return "FAIL IdleBoundary expected=away-start-equals-app-end"
    if any(cur[0] - prev[1] > 3000 * TICKS_PER_MS for prev, cur in zip(visits, visits[1:])):
        return "FAIL OwnedGap"
    if expected.get("rollover"):
        return "OK " + json.dumps([(e - s) // (1000 * TICKS_PER_MS) for s, e, _ in visits])
    return "OK " + hashlib.sha256(json.dumps(rows, ensure_ascii=True).encode("ascii")).hexdigest()


def observe_clock(timeline, spec):
    def within(tick, moment):
        return ticks(moment["Min"]) <= tick <= ticks(moment["Max"])

    a = [row for row in timeline if row[2] == "trackersmokea" and within(row[0], spec["first"])]
    b = [row for row in timeline if row[2] == "trackersmokeb" and within(row[0], spec["second"])]
    if not b and not spec["diagnose"]:
        return "WAIT"
    step = spec["wantedSeconds"]
    if len(b) != 1 or not within(b[0][1], spec["last"]) or b[0][3] < 3000:
        observed = [row for row in timeline if row[2] == "trackersmokeb"]
        return f"FAIL ClockPositiveControl stepSeconds={step} expected=one-committed-B found={observed!r}"
    measured = spec["measuredMs"]
    saved = [row[3] for row in a]
    if len(saved) != 1 or abs(saved[0] - measured) > 1000:
        return f"FAIL ClockDuration stepSeconds={step} expected={measured}ms+/-1000 found={saved}"
    return f"PASS ClockDuration stepSeconds={step} measuredMs={measured} savedMs={saved[0]} bMs={b[0][3]}"


def observe_zone(timeline, offsets, spec):
    def at_switch(name, switch):
        return [row for row in timeline if row[2] == name and ticks(switch["Min"]) <= row[0] <= ticks(switch["Max"])]

    a = at_switch("trackersmokea", spec["first"])
    b = at_switch("trackersmokeb", spec["second"])
    if not b:
        return "WAIT"
    if len(a) != 1 or len(b) != 1 or not ticks(spec["last"]["Min"]) <= b[0][1] <= ticks(spec["last"]["Max"]):
        return f"FAIL TimeZoneVisits expected=one-original-A-and-one-new-B found=A:{a!r}, B:{b!r}"
    before, after = spec["before"], spec["after"]
    observed = offsets[a[0][:2]], offsets[b[0][:2]]
    if observed != ((before, before), (after, after)):
        return f"FAIL TimeZoneOffsets expected={before}/{before},{after}/{after} found={observed!r}"
    return f"PASS TimeZoneOffsets appAlreadyRunning=true A={observed[0]} B={observed[1]}"


def control(parent):
    with tempfile.TemporaryDirectory(dir=parent) as directory:
        path = Path(directory) / "probe-control.db"
        a = "2026-11-30T09:00:00.0000001+00:00"
        b = "2026-11-30T09:00:06.0000001+00:00"
        c = "2026-11-30T09:00:12.0000001+00:00"
        expected = {"observationFrom": a, "screenyFrom": None, "visits": [{"Name": "TrackerSmokeA",
                    "Start": {"Min": a, "Max": a}, "End": {"Min": b, "Max": b}}]}
        assert observe(path, expected) == "WAIT"
        with closing(sqlite3.connect(path)) as db:
            db.executescript("""CREATE TABLE app_usage (id INTEGER PRIMARY KEY, date TEXT, process_name TEXT,
                            app_name TEXT, start_time TEXT, end_time TEXT, duration INTEGER,
                            is_focused INTEGER, last_updated TEXT); PRAGMA user_version=2;""")
            assert observe(path, expected) == "WAIT"
            db.execute("INSERT INTO app_usage VALUES (1,'2026-11-30','TrackerSmokeA',?,?,?,6000,0,NULL)",
                       (FIXTURE_LABEL, a, b))
            db.commit()
            initial = observe(path, expected)
            assert initial.startswith("OK ")
            assert observe(path, expected) == initial
            db.execute("UPDATE app_usage SET app_name = process_name WHERE id=1")
            db.commit()
            assert observe(path, expected).startswith("FAIL AppLabel ")
            db.execute("UPDATE app_usage SET app_name = ? WHERE id=1", (FIXTURE_LABEL,))
            db.commit()
            fractional = "2026-11-30T09:00:06.0006004+00:00"
            db.execute("UPDATE app_usage SET end_time=?, duration=6000.6003", (fractional,))
            db.commit()
            expected["visits"][0]["End"] = {"Min": fractional, "Max": fractional}
            assert observe(path, expected).startswith("OK ")
            db.execute("UPDATE app_usage SET duration=6000")
            db.commit()
            assert observe(path, expected) == "FAIL InvalidDuration"
            db.execute("UPDATE app_usage SET end_time=?", (b,))
            db.commit()
            expected["visits"][0]["End"] = {"Min": b, "Max": b}
            for end, name, start, duration, outcome in (
                (None, "TrackerSmokeB", b, 6000, "FAIL PersistedOpen"),
                (c, "TrackerSmokeB", "2026-11-30T09:00:06.0000000+00:00", 6000.0001, "FAIL Overlap"),
                (c, "TrackerSmokeB", b, 6000, "FAIL ExtraOwnedSlice"),
                (c, "TrackerSmokeA", b, 0, "FAIL InvalidDuration"),
                (c, "OtherSynthetic", b, 6000, "OK "),
            ):
                db.execute("INSERT INTO app_usage VALUES (2,'2026-11-30',?,?,?,?,?,0,NULL)",
                           (name, FIXTURE_LABEL, start, end, duration))
                db.commit()
                verdict = observe(path, expected)
                assert verdict != initial and verdict.startswith(outcome), (outcome, verdict)
                db.execute("DELETE FROM app_usage WHERE id=2")
                db.commit()
            expected["observationFrom"] = b
            expected["visits"] = []
            assert observe(path, expected) == initial
            expected["observationFrom"] = "2026-11-30T09:00:05.0000001+00:00"
            assert observe(path, expected).startswith("FAIL CrossedMeasurementStart ")
            expected["observationFrom"] = a
            expected["visits"] = [{"Name": "TrackerSmokeA", "Start": {"Min": a, "Max": a},
                                  "End": {"Min": b, "Max": b}}]
            bad_start = "2026-11-30T09:00:00.0000000+00:00"
            expected["visits"][0]["Start"] = {"Min": bad_start, "Max": bad_start}
            assert observe(path, expected).startswith("FAIL WrongOwnedTiming ")
            expected["visits"][0]["Start"] = {"Min": a, "Max": a}
            expected["visits"].append({"Name": "Idle / Away", "Start": {"Min": b, "Max": c},
                                       "End": {"Min": c, "Max": c}})
            gap = "2026-11-30T09:00:06.1000001+00:00"
            db.execute("INSERT INTO app_usage VALUES (2,'2026-11-30','Idle / Away',?,?,?,5900,0,NULL)",
                       (FIXTURE_LABEL, gap, c))
            db.commit()
            assert observe(path, expected) == "FAIL IdleBoundary expected=away-start-equals-app-end"
            db.execute("DELETE FROM app_usage WHERE id=2")
            db.commit()
            for step in (-120, 120):
                first, second = ticks(a), ticks(b) + step * 1000 * TICKS_PER_MS
                b_end = second + 6000 * TICKS_PER_MS
                b_time = datetime.fromisoformat(b) + timedelta(seconds=step)
                end_time = b_time + timedelta(seconds=6)
                spec = {"wantedSeconds": step, "measuredMs": 6000, "diagnose": True,
                        "first": {"Min": a, "Max": a},
                        "second": {"Min": b_time.isoformat(), "Max": (b_time + timedelta(seconds=1)).isoformat()},
                        "last": {"Min": end_time.isoformat(), "Max": (end_time + timedelta(seconds=1)).isoformat()}}
                first_row = (first, ticks(b), "trackersmokea", 6000)
                second_row = (second, b_end, "trackersmokeb", 6000)
                assert observe_clock([first_row, second_row], spec).startswith("PASS ClockDuration")
                assert observe_clock([second_row], spec).startswith("FAIL ClockDuration")
                assert observe_clock([first_row, first_row, second_row], spec).startswith("FAIL ClockDuration")
                inflated = (first, ticks(b) + 120_000 * TICKS_PER_MS, "trackersmokea", 126000)
                assert observe_clock([inflated, second_row], spec).startswith("FAIL ClockDuration")
                assert observe_clock([first_row], spec).startswith("FAIL ClockPositiveControl")
            split = "2026-11-30T09:00:04.0006001+00:00"
            finish = "2026-11-30T09:00:11.0000001+00:00"
            db.execute("UPDATE app_usage SET end_time=?, duration=4000.6 WHERE id=1", (split,))
            db.execute("INSERT INTO app_usage VALUES (2,'2026-11-30','TrackerSmokeA',?,?,?,6999.4,0,NULL)",
                       (FIXTURE_LABEL, split, finish))
            db.commit()
            assert observe(path, {"shortReturn": 2}) == "SHORT 11s"
            for row_id, process, offset, milliseconds in [
                (3, "TrackerSmokeB", 0, 2250),
                (4, "SyntheticForeground", 2250, 875),
                (5, "Explorer", 3125, 6500),
                (6, "Idle / Away", 9625, 6500),
                (7, "Screeny (x64)", 16125, 1000),
                (10, "Screeny (x86)", 17125, 1000),
                (8, "Windows Synthetic (x64)", 18125, 2000),
                (9, "SyntheticForeground", 86_400_000, 10_000),
            ]:
                start = datetime.fromisoformat(finish) + timedelta(milliseconds=1 + offset)
                end = start + timedelta(milliseconds=milliseconds)
                db.execute("INSERT INTO app_usage VALUES (?,?,?,?,?,?,?,0,NULL)",
                           (row_id, start.date().isoformat(), process, FIXTURE_LABEL, start.isoformat(),
                            end.isoformat(), milliseconds))
            db.commit()
            paused = {"day": "2026-11-30", "date": "Nov 30, 2026", "expectedDate": "Nov 30, 2026",
                      "selection": "Today", "status": "Paused", "fixtureRow": True, "row": "11s", "headline": "14s"}
            assert observe(path, {"shortReturn": 2, "dashboard": paused}) == "MATCH row=11s headline=14s"
            for field, wrong_value, mismatch in [
                ("row", "14s", "row"),
                ("headline", "11s", "headline"),
                ("fixtureRow", False, "row"),
                ("selection", "Last 7 Days", "date"),
                ("date", "Nov 29, 2026", "date"),
                ("status", "Active", "pause"),
            ]:
                result = observe(path, {"shortReturn": 2, "dashboard": {**paused, field: wrong_value}})
                assert result.startswith("MISMATCH "), result
                diagnostic = json.loads(result.removeprefix("MISMATCH "))
                assert diagnostic["mismatches"] == [mismatch]
                assert diagnostic["ticks"] == dict(a=110_000_000, otherActive=31_250_000,
                                                   idle=65_000_000, ignored=105_000_000)
            for row_id, start_text, end_text in [
                (11, "2026-11-30T00:00:00.0000000+00:00", "2026-11-30T12:01:00.0000000+00:00"),
                (12, "2026-11-30T11:59:00.0000000+00:00", "2026-12-01T00:00:00.0000000+00:00"),
            ]:
                db.execute("INSERT INTO app_usage VALUES (?,'2026-11-30','SyntheticForeground',?,?,?,43260000,0,NULL)",
                           (row_id, FIXTURE_LABEL, start_text, end_text))
            db.commit()
            assert observe(path, {"shortReturn": 2, "dashboard": {**paused, "headline": "1d 0h 0m"}}) == "MATCH row=11s headline=1d 0h 0m"
            db.execute("DELETE FROM app_usage")
            db.commit()
            assert observe(path, {"shortReturn": 0}) == "SHORT 0s"
            db.execute("INSERT INTO app_usage VALUES (1,'2026-11-30','TrackerSmokeA',?,?,?,269,0,NULL)",
                       (FIXTURE_LABEL, a, "2026-11-30T09:00:00.2690001+00:00"))
            db.commit()
            assert observe(path, {"shortReturn": 0}).startswith("FAIL ShortReturnSetup ")
    print("CONTROL ledgerOracle=pass")


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "control":
        control(sys.argv[2])
    elif len(sys.argv) == 3 and sys.argv[1] == "observe":
        print(observe(Path(sys.argv[2]), json.load(sys.stdin)))
    else:
        raise SystemExit(2)
