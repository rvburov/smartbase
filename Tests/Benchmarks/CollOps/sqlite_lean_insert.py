# «Экономный клиент»: те же строки в SQLite построчной подготовленной вставкой из цикла на C (executemany),
# Запуск: python3 sqlite_lean_insert.py СТЕНД.db КОПИЯ.db ПАПКА_TSV.
# как сделал бы Rust (rusqlite) — для сравнения с переносом PostgreSQL → SQLite в программе.
import sqlite3, shutil, os, sys, time
src, work, tsv = sys.argv[1], sys.argv[2], sys.argv[3]
for s in ('', '-wal', '-shm'):
    if os.path.exists(work + s): os.remove(work + s)
shutil.copy(src, work)
def load(name):
    with open(os.path.join(tsv, name), encoding='utf-8') as f:
        return [tuple(None if x == r'\N' else x for x in l.rstrip('\n').split('\t')) for l in f]
recs, vals, cal, links = load('records.tsv'), load('values.tsv'), load('calendar.tsv'), load('links.tsv')
c = sqlite3.connect(work, isolation_level=None)
for p in ("journal_mode=WAL", "synchronous=NORMAL", "temp_store=MEMORY", "cache_size=-262144", "mmap_size=268435456", "foreign_keys=OFF"):
    c.execute("PRAGMA " + p)
c.execute("INSERT INTO db_collections (Name, GroupId, Position, Icon, Color) VALUES ('Перенос', NULL, 5, 't', '#000')")
new = c.execute("select last_insert_rowid()").fetchone()[0]
fm = {}
for (fid,) in c.execute("select Id from db_fields where CollectionId=(select Id from db_collections where Name='Широкая')").fetchall():
    c.execute("INSERT INTO db_fields (CollectionId, Name, FieldType, ConfigJson, Position, IsCalStart, IsCalEnd, IsSystem, IsRequired, IsTaskExec, IsTaskAssigner, IsTaskStatus) SELECT ?, Name, FieldType, ConfigJson, Position, IsCalStart, IsCalEnd, IsSystem, IsRequired, IsTaskExec, IsTaskAssigner, IsTaskStatus FROM db_fields WHERE Id=?", (new, fid))
    fm[str(fid)] = c.execute("select last_insert_rowid()").fetchone()[0]
t0, p0 = time.perf_counter(), time.process_time()
c.execute("BEGIN")
rm = {}
cur = c.cursor()
for r in recs:
    cur.execute("INSERT INTO db_records (CollectionId, CreatedAt, Position, StartDt, EndDt, AllDay, Title, CreatedBy, UpdatedAt, UpdatedBy, Color) VALUES (?,?,?,?,?,?,?,?,?,?,?)", (new,) + r[1:])
    rm[r[0]] = cur.lastrowid
t1 = time.perf_counter()
c.executemany("INSERT INTO db_field_values (RecordId, FieldId, Value) VALUES (?,?,?)", ((rm[a], fm[b], v) for a, b, v in vals))
t2 = time.perf_counter()
c.executemany("INSERT INTO calendar_index (RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay) VALUES (?,?,?,?,?,?)", ((rm[a], fm[b], new, s, e, d) for a, b, s, e, d in cal))
t3 = time.perf_counter()
c.executemany("INSERT INTO db_record_links (FieldId, FromRecordId, ToRecordId, TargetDbId, Position) VALUES (?,?,?,?,?)", ((fm[f], rm[a], rm[b], t, p) for f, a, b, t, p in links))
c.execute("COMMIT")
t4 = time.perf_counter()
print(f"записи {t1-t0:.2f} с, значения {t2-t1:.2f} с, календарь {t3-t2:.2f} с, связи+коммит {t4-t3:.2f} с; ИТОГО {t4-t0:.2f} с, ЦП {time.process_time()-p0:.2f} с")
c.close()
for s in ('', '-wal', '-shm'):
    if os.path.exists(work + s): os.remove(work + s)
