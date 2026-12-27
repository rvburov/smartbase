-- Из чего складывается дубль на PostgreSQL (27.12.2026, до замены внешних ключей): миллион
-- значений со схемой как есть, без внешних ключей, без индекса (FieldId, Value), с сортировкой "C";
-- календарь; удаление. Данные — TSV из export_tsv.py в /x, схема — база, созданная программой.
\set ON_ERROR_STOP on
\timing on
SET client_min_messages = warning;
-- Исходная коллекция (id 1000) с данными стенда
INSERT INTO db_collections(id,name,groupid,position,icon,color) VALUES (1000,'Широкая',NULL,1,'table','#000');
CREATE TEMP TABLE f_in(id int, name text, ftype text, cfg text, pos int, calstart int);
\copy f_in FROM '/x/fields.tsv'
INSERT INTO db_fields(id,collectionid,name,fieldtype,configjson,position,iscalstart,iscalend,issystem,isrequired,istaskexec,istaskassigner,istaskstatus)
  SELECT id,1000,name,ftype,cfg,pos,calstart,0,0,0,0,0,0 FROM f_in;
\echo '--- заливка исходной коллекции COPY (записи, значения, календарь, связи), как у переноса SQLite → PostgreSQL'
\copy db_records(id,createdat,position,startdt,enddt,allday,title,createdby,updatedat,updatedby,color,collectionid) FROM PROGRAM 'sed "s/$/\t1000/" /x/records.tsv'
\copy db_field_values(recordid,fieldid,value) FROM '/x/values.tsv'
\copy calendar_index(recordid,fieldid,startiso,endiso,allday,collectionid) FROM PROGRAM 'sed "s/$/\t1000/" /x/calendar.tsv'
\copy db_record_links(fieldid,fromrecordid,torecordid,targetdbid,position) FROM '/x/links.tsv'
SELECT setval(pg_get_serial_sequence('db_records','id'), (SELECT max(id) FROM db_records));
ANALYZE;

-- Копия коллекции (id 2000): поля и карта id
INSERT INTO db_collections(id,name,groupid,position,icon,color) VALUES (2000,'Копия',NULL,2,'table','#000');
INSERT INTO db_fields(id,collectionid,name,fieldtype,configjson,position,iscalstart,iscalend,issystem,isrequired,istaskexec,istaskassigner,istaskstatus)
  SELECT id+100000,2000,name,fieldtype,configjson,position,iscalstart,0,0,0,0,0,0 FROM db_fields WHERE collectionid=1000;
CREATE TEMP TABLE fm AS SELECT id AS old_fid, id+100000 AS new_fid FROM db_fields WHERE collectionid=1000;
CREATE TEMP TABLE rm AS SELECT id AS old_id, id+1000000 AS new_id, ROW_NUMBER() OVER (ORDER BY position,id) AS rn FROM db_records WHERE collectionid=1000;
CREATE INDEX ON rm(old_id); CREATE INDEX ON rm(rn); ANALYZE fm; ANALYZE rm;
INSERT INTO db_records (id,collectionid,createdat,updatedat,createdby,updatedby,position,startdt,enddt,allday,title,color)
  SELECT m.new_id,2000,r.createdat,r.updatedat,r.createdby,r.updatedby,r.position,r.startdt,r.enddt,r.allday,r.title,r.color FROM db_records r JOIN rm m ON m.old_id=r.id;
CHECKPOINT;

\echo '=== A. 1 млн значений одним INSERT…SELECT, схема как есть (внешние ключи + индекс FieldId,Value)'
BEGIN;
EXPLAIN (ANALYZE, COSTS off, TIMING off, SUMMARY on) INSERT INTO db_field_values (recordid,fieldid,value) SELECT m.new_id, fm.new_fid, fv.value FROM db_field_values fv JOIN rm m ON m.old_id=fv.recordid JOIN fm ON fm.old_fid=fv.fieldid;
ROLLBACK;
CHECKPOINT;
\echo '=== B. то же без проверки внешних ключей (session_replication_role = replica)'
BEGIN;
SET LOCAL session_replication_role = replica;
EXPLAIN (ANALYZE, COSTS off, TIMING off, SUMMARY on) INSERT INTO db_field_values (recordid,fieldid,value) SELECT m.new_id, fm.new_fid, fv.value FROM db_field_values fv JOIN rm m ON m.old_id=fv.recordid JOIN fm ON fm.old_fid=fv.fieldid;
ROLLBACK;
CHECKPOINT;
\echo '=== C. без внешних ключей и без индекса (FieldId, Value)'
BEGIN;
SET LOCAL session_replication_role = replica;
DROP INDEX "IX_db_field_values_fieldid_value";
EXPLAIN (ANALYZE, COSTS off, TIMING off, SUMMARY on) INSERT INTO db_field_values (recordid,fieldid,value) SELECT m.new_id, fm.new_fid, fv.value FROM db_field_values fv JOIN rm m ON m.old_id=fv.recordid JOIN fm ON fm.old_fid=fv.fieldid;
ROLLBACK;
CHECKPOINT;
\echo '=== D. индекс (FieldId, Value) с сортировкой "C" вместо en_US (внешние ключи на месте)'
BEGIN;
DROP INDEX "IX_db_field_values_fieldid_value";
CREATE INDEX ix_c ON db_field_values (fieldid, value COLLATE "C");
EXPLAIN (ANALYZE, COSTS off, TIMING off, SUMMARY on) INSERT INTO db_field_values (recordid,fieldid,value) SELECT m.new_id, fm.new_fid, fv.value FROM db_field_values fv JOIN rm m ON m.old_id=fv.recordid JOIN fm ON fm.old_fid=fv.fieldid;
ROLLBACK;
CHECKPOINT;
\echo '=== E. календарь 100 тыс. строк (4 индекса + триггеры сводок на команду)'
BEGIN;
EXPLAIN (ANALYZE, COSTS off, TIMING off, SUMMARY on) INSERT INTO calendar_index (recordid,fieldid,collectionid,startiso,endiso,allday) SELECT m.new_id, fm.new_fid, 2000, ci.startiso, ci.endiso, ci.allday FROM calendar_index ci JOIN rm m ON m.old_id=ci.recordid JOIN fm ON fm.old_fid=ci.fieldid;
ROLLBACK;
CHECKPOINT;
\echo '=== F. удаление исходной коллекции: значения, календарь, связи, записи одной транзакцией'
BEGIN;
DELETE FROM db_field_values WHERE recordid IN (SELECT id FROM db_records WHERE collectionid=1000);
DELETE FROM calendar_index WHERE recordid IN (SELECT id FROM db_records WHERE collectionid=1000);
DELETE FROM db_record_links WHERE targetdbid=0 AND torecordid IN (SELECT id FROM db_records WHERE collectionid=1000);
DELETE FROM db_records WHERE collectionid=1000;
ROLLBACK;
