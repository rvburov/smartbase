using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SmartBase.Database.Migrations.Pg
{
    /// <inheritdoc />
    public partial class JournalScopePg : Migration
    {
        // Одно обращение на команду, независимо от числа строк. Когда из базы ничего
        // не переносят, таблицу изменений вообще не читаем. На время переноса источник
        // удерживает исключительный замок на номерах своих коллекций (MoveSourceGuard).
        private static readonly string[] Tables =
        [
            "db_groups", "db_collections", "db_fields", "db_records", "db_field_values",
            "db_record_links", "calendar_index", "ui_col_widths", "ui_row_heights",
            "ui_collection_settings", "column_meta", "record_display", "cell_style",
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "scopejson",
                table: "change_log",
                type: "text",
                nullable: true);

            migrationBuilder.Sql("""
                INSERT INTO db_meta(key, value) VALUES ('move.revision', ''), ('move.undo', '');

                CREATE FUNCTION sb_move_guard() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE affected text; cid integer; moving boolean;
                        blocked integer[]; branches integer[]; revision text;
                BEGIN
                    moving := NOT pg_try_advisory_xact_lock_shared(1396854093, 0);
                    IF moving THEN SELECT value INTO revision FROM db_meta WHERE key = 'move.revision'; END IF;
                    -- В стабильном снимке одного повторного SELECT недостаточно:
                    -- старый снимок не видит даже уже подтвержденный маркер. Если
                    -- перенос попал в этот промежуток, сервер даст 40001 (повтор).
                    IF current_setting('transaction_isolation') IN ('repeatable read','serializable') THEN
                        PERFORM 1 FROM db_meta WHERE key = 'move.revision' FOR SHARE;
                        IF NOT FOUND THEN
                            RAISE EXCEPTION 'Не удалось проверить версию переноса.' USING ERRCODE = '55006';
                        END IF;
                    END IF;
                    -- Между фиксацией переноса и удалением последнего пакета старое
                    -- окно еще может писать в источник. Перепроверяем в конце самой
                    -- команды, включая команды, начатые до окончания копирования.
                    -- Синхронный перенос может компенсировать только нетронутую
                    -- копию. Включаем проверку в тот же запрос по метаданным.
                    IF EXISTS (SELECT 1 FROM db_meta WHERE (key = 'move.undo' AND value <> '')
                                OR (TG_OP <> 'DELETE' AND key LIKE 'pending.moved.%')) THEN
                        UPDATE db_meta SET value = '' WHERE key = 'move.undo' AND value <> '';
                        -- После ожидания предыдущей транзакции перечитываем состав
                        -- скрытых коллекций. Удаление самих скрытых строк допустимо.
                        IF TG_OP = 'DELETE' AND NOT moving THEN RETURN NULL; END IF;
                        WITH RECURSIVE hidden(id) AS (
                            SELECT (value::jsonb->>'target')::integer FROM db_meta WHERE key LIKE 'pending.moved.group.%'
                            UNION SELECT g.id FROM db_groups g JOIN hidden h ON g.parentid = h.id
                        )
                        SELECT ARRAY(SELECT id FROM hidden),
                               ARRAY(SELECT (value::jsonb->>'target')::integer FROM db_meta WHERE key LIKE 'pending.moved.collection.%'
                                     UNION SELECT c.id FROM db_collections c JOIN hidden h ON c.groupid = h.id)
                        INTO branches, blocked;
                        IF TG_OP = 'DELETE' THEN branches := NULL; blocked := NULL; END IF;
                    ELSIF NOT moving THEN RETURN NULL;
                    END IF;
                    IF TG_TABLE_NAME IN ('db_groups','db_collections')
                       AND NOT pg_try_advisory_xact_lock_shared(1396854093, -1) THEN
                        RAISE EXCEPTION 'Выполняется перенос группы. Повторите изменение структуры после его окончания.' USING ERRCODE = '55006';
                    END IF;
                    IF TG_OP = 'INSERT' THEN affected := 'SELECT * FROM new_rows';
                    ELSIF TG_OP = 'DELETE' THEN affected := 'SELECT * FROM old_rows';
                    ELSE affected := 'SELECT * FROM old_rows UNION ALL SELECT * FROM new_rows';
                    END IF;
                    IF TG_TABLE_NAME IN ('db_groups','db_collections') AND cardinality(branches) > 0 THEN
                        FOR cid IN EXECUTE
                            CASE WHEN TG_TABLE_NAME = 'db_groups'
                                THEN 'SELECT id FROM (' || affected || ') q UNION SELECT parentid FROM (' || affected || ') q'
                                ELSE 'SELECT DISTINCT groupid FROM (' || affected || ') q' END
                        LOOP
                            IF cid = ANY(branches) THEN
                                RAISE EXCEPTION 'Группа удаляется. Обновите список коллекций.' USING ERRCODE = '55006';
                            END IF;
                        END LOOP;
                    END IF;
                    IF TG_TABLE_NAME = 'db_groups' THEN
                        IF moving AND (SELECT value FROM db_meta WHERE key = 'move.revision') IS DISTINCT FROM revision THEN
                            RAISE EXCEPTION 'Пока шла запись, изменился состав базы. Повторите запись.' USING ERRCODE = '40001';
                        END IF;
                        RETURN NULL;
                    ELSIF TG_TABLE_NAME = 'db_collections' THEN
                        affected := 'SELECT DISTINCT id FROM (' || affected || ') q';
                    ELSIF TG_TABLE_NAME = 'db_field_values' THEN
                        affected := 'SELECT DISTINCT r.collectionid FROM (' || affected || ') q JOIN db_records r ON r.id = q.recordid';
                    ELSIF TG_TABLE_NAME = 'db_record_links' THEN
                        -- У локальной ссылки встречаются как ноль, так и
                        -- собственный номер базы. Совпадение номера записи
                        -- в другой базе не должно блокировать ее редактирование.
                        affected := 'SELECT DISTINCT r.collectionid FROM (' || affected || ') q
                            JOIN db_records r ON r.id = q.fromrecordid OR
                                (r.id = q.torecordid AND q.targetdbid IN
                                   (0, (SELECT value::integer FROM db_meta WHERE key = ''relation.base'')))';
                    ELSE
                        affected := 'SELECT DISTINCT collectionid FROM (' || affected || ') q';
                    END IF;
                    FOR cid IN EXECUTE affected LOOP
                        IF cid = ANY(blocked) OR (moving AND NOT pg_try_advisory_xact_lock_shared(1396854093, cid)) THEN
                            RAISE EXCEPTION 'Коллекция переносится или удаляется. Обновите список коллекций.' USING ERRCODE = '55006';
                        END IF;
                    END LOOP;
                    -- Перенос мог завершиться между первым чтением и проверкой
                    -- номеров коллекций. Свободный замок в этот момент не доказывает,
                    -- что запись по-прежнему допустима.
                    IF moving AND (SELECT value FROM db_meta WHERE key = 'move.revision') IS DISTINCT FROM revision THEN
                        RAISE EXCEPTION 'Пока шла запись, изменился состав базы. Повторите запись.' USING ERRCODE = '40001';
                    END IF;
                    RETURN NULL;
                END $$;
                """);
            foreach (var table in Tables)
                migrationBuilder.Sql($"""
                    CREATE TRIGGER sb_move_insert AFTER INSERT ON {table}
                        REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION sb_move_guard();
                    CREATE TRIGGER sb_move_update AFTER UPDATE ON {table}
                        REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION sb_move_guard();
                    CREATE TRIGGER sb_move_delete AFTER DELETE ON {table}
                        REFERENCING OLD TABLE AS old_rows FOR EACH STATEMENT EXECUTE FUNCTION sb_move_guard();
                    """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var table in Tables)
                migrationBuilder.Sql($"""
                    DROP TRIGGER sb_move_insert ON {table};
                    DROP TRIGGER sb_move_update ON {table};
                    DROP TRIGGER sb_move_delete ON {table};
                    """);
            migrationBuilder.Sql("DROP FUNCTION sb_move_guard();");
            migrationBuilder.Sql("DELETE FROM db_meta WHERE key IN ('move.revision','move.undo');");
            migrationBuilder.DropColumn(
                name: "scopejson",
                table: "change_log");
        }
    }
}
