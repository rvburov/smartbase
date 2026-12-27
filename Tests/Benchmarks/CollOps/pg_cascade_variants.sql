-- Варианты каскада удаления триггером на целый запрос (27.12.2026): USING с таблицей перехода и
-- = ANY (выбран) против внешнего ключа. Запускать после pg_check_variants.sql (схема tv).
\timing on
SET search_path = tv;
DROP TRIGGER IF EXISTS t_ins ON vals; TRUNCATE vals;
CREATE OR REPLACE FUNCTION chk_any() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE want bigint; got bigint; ids int[];
BEGIN
  ids := ARRAY(SELECT DISTINCT recordid FROM new_rows);
  want := cardinality(ids);
  IF want = 0 THEN RETURN NULL; END IF;
  SELECT count(*) INTO got FROM (SELECT 1 FROM recs r WHERE r.id = ANY (ids) FOR KEY SHARE OF r) x;
  IF got <> want THEN RAISE EXCEPTION USING ERRCODE = 'foreign_key_violation', MESSAGE = 'rec'; END IF;
  ids := ARRAY(SELECT DISTINCT fieldid FROM new_rows);
  SELECT count(*) INTO got FROM (SELECT 1 FROM flds f WHERE f.id = ANY (ids) FOR KEY SHARE OF f) x;
  IF got <> cardinality(ids) THEN RAISE EXCEPTION USING ERRCODE = 'foreign_key_violation', MESSAGE = 'fld'; END IF;
  RETURN NULL;
END $$;
CREATE TRIGGER t_ins AFTER INSERT ON vals REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION chk_any();
\echo ==== D: ANY, 20000 одиночных вставок
DO $$ BEGIN FOR i IN 1..1000 LOOP FOR f IN 21..40 LOOP INSERT INTO vals VALUES (i, f, 'x'); END LOOP; END LOOP; END $$;
\echo ==== D: ANY, 1 млн одним запросом
INSERT INTO vals SELECT r, f, 'x' FROM generate_series(1001, 51000) r, generate_series(21, 40) f;
\echo ==== D: ANY, ошибка на отсутствующей записи
INSERT INTO vals VALUES (999999, 21, 'x');
DROP TRIGGER t_ins ON vals;
-- устаревшая статистика у vals: очистка и VACUUM записывают 0 строк, затем заливка
DELETE FROM vals; VACUUM (TRUNCATE false, ANALYZE) vals;
INSERT INTO vals SELECT r, f, 'x' FROM generate_series(1, 51000) r, generate_series(21, 40) f;
SELECT relname, reltuples, relpages FROM pg_class WHERE relname = 'vals' AND relnamespace = 'tv'::regnamespace;

CREATE FUNCTION casc_using() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN DELETE FROM vals v USING old_rows o WHERE v.recordid = o.id; RETURN NULL; END $$;
CREATE FUNCTION casc_any() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN DELETE FROM vals v WHERE v.recordid = ANY (ARRAY(SELECT id FROM old_rows)); RETURN NULL; END $$;

\echo ==== план USING при устаревшей статистике
BEGIN; CREATE TEMP TABLE old_rows AS SELECT 5 AS id;
EXPLAIN DELETE FROM vals v USING old_rows o WHERE v.recordid = o.id;
\echo ==== план ANY
EXPLAIN DELETE FROM vals v WHERE v.recordid = ANY (ARRAY(SELECT id FROM old_rows));
ROLLBACK;

CREATE TRIGGER t_del AFTER DELETE ON recs REFERENCING OLD TABLE AS old_rows FOR EACH STATEMENT EXECUTE FUNCTION casc_any();
\echo ==== E: ANY, 1000 одиночных удалений записей
DO $$ BEGIN FOR i IN 1..1000 LOOP DELETE FROM recs WHERE id = i; END LOOP; END $$;
\echo ==== E: ANY, 50000 записей пакетами по 10000
DO $$ BEGIN FOR b IN 0..4 LOOP DELETE FROM recs WHERE id > 1000 + b*10000 AND id <= 1000 + (b+1)*10000; END LOOP; END $$;
SELECT count(*) AS left_vals FROM vals;
DROP TRIGGER t_del ON recs;
INSERT INTO recs SELECT g FROM generate_series(1, 51000) g ON CONFLICT DO NOTHING;
INSERT INTO vals SELECT r, f, 'x' FROM generate_series(1, 51000) r, generate_series(21, 40) f;
DELETE FROM vals WHERE false; -- без изменений статистики
CREATE TRIGGER t_del AFTER DELETE ON recs REFERENCING OLD TABLE AS old_rows FOR EACH STATEMENT EXECUTE FUNCTION casc_using();
\echo ==== F: USING, 100 одиночных удалений записей (в 10 раз меньше)
DO $$ BEGIN FOR i IN 1..100 LOOP DELETE FROM recs WHERE id = i; END LOOP; END $$;
DROP TRIGGER t_del ON recs;
\echo ==== G: внешний ключ, 1000 одиночных удалений и 50000 пакетами
ALTER TABLE vals ADD FOREIGN KEY (recordid) REFERENCES recs(id) ON DELETE CASCADE NOT VALID;
DO $$ BEGIN FOR i IN 101..1100 LOOP DELETE FROM recs WHERE id = i; END LOOP; END $$;
DO $$ BEGIN FOR b IN 0..4 LOOP DELETE FROM recs WHERE id > 1100 + b*10000 AND id <= 1100 + (b+1)*10000; END LOOP; END $$;
