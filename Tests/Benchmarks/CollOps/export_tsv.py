# Данные коллекции стенда в TSV для COPY в PostgreSQL: записи, значения, календарь, связи.
# Запуск: python3 export_tsv.py СТЕНД.db ПАПКА — TSV для pg_breakdown.sql.
import sqlite3, sys, os
src, out = sys.argv[1], sys.argv[2]
c = sqlite3.connect(f'file:{src}?mode=ro', uri=True)
col = c.execute("select Id from db_collections where Name='Широкая'").fetchone()[0]
def esc(v):
    if v is None: return r'\N'
    return str(v).replace('\\', '\\\\').replace('\t', '\\t').replace('\n', '\\n').replace('\r', '\\r')
def dump(name, sql):
    with open(os.path.join(out, name), 'w', encoding='utf-8') as f:
        n = 0
        for row in c.execute(sql):
            f.write('\t'.join(esc(v) for v in row) + '\n'); n += 1
    print(name, n)
dump('fields.tsv', f"select Id, Name, FieldType, ConfigJson, Position, IsCalStart from db_fields where CollectionId={col}")
dump('records.tsv', f"select Id, CreatedAt, Position, StartDt, EndDt, AllDay, Title, CreatedBy, UpdatedAt, UpdatedBy, Color from db_records where CollectionId={col}")
dump('values.tsv', f"select v.RecordId, v.FieldId, v.Value from db_field_values v join db_records r on r.Id=v.RecordId where r.CollectionId={col}")
dump('calendar.tsv', f"select ci.RecordId, ci.FieldId, ci.StartIso, ci.EndIso, ci.AllDay from calendar_index ci where ci.CollectionId={col}")
dump('links.tsv', f"select l.FieldId, l.FromRecordId, l.ToRecordId, l.TargetDbId, l.Position from db_record_links l join db_records r on r.Id=l.FromRecordId where r.CollectionId={col}")
