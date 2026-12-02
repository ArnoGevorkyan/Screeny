import sqlite3, sys
from pathlib import Path
from datetime import datetime

scenario, target = sys.argv[1], Path(sys.argv[2])
rows = {
    'spring': ('2026-03-08', '2026-03-08T01:50:00-05:00', '2026-03-08T03:10:00-04:00'),
    'fall': ('2026-11-01', '2026-11-01T01:50:00-04:00', '2026-11-01T01:10:00-05:00'),
}
day, start, end = rows[scenario]
assert (datetime.fromisoformat(end)-datetime.fromisoformat(start)).total_seconds() == 1200
offset = '-05:00' if scenario == 'spring' else '-04:00'
markers = [
    (f'{day}T00:00:00{offset}', f'{day}T00:12:00{offset}', 720000),
    (f'{day}T04:00:00-04:00' if scenario == 'spring' else f'{day}T04:00:00-05:00',
     f'{day}T04:18:00-04:00' if scenario == 'spring' else f'{day}T04:18:00-05:00', 1080000),
]
if scenario == 'fall':
    markers.append((f'{day}T02:00:00-05:00', f'{day}T02:25:00-05:00', 1500000))
visits = [(start, end, 1200000), *markers]
for begin, finish, duration in visits:
    assert (datetime.fromisoformat(finish) - datetime.fromisoformat(begin)).total_seconds() * 1000 == duration
assert not target.exists()
target.parent.mkdir(parents=True, exist_ok=True)
with sqlite3.connect(target) as db:
    db.execute('''CREATE TABLE app_usage (id INTEGER PRIMARY KEY AUTOINCREMENT, date TEXT NOT NULL, process_name TEXT NOT NULL, app_name TEXT, start_time TEXT NOT NULL, end_time TEXT, duration INTEGER, is_focused INTEGER DEFAULT 0, last_updated TEXT)''')
    db.executemany('INSERT INTO app_usage (date,process_name,app_name,start_time,end_time,duration,is_focused,last_updated) VALUES (?, ?, ?, ?, ?, ?, 0, ?)', [(day,'SyntheticApp','Synthetic App',begin,finish,duration,finish) for begin, finish, duration in visits])
    db.execute('PRAGMA user_version = 2')
    assert db.execute('SELECT date,process_name,app_name,start_time,end_time,duration FROM app_usage').fetchall() == [(day,'SyntheticApp','Synthetic App',begin,finish,duration) for begin, finish, duration in visits]
print(f'SEED scenario={scenario} visits={visits} total_ms={sum(v[2] for v in visits)}')
