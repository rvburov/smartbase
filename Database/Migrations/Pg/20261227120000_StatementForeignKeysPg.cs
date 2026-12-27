using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartBase.Database.Migrations.Pg
{
    /// <summary>
    /// Внешние ключи данных записи на PostgreSQL — проверкой на целый запрос вместо построчной.
    /// Касается четырех таблиц, которые ссылаются на запись и свойство: значения (db_field_values),
    /// проекция календаря (calendar_index), связи (db_record_links, со стороны записи-источника) и
    /// оформление ячеек (cell_style). Ключ PostgreSQL проверяется отдельным запросом на КАЖДУЮ
    /// строку: около 20 мкс на проверку. Дубль коллекции в 100 тыс. записей пишет миллион значений
    /// и тратил на эти проверки больше половины своих 78 с, а удаление тех же записей вызывало по
    /// каскадному запросу на запись и таблицу. Замер 27.12.2026 (сервер 3 ядра, PostgreSQL 18,
    /// docs/developer/architecture/performance/collection-ops.md): дубль 78 → 29 с, удаление
    /// 17,8 → 3,8 с, перенос SQLite → PostgreSQL 83 → 28 с, ЦП сервера при дубле 76 → 29 с.
    ///
    /// Правила те же, что у ключей.
    ///  • Вставка или правка ссылки: родитель должен существовать. Триггер после запроса запирает
    ///    всех родителей строк запроса одним запросом (FOR KEY SHARE, как это делает сам ключ) и
    ///    сравнивает число найденных с числом нужных. Не нашлось — ошибка 23503
    ///    (foreign_key_violation), как у ключа. Запирание держит родителя до конца транзакции:
    ///    сосед не удалит запись, к которой мы только что дописали значение. Правка, не тронувшая
    ///    столбцы ссылки (обычная правка значения), ничего не проверяет — как и ключ.
    ///  • Удаление записи или свойства: одним запросом на таблицу удаляются все ссылающиеся строки
    ///    (ON DELETE CASCADE). Каскад записи от удаления коллекции тоже доходит сюда: удаление строк
    ///    db_records каскадом коллекции — отдельный запрос, и триггер срабатывает на него.
    ///
    /// Гонку с соседом закрывает тот же порядок, что у ключа, но только в READ COMMITTED: каждый
    /// запрос триггера берет свежий снимок и видит строку, которую сосед дописал и подтвердил, пока
    /// мы ждали его замок. В REPEATABLE READ и SERIALIZABLE снимок старый, и строка соседа осталась
    /// бы без родителя; ключ в этом случае сам дает отказ сериализации, а триггер так не умеет. Поэтому
    /// каскад в такой транзакции — явная ошибка. Удаления записей и свойств на PostgreSQL идут в
    /// READ COMMITTED (WriteScope, пакетное удаление); тест PgStatementForeignKeysTests это держит.
    ///
    /// Модель EF не меняется: связи и каскады в модели остаются, поэтому пары для SQLite нет — там
    /// ключи проверяются внутри движка и стоят мало. Снимок модели по-прежнему описывает эти
    /// ключи. Будущая миграция, которая тронет их (переименование столбца, смена каскада), должна
    /// работать с триггерами ниже, а не с ограничениями, которых в базе уже нет.
    /// </summary>
    public partial class StatementForeignKeysPg : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Ключи ищутся по таблицам, а не по именам: имя ограничения зависит от того, какой
            // версией EF создана база.
            migrationBuilder.Sql(@"
                DO $$
                DECLARE c record;
                BEGIN
                    FOR c IN SELECT conrelid::regclass AS tbl, conname FROM pg_constraint
                             WHERE contype = 'f'
                               AND conrelid IN ('db_field_values'::regclass, 'calendar_index'::regclass,
                                                'db_record_links'::regclass, 'cell_style'::regclass)
                               AND confrelid IN ('db_records'::regclass, 'db_fields'::regclass)
                    LOOP
                        EXECUTE format('ALTER TABLE %s DROP CONSTRAINT %I', c.tbl, c.conname);
                    END LOOP;
                END
                $$;");

            // Запросы триггеров написаны так, чтобы план не зависел от статистики: проверка идет от
            // строк запроса к родителю (LATERAL — поиск по первичному ключу на каждого родителя), а
            // каскад удаляет по списку id (= ANY — поиск по индексу ссылки). Соединение с таблицей
            // перехода планировщик мог бы развернуть: после очистки и новой заливки статистика
            // говорит «таблица пуста», и тогда родительская таблица проходилась целиком на каждый
            // запрос. Замер 27.12.2026 (200 тыс. записей, 1 млн значений, устаревшая статистика):
            // одиночная вставка значения 92 мс → 0,13 мс (внешний ключ — 0,085 мс), одиночное
            // удаление записи 680 мс → 0,1 мс; миллион значений одним запросом 7 с (ключ — 73 с).
            //
            // Родители строк запроса: запись (recordid) и свойство (fieldid). Ссылку на несколько
            // строк одного родителя считаем один раз (DISTINCT): запирание вернет его тоже один раз.
            migrationBuilder.Sql(@"
                CREATE OR REPLACE FUNCTION sb_check_record_field() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    want bigint;
                    got  bigint;
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF NOT EXISTS (SELECT recordid, fieldid FROM new_rows
                                       EXCEPT SELECT recordid, fieldid FROM old_rows) THEN
                            RETURN NULL;
                        END IF;
                    END IF;
                    SELECT count(DISTINCT recordid) INTO want FROM new_rows;
                    IF want = 0 THEN RETURN NULL; END IF;
                    SELECT count(*) INTO got FROM (SELECT DISTINCT recordid FROM new_rows) n
                        CROSS JOIN LATERAL (SELECT 1 FROM db_records r WHERE r.id = n.recordid FOR KEY SHARE) x;
                    IF got <> want THEN
                        RAISE EXCEPTION USING ERRCODE = 'foreign_key_violation',
                            MESSAGE = format('%s: строка ссылается на удаленную запись', TG_TABLE_NAME);
                    END IF;
                    SELECT count(DISTINCT fieldid) INTO want FROM new_rows;
                    SELECT count(*) INTO got FROM (SELECT DISTINCT fieldid FROM new_rows) n
                        CROSS JOIN LATERAL (SELECT 1 FROM db_fields f WHERE f.id = n.fieldid FOR KEY SHARE) x;
                    IF got <> want THEN
                        RAISE EXCEPTION USING ERRCODE = 'foreign_key_violation',
                            MESSAGE = format('%s: строка ссылается на удаленное свойство', TG_TABLE_NAME);
                    END IF;
                    RETURN NULL;
                END
                $$;");

            // Связь: запись-источник (fromrecordid) и свойство (fieldid). Цель связи (torecordid)
            // ключа не имеет с AddCrossDbLinksPg: она может лежать в другой базе.
            migrationBuilder.Sql(@"
                CREATE OR REPLACE FUNCTION sb_check_link() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    want bigint;
                    got  bigint;
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF NOT EXISTS (SELECT fromrecordid, fieldid FROM new_rows
                                       EXCEPT SELECT fromrecordid, fieldid FROM old_rows) THEN
                            RETURN NULL;
                        END IF;
                    END IF;
                    SELECT count(DISTINCT fromrecordid) INTO want FROM new_rows;
                    IF want = 0 THEN RETURN NULL; END IF;
                    SELECT count(*) INTO got FROM (SELECT DISTINCT fromrecordid FROM new_rows) n
                        CROSS JOIN LATERAL (SELECT 1 FROM db_records r WHERE r.id = n.fromrecordid FOR KEY SHARE) x;
                    IF got <> want THEN
                        RAISE EXCEPTION USING ERRCODE = 'foreign_key_violation',
                            MESSAGE = 'db_record_links: связь ссылается на удаленную запись';
                    END IF;
                    SELECT count(DISTINCT fieldid) INTO want FROM new_rows;
                    SELECT count(*) INTO got FROM (SELECT DISTINCT fieldid FROM new_rows) n
                        CROSS JOIN LATERAL (SELECT 1 FROM db_fields f WHERE f.id = n.fieldid FOR KEY SHARE) x;
                    IF got <> want THEN
                        RAISE EXCEPTION USING ERRCODE = 'foreign_key_violation',
                            MESSAGE = 'db_record_links: связь ссылается на удаленное свойство';
                    END IF;
                    RETURN NULL;
                END
                $$;");

            migrationBuilder.Sql(@"
                CREATE OR REPLACE FUNCTION sb_check_cell_style() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    want bigint;
                    got  bigint;
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF NOT EXISTS (SELECT recordid FROM new_rows EXCEPT SELECT recordid FROM old_rows) THEN
                            RETURN NULL;
                        END IF;
                    END IF;
                    SELECT count(DISTINCT recordid) INTO want FROM new_rows;
                    IF want = 0 THEN RETURN NULL; END IF;
                    SELECT count(*) INTO got FROM (SELECT DISTINCT recordid FROM new_rows) n
                        CROSS JOIN LATERAL (SELECT 1 FROM db_records r WHERE r.id = n.recordid FOR KEY SHARE) x;
                    IF got <> want THEN
                        RAISE EXCEPTION USING ERRCODE = 'foreign_key_violation',
                            MESSAGE = 'cell_style: оформление ссылается на удаленную запись';
                    END IF;
                    RETURN NULL;
                END
                $$;");

            // Каскады. Проверка уровня изоляции — см. описание класса.
            migrationBuilder.Sql(@"
                CREATE OR REPLACE FUNCTION sb_cascade_records() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    ids integer[] := ARRAY(SELECT id FROM old_rows);
                BEGIN
                    IF cardinality(ids) = 0 THEN RETURN NULL; END IF;
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION USING ERRCODE = 'object_not_in_prerequisite_state',
                            MESSAGE = 'Удаление записей на PostgreSQL выполняется только в READ COMMITTED';
                    END IF;
                    DELETE FROM db_field_values v WHERE v.recordid = ANY (ids);
                    DELETE FROM calendar_index c WHERE c.recordid = ANY (ids);
                    DELETE FROM db_record_links l WHERE l.fromrecordid = ANY (ids);
                    DELETE FROM cell_style s WHERE s.recordid = ANY (ids);
                    RETURN NULL;
                END
                $$;");

            migrationBuilder.Sql(@"
                CREATE OR REPLACE FUNCTION sb_cascade_fields() RETURNS trigger
                LANGUAGE plpgsql AS $$
                DECLARE
                    ids integer[] := ARRAY(SELECT id FROM old_rows);
                BEGIN
                    IF cardinality(ids) = 0 THEN RETURN NULL; END IF;
                    IF current_setting('transaction_isolation') <> 'read committed' THEN
                        RAISE EXCEPTION USING ERRCODE = 'object_not_in_prerequisite_state',
                            MESSAGE = 'Удаление свойств на PostgreSQL выполняется только в READ COMMITTED';
                    END IF;
                    DELETE FROM db_field_values v WHERE v.fieldid = ANY (ids);
                    DELETE FROM calendar_index c WHERE c.fieldid = ANY (ids);
                    DELETE FROM db_record_links l WHERE l.fieldid = ANY (ids);
                    RETURN NULL;
                END
                $$;");

            migrationBuilder.Sql(@"
                CREATE TRIGGER tr_db_field_values_parents_insert
                AFTER INSERT ON db_field_values REFERENCING NEW TABLE AS new_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_check_record_field();
                CREATE TRIGGER tr_db_field_values_parents_update
                AFTER UPDATE ON db_field_values REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_check_record_field();

                CREATE TRIGGER tr_calendar_index_parents_insert
                AFTER INSERT ON calendar_index REFERENCING NEW TABLE AS new_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_check_record_field();
                CREATE TRIGGER tr_calendar_index_parents_update
                AFTER UPDATE ON calendar_index REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_check_record_field();

                CREATE TRIGGER tr_db_record_links_parents_insert
                AFTER INSERT ON db_record_links REFERENCING NEW TABLE AS new_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_check_link();
                CREATE TRIGGER tr_db_record_links_parents_update
                AFTER UPDATE ON db_record_links REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_check_link();

                CREATE TRIGGER tr_cell_style_parents_insert
                AFTER INSERT ON cell_style REFERENCING NEW TABLE AS new_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_check_cell_style();
                CREATE TRIGGER tr_cell_style_parents_update
                AFTER UPDATE ON cell_style REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_check_cell_style();

                CREATE TRIGGER tr_db_records_cascade
                AFTER DELETE ON db_records REFERENCING OLD TABLE AS old_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_cascade_records();
                CREATE TRIGGER tr_db_fields_cascade
                AFTER DELETE ON db_fields REFERENCING OLD TABLE AS old_rows
                FOR EACH STATEMENT EXECUTE FUNCTION sb_cascade_fields();");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DropTriggersSql);
            migrationBuilder.Sql(RestoreForeignKeysSql);
        }

        // Возврат к внешним ключам. Отдельными константами: бенчмарк collops --bulk ставит прежнюю
        // схему на свою базу и сравнивает заливку с ней.
        internal const string DropTriggersSql = @"
                DROP TRIGGER IF EXISTS tr_db_fields_cascade ON db_fields;
                DROP TRIGGER IF EXISTS tr_db_records_cascade ON db_records;
                DROP TRIGGER IF EXISTS tr_cell_style_parents_update ON cell_style;
                DROP TRIGGER IF EXISTS tr_cell_style_parents_insert ON cell_style;
                DROP TRIGGER IF EXISTS tr_db_record_links_parents_update ON db_record_links;
                DROP TRIGGER IF EXISTS tr_db_record_links_parents_insert ON db_record_links;
                DROP TRIGGER IF EXISTS tr_calendar_index_parents_update ON calendar_index;
                DROP TRIGGER IF EXISTS tr_calendar_index_parents_insert ON calendar_index;
                DROP TRIGGER IF EXISTS tr_db_field_values_parents_update ON db_field_values;
                DROP TRIGGER IF EXISTS tr_db_field_values_parents_insert ON db_field_values;
                DROP FUNCTION IF EXISTS sb_cascade_fields();
                DROP FUNCTION IF EXISTS sb_cascade_records();
                DROP FUNCTION IF EXISTS sb_check_cell_style();
                DROP FUNCTION IF EXISTS sb_check_link();
                DROP FUNCTION IF EXISTS sb_check_record_field();";

        internal const string RestoreForeignKeysSql = @"
                ALTER TABLE db_field_values ADD CONSTRAINT ""FK_db_field_values_db_records_recordid""
                    FOREIGN KEY (recordid) REFERENCES db_records (id) ON DELETE CASCADE;
                ALTER TABLE db_field_values ADD CONSTRAINT ""FK_db_field_values_db_fields_fieldid""
                    FOREIGN KEY (fieldid) REFERENCES db_fields (id) ON DELETE CASCADE;
                ALTER TABLE calendar_index ADD CONSTRAINT ""FK_calendar_index_db_records_recordid""
                    FOREIGN KEY (recordid) REFERENCES db_records (id) ON DELETE CASCADE;
                ALTER TABLE calendar_index ADD CONSTRAINT ""FK_calendar_index_db_fields_fieldid""
                    FOREIGN KEY (fieldid) REFERENCES db_fields (id) ON DELETE CASCADE;
                ALTER TABLE db_record_links ADD CONSTRAINT ""FK_db_record_links_db_records_fromrecordid""
                    FOREIGN KEY (fromrecordid) REFERENCES db_records (id) ON DELETE CASCADE;
                ALTER TABLE db_record_links ADD CONSTRAINT ""FK_db_record_links_db_fields_fieldid""
                    FOREIGN KEY (fieldid) REFERENCES db_fields (id) ON DELETE CASCADE;
                ALTER TABLE cell_style ADD CONSTRAINT ""FK_cell_style_db_records_recordid""
                    FOREIGN KEY (recordid) REFERENCES db_records (id) ON DELETE CASCADE;";
    }
}
