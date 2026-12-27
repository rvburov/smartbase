-- Варианты проверки ссылок триггером на целый запрос (27.12.2026), на устаревшей статистике:
-- внешний ключ, LATERAL (выбран), IN с закрепленным планом. Создает схему tv в тестовой базе.
-- См. collection-ops.md, «Проверка связей целым запросом».
\timing on
DROP SCHEMA IF EXISTS tv CASCADE; CREATE SCHEMA tv; SET search_path = tv;
CREATE TABLE recs(id int PRIMARY KEY) WITH (autovacuum_enabled = false);
CREATE TABLE flds(id int PRIMARY KEY) WITH (autovacuum_enabled = false);
CREATE TABLE vals(recordid int, fieldid int, value text, PRIMARY KEY (recordid, fieldid)) WITH (autovacuum_enabled = false);
CREATE INDEX ON vals(fieldid, value);
-- устаревшая статистика: таблицы были полны, очищены, VACUUM записал 0 строк
INSERT INTO recs SELECT g FROM generate_series(1, 200000) g; INSERT INTO flds SELECT g FROM generate_series(1, 20) g;
DELETE FROM recs; VACUUM (TRUNCATE false, ANALYZE) recs;
INSERT INTO recs SELECT g FROM generate_series(1, 200000) g; INSERT INTO flds SELECT g FROM generate_series(21, 40) g;
SELECT relname, reltuples, relpages FROM pg_class WHERE relname IN ('recs','flds','vals') AND relnamespace = 'tv'::regnamespace;

CREATE FUNCTION chk_lateral() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE want bigint; got bigint;
BEGIN
  SELECT count(DISTINCT recordid) INTO want FROM new_rows;
  IF want = 0 THEN RETURN NULL; END IF;
  SELECT count(*) INTO got FROM (SELECT DISTINCT recordid FROM new_rows) n
    CROSS JOIN LATERAL (SELECT 1 FROM recs r WHERE r.id = n.recordid FOR KEY SHARE) x;
  IF got <> want THEN RAISE EXCEPTION USING ERRCODE = 'foreign_key_violation', MESSAGE = 'rec'; END IF;
  SELECT count(DISTINCT fieldid) INTO want FROM new_rows;
  SELECT count(*) INTO got FROM (SELECT DISTINCT fieldid FROM new_rows) n
    CROSS JOIN LATERAL (SELECT 1 FROM flds f WHERE f.id = n.fieldid FOR KEY SHARE) x;
  IF got <> want THEN RAISE EXCEPTION USING ERRCODE = 'foreign_key_violation', MESSAGE = 'fld'; END IF;
  RETURN NULL;
END $$;

CREATE FUNCTION chk_in() RETURNS trigger LANGUAGE plpgsql SET enable_seqscan = off SET enable_hashjoin = off SET enable_mergejoin = off AS $$
DECLARE want bigint; got bigint;
BEGIN
  SELECT count(DISTINCT recordid) INTO want FROM new_rows;
  IF want = 0 THEN RETURN NULL; END IF;
  SELECT count(*) INTO got FROM (SELECT 1 FROM recs r WHERE r.id IN (SELECT recordid FROM new_rows) FOR KEY SHARE OF r) x;
  IF got <> want THEN RAISE EXCEPTION 'rec'; END IF;
  SELECT count(DISTINCT fieldid) INTO want FROM new_rows;
  SELECT count(*) INTO got FROM (SELECT 1 FROM flds f WHERE f.id IN (SELECT fieldid FROM new_rows) FOR KEY SHARE OF f) x;
  IF got <> want THEN RAISE EXCEPTION 'fld'; END IF;
  RETURN NULL;
END $$;

\echo ==== план IN (как в миграции) при устаревшей статистике
BEGIN;
CREATE TEMP TABLE new_rows AS SELECT 5 AS recordid, 21 AS fieldid;
SET LOCAL enable_seqscan = off; SET LOCAL enable_hashjoin = off; SET LOCAL enable_mergejoin = off;
EXPLAIN SELECT count(*) FROM (SELECT 1 FROM recs r WHERE r.id IN (SELECT recordid FROM new_rows) FOR KEY SHARE OF r) x;
\echo ==== план LATERAL
EXPLAIN SELECT count(*) FROM (SELECT DISTINCT recordid FROM new_rows) n CROSS JOIN LATERAL (SELECT 1 FROM recs r WHERE r.id = n.recordid FOR KEY SHARE) x;
ROLLBACK;

\echo ==== A: внешние ключи, 20000 одиночных вставок
ALTER TABLE vals ADD FOREIGN KEY (recordid) REFERENCES recs(id) ON DELETE CASCADE, ADD FOREIGN KEY (fieldid) REFERENCES flds(id) ON DELETE CASCADE;
DO $$ BEGIN FOR i IN 1..1000 LOOP FOR f IN 21..40 LOOP INSERT INTO vals VALUES (i, f, 'x'); END LOOP; END LOOP; END $$;
\echo ==== A: внешние ключи, 1 млн одним запросом
INSERT INTO vals SELECT r, f, 'x' FROM generate_series(1001, 51000) r, generate_series(21, 40) f;
TRUNCATE vals; ALTER TABLE vals DROP CONSTRAINT vals_recordid_fkey, DROP CONSTRAINT vals_fieldid_fkey;

CREATE TRIGGER t_ins AFTER INSERT ON vals REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION chk_lateral();
\echo ==== B: LATERAL, 20000 одиночных вставок
DO $$ BEGIN FOR i IN 1..1000 LOOP FOR f IN 21..40 LOOP INSERT INTO vals VALUES (i, f, 'x'); END LOOP; END LOOP; END $$;
\echo ==== B: LATERAL, 1 млн одним запросом
INSERT INTO vals SELECT r, f, 'x' FROM generate_series(1001, 51000) r, generate_series(21, 40) f;
\echo ==== B: LATERAL, 1 млн пакетами по 10000 строк
TRUNCATE vals;
DO $$ BEGIN FOR b IN 0..99 LOOP INSERT INTO vals SELECT r, f, 'x' FROM generate_series(1001 + b*500, 1000 + (b+1)*500) r, generate_series(21, 40) f; END LOOP; END $$;
TRUNCATE vals; DROP TRIGGER t_ins ON vals;

CREATE TRIGGER t_ins AFTER INSERT ON vals REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION chk_in();
\echo ==== C: IN с SET, 2000 одиночных вставок (в 10 раз меньше)
DO $$ BEGIN FOR i IN 1..100 LOOP FOR f IN 21..40 LOOP INSERT INTO vals VALUES (i, f, 'x'); END LOOP; END LOOP; END $$;
