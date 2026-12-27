-- Устаревшая статистика ломает план пакета дубля (27.12.2026). Таблицы заполнены, очищены и
-- VACUUM записал «0 строк», затем залиты заново. EXPLAIN пакета: без индекса карты — вложенный
-- цикл, каждое значение против всей карты; с индексом — поиск. Запуск: psql -f pg_stale_plan.sql
-- в пустой тестовой базе (создает таблицы recs и vals). См. collection-ops.md, «Устаревшая статистика».
DROP TABLE IF EXISTS recs, vals;
CREATE TABLE recs(id int PRIMARY KEY, collectionid int, position int) WITH (autovacuum_enabled = false);
CREATE TABLE vals(recordid int, fieldid int, value text, PRIMARY KEY (recordid, fieldid)) WITH (autovacuum_enabled = false);
INSERT INTO recs SELECT g, 2, g FROM generate_series(1, 100000) g;
INSERT INTO vals SELECT r, f, 'v' || r FROM generate_series(1, 100000) r, generate_series(1, 10) f;
DELETE FROM vals; DELETE FROM recs;
VACUUM (TRUNCATE false, ANALYZE) recs; VACUUM (TRUNCATE false, ANALYZE) vals;
SELECT relname, reltuples, relpages FROM pg_class WHERE relname IN ('recs', 'vals');
INSERT INTO recs SELECT g, 1, g FROM generate_series(100001, 200000) g;
INSERT INTO vals SELECT r, f, 'v' || r FROM generate_series(100001, 200000) r, generate_series(1, 10) f;
SELECT relname, reltuples, relpages FROM pg_class WHERE relname IN ('recs', 'vals');
BEGIN;
CREATE TEMP TABLE _dup_rmap AS SELECT id AS old_id, id + 1000000 AS new_id, ROW_NUMBER() OVER (ORDER BY position, id) AS rn FROM recs WHERE collectionid = 1;
\echo === без индекса и статистики
EXPLAIN SELECT m.new_id, fv.fieldid, fv.value FROM vals fv JOIN _dup_rmap m ON m.old_id = fv.recordid WHERE m.rn > 0 AND m.rn <= 10000;
CREATE INDEX ON _dup_rmap (old_id); CREATE INDEX ON _dup_rmap (rn); ANALYZE _dup_rmap;
\echo === с индексом и статистикой
EXPLAIN SELECT m.new_id, fv.fieldid, fv.value FROM vals fv JOIN _dup_rmap m ON m.old_id = fv.recordid WHERE m.rn > 0 AND m.rn <= 10000;
ROLLBACK;
