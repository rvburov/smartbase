# Нижняя граница: те же INSERT…SELECT / DELETE, что у дубля и удаления SmartBase, прямо в SQLite.
# Запуск: python3 sqlite_floor.py СТЕНД.db КОПИЯ.db (коллекция «Широкая» стенда Tests/DbGenerator --profile wide).
import sqlite3, shutil, sys, time, os
src, work = sys.argv[1], sys.argv[2]
for s in ('', '-wal', '-shm'):
    if os.path.exists(work + s): os.remove(work + s)
shutil.copy(src, work)
c = sqlite3.connect(work, isolation_level=None)
for p in ("journal_mode=WAL", "synchronous=NORMAL", "temp_store=MEMORY", "cache_size=-262144",
          "mmap_size=268435456", "foreign_keys=OFF"):
    c.execute("PRAGMA " + p)
print("sqlite", sqlite3.sqlite_version)
col = c.execute("select Id from db_collections where Name='Широкая'").fetchone()[0]
reccols = [r[1] for r in c.execute("pragma table_info(db_records)") if r[1] not in ('Id', 'CollectionId')]

def step(name, sql):
    t0, p0 = time.perf_counter(), time.process_time()
    n = c.execute(sql).rowcount
    print(f"  {name:28s} {time.perf_counter()-t0:6.2f} с (ЦП {time.process_time()-p0:5.2f} с), строк {n:,}")
    return time.perf_counter() - t0

def dup(label):
    print(label)
    tot = 0
    c.execute("BEGIN")
    c.execute("INSERT INTO db_collections (Name, GroupId, Position, Icon, Color) SELECT Name||' (копия)', GroupId, Position+1, Icon, Color FROM db_collections WHERE Id=?", (col,))
    new = c.execute("select last_insert_rowid()").fetchone()[0]
    fcols = [r[1] for r in c.execute("pragma table_info(db_fields)") if r[1] not in ('Id', 'CollectionId')]
    c.execute("DROP TABLE IF EXISTS temp.fm"); c.execute("CREATE TEMP TABLE fm(old_fid INTEGER PRIMARY KEY, new_fid INTEGER)")
    for (fid,) in c.execute("select Id from db_fields where CollectionId=? order by Id", (col,)).fetchall():
        c.execute(f"INSERT INTO db_fields (CollectionId,{','.join(fcols)}) SELECT {new},{','.join(fcols)} FROM db_fields WHERE Id={fid}")
        c.execute("INSERT INTO fm VALUES (?, last_insert_rowid())", (fid,))
    first = c.execute("select coalesce(max(Id),0)+1 from db_records").fetchone()[0]
    c.execute("DROP TABLE IF EXISTS temp.rm"); c.execute("CREATE TEMP TABLE rm(rn INTEGER PRIMARY KEY, old_id INTEGER)")
    tot += step("карта записей", f"INSERT INTO rm SELECT ROW_NUMBER() OVER (ORDER BY Position, Id), Id FROM db_records WHERE CollectionId={col}")
    c.execute("CREATE INDEX temp.rm_old ON rm(old_id)")
    tot += step("записи (db_records)", f"INSERT INTO db_records (Id, CollectionId, {','.join(reccols)}) SELECT {first}+m.rn-1, {new}, {','.join('r.'+x for x in reccols)} FROM rm m JOIN db_records r ON r.Id=m.old_id")
    tot += step("значения (db_field_values)", f"INSERT INTO db_field_values (RecordId, FieldId, Value) SELECT {first}+m.rn-1, fm.new_fid, fv.Value FROM rm m JOIN db_field_values fv ON fv.RecordId=m.old_id JOIN fm ON fm.old_fid=fv.FieldId")
    tot += step("календарь (calendar_index)", f"INSERT INTO calendar_index (RecordId, FieldId, CollectionId, StartIso, EndIso, AllDay) SELECT {first}+m.rn-1, fm.new_fid, {new}, ci.StartIso, ci.EndIso, ci.AllDay FROM rm m JOIN calendar_index ci ON ci.RecordId=m.old_id JOIN fm ON fm.old_fid=ci.FieldId")
    lcols = [r[1] for r in c.execute("pragma table_info(db_record_links)") if r[1] not in ('Id', 'FieldId', 'FromRecordId', 'ToRecordId')]
    tot += step("связи (db_record_links)", f"INSERT INTO db_record_links (FieldId, FromRecordId, ToRecordId, {','.join(lcols)}) SELECT fm.new_fid, {first}+a.rn-1, {first}+b.rn-1, {','.join('l.'+x for x in lcols)} FROM db_record_links l JOIN rm a ON a.old_id=l.FromRecordId JOIN rm b ON b.old_id=l.ToRecordId JOIN fm ON fm.old_fid=l.FieldId")
    t0 = time.perf_counter(); c.execute("COMMIT"); tot += time.perf_counter() - t0
    print(f"  ИТОГО дубль {tot:.2f} с")
    return new

def delete(new, label):
    print(label)
    tot = 0
    c.execute("BEGIN")
    ids = f"(SELECT Id FROM db_records WHERE CollectionId={new})"
    tot += step("значения", f"DELETE FROM db_field_values WHERE RecordId IN {ids}")
    tot += step("календарь", f"DELETE FROM calendar_index WHERE RecordId IN {ids}")
    tot += step("связи", f"DELETE FROM db_record_links WHERE FromRecordId IN {ids} OR (TargetDbId=0 AND ToRecordId IN {ids})")
    tot += step("записи", f"DELETE FROM db_records WHERE CollectionId={new}")
    c.execute(f"DELETE FROM db_fields WHERE CollectionId={new}"); c.execute(f"DELETE FROM db_collections WHERE Id={new}")
    t0 = time.perf_counter(); c.execute("COMMIT"); tot += time.perf_counter() - t0
    print(f"  ИТОГО удаление {tot:.2f} с")

for run in (1, 2, 3):
    new = dup(f"[{run}] дубль, схема как в программе")
    delete(new, f"[{run}] удаление копии")
    c.execute("PRAGMA wal_checkpoint(TRUNCATE)")

# Сколько стоят индексы и триггеры: тот же дубль без вторичных индексов значений и календаря
saved = c.execute("select name, sql from sqlite_master where type in ('index','trigger') and tbl_name in ('db_field_values','calendar_index') and sql is not null").fetchall()
for n, _ in saved:
    kind = c.execute("select type from sqlite_master where name=?", (n,)).fetchone()[0]
    c.execute(f'DROP {kind.upper()} "{n}"')
new = dup("[без индексов и триггеров значений/календаря] дубль")
delete(new, "[без индексов и триггеров значений/календаря] удаление")
c.close()
for s in ('', '-wal', '-shm'):
    if os.path.exists(work + s): os.remove(work + s)
