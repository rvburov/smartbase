using Microsoft.EntityFrameworkCore;
using Npgsql;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

public sealed class MoveSourceGuardTests
{
    [Theory]
    [InlineData(20, 10_000, false, 10_000)]
    [InlineData(1_000, 10_000, false, 200)]
    [InlineData(1_000, 10_000, true, 1_000)]
    [InlineData(1_000, 17, true, 17)]
    [InlineData(0, 100_000, false, 10_000)]
    [InlineData(int.MaxValue, 10, false, 1)]
    public void Move_limits_values_as_well_as_records(int fields, int requested, bool pg, int expected)
    {
        Assert.Equal(expected, ConstructorRepository.MovePageSize(requested, fields, pg));
        Assert.Throws<ArgumentOutOfRangeException>(() => ConstructorRepository.MovePageSize(0, fields, pg));
    }

    [SkippableTheory]
    [InlineData("sqlite", "postgres")]
    [InlineData("postgres", "postgres")]
    [InlineData("postgres", "sqlite")]
    public void Moving_multiple_pages_preserves_long_escaped_values_and_dates(string origin, string destination)
    {
        using var src = new MultiUserTestDatabase(origin);
        using var dst = new MultiUserTestDatabase(destination);
        var col = SampleData.AddCollection(src.Repo, "Поток").Id!.Value;
        var text = SampleData.AddField(src.Repo, col, "Код").Id!.Value;
        var date = SampleData.AddCalendarDateField(src.Repo, col, position: 2000).Id!.Value;
        var expected = new Dictionary<string, string[]>();
        for (var i = 0; i < 5; i++)
        {
            var title = $"Строка {i}";
            var row = SampleData.AddRecord(src.Repo, col, title, (5 - i) * 1000).Id!.Value;
            var payload = $"{i}\t\\N\r\n{new string('Я', 65_536 + i)}";
            var day = $"2026-12-2{i}";
            src.Repo.SetFieldValue(row, text, payload);
            src.Repo.SetFieldValue(row, date, day);
            expected.Add(title, [payload, day]);
        }

        var moved = dst.Repo.MoveCollectionIsolated(src.Path, col, null, batchSize: 2,
            sourceDbId: src.Repo.EnsureRelationBaseId(), targetDbId: dst.Repo.EnsureRelationBaseId());
        using var after = dst.OpenContext();
        var rows = after.DbRecords.Where(r => r.CollectionId == moved).OrderBy(r => r.Position).ToArray();
        Assert.Equal(expected.Keys.Reverse(), rows.Select(r => r.Title));
        foreach (var row in rows)
        {
            var actual = after.DbFieldValues.Where(v => v.RecordId == row.Id).Select(v => v.Value).ToArray();
            Assert.Equal(expected[row.Title].Order(), actual.Order());
            var index = after.CalendarIndex.Single(c => c.RecordId == row.Id && c.CollectionId == moved);
            Assert.StartsWith(expected[row.Title][1], index.StartIso);
        }
        Assert.Null(src.Repo.GetCollection(col));
    }

    [SkippableTheory]
    [InlineData("sqlite", "sqlite")]
    [InlineData("postgres", "sqlite")]
    [InlineData("sqlite", "postgres")]
    [InlineData("postgres", "postgres")]
    public void Move_confirms_the_destination_durably_before_removing_the_source(string origin, string destination)
    {
        using var src = new MultiUserTestDatabase(origin);
        using var dst = new MultiUserTestDatabase(destination);
        var root = src.Repo.AddGroup(new DbGroup { Name = "Ветка" }).Id!.Value;
        var branch = SampleData.AddCollection(src.Repo, "Внутри", root).Id!.Value;
        var col = SampleData.AddCollection(src.Repo, "Отдельно").Id!.Value;
        var keep = SampleData.AddCollection(src.Repo, "Остается").Id!.Value;
        SampleData.AddRecord(src.Repo, branch, "В группе");
        SampleData.AddRecord(src.Repo, col, "В коллекции");
        int single = SampleData.AddRecord(src.Repo, keep, "Одна запись").Id!.Value;
        int into = SampleData.AddCollection(dst.Repo, "Приемник").Id!.Value;
        int fromId = src.Repo.EnsureRelationBaseId(), toId = dst.Repo.EnsureRelationBaseId();
        // Имитируем сервер с выключенным ожиданием записи. Проверка именно в транзакции,
        // где копия становится доступна. Первая порция еще под маркером и может быть обычной.
        var path = destination == "postgres"
            ? new NpgsqlConnectionStringBuilder(dst.Path) { Options = "-c synchronous_commit=off" }.ConnectionString
            : dst.Path;
        using var ctx = new Database.AppDbContext(path);
        if (ctx.IsPostgres)
        {
            ctx.Database.ExecuteSqlRaw("""
                CREATE FUNCTION test_confirm_move() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF current_setting('synchronous_commit') <> 'on' THEN
                        RAISE EXCEPTION 'Нет подтверждения записи';
                    END IF;
                    RETURN NULL;
                END $$;
                CREATE TRIGGER test_publish AFTER DELETE ON db_meta FOR EACH ROW
                    WHEN (OLD.key LIKE 'pending.move.%') EXECUTE FUNCTION test_confirm_move();
                """);
        }
        else
        {
            ctx.Database.ExecuteSqlRaw("""
                CREATE TRIGGER test_publish BEFORE DELETE ON db_meta
                WHEN OLD.key LIKE 'pending.move.%' AND (SELECT synchronous FROM pragma_synchronous) < 2
                BEGIN SELECT RAISE(ABORT, 'Нет подтверждения записи'); END;
                """);
        }
        var target = new ConstructorRepository(ctx);
        Assert.True(target.MoveCollectionIsolated(src.Path, col, null, sourceDbId: fromId, targetDbId: toId) > 0);
        Assert.True(target.MoveGroupIsolated(src.Path, root, null, sourceDbId: fromId, targetDbId: toId) > 0);
        ctx.Database.ExecuteSqlRaw(ctx.IsPostgres
            ? "CREATE TRIGGER test_row AFTER INSERT ON db_records FOR EACH ROW EXECUTE FUNCTION test_confirm_move();"
            : """
                CREATE TRIGGER test_row BEFORE INSERT ON db_records
                WHEN (SELECT synchronous FROM pragma_synchronous) < 2
                BEGIN SELECT RAISE(ABORT, 'Нет подтверждения записи'); END;
                """);
        Assert.Single(target.MoveRecordsToCollectionIsolated(src.Path, keep, [single], into, false, fromId, toId));
        using var check = src.OpenContext();
        Assert.False(check.DbRecords.Any());
        Assert.Equal(new[] { "В коллекции", "В группе", "Одна запись" },
            ctx.DbRecords.AsNoTracking().OrderBy(r => r.Id).Select(r => r.Title).ToArray());
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void A_group_changed_while_waiting_neither_moves_nor_marks_new_members_for_deletion(string profile)
    {
        using var src = new MultiUserTestDatabase(profile);
        using var dst = new TempDatabase(dbId: 2, name: "приемник");
        var root = src.Repo.AddGroup(new DbGroup { Name = "Ветка" }).Id!.Value;
        var first = SampleData.AddCollection(src.Repo, "Первая", root).Id!.Value;
        SampleData.AddRecord(src.Repo, first, "В выборе");
        var approved = src.Repo.CollectionIdsInGroup(root);
        using var writer = src.OpenContext();
        var neighbour = new ConstructorRepository(writer);
        var sub = neighbour.AddGroup(new DbGroup { Name = "Позже", ParentId = root }).Id!.Value;
        var extra = SampleData.AddCollection(neighbour, "Вторая", sub).Id!.Value;
        SampleData.AddRecord(neighbour, extra, "Вне выбора");
        Assert.Throws<DbUpdateConcurrencyException>(() => dst.Constructor.MoveApprovedGroup(
            src.Path, root, null, approved, sourceDbId: src.Repo.RelationBaseId, targetDbId: dst.LinkId));
        Assert.Throws<DbUpdateConcurrencyException>(() => src.Repo.MarkGroupForDelete(root, approved));
        Assert.Empty(dst.Constructor.GetAllGroups());
        Assert.Empty(dst.Constructor.GetAllCollections());
        Assert.NotNull(src.Repo.GetCollection(first));
        Assert.NotNull(src.Repo.GetCollection(extra));
        Assert.Equal(1, src.Repo.CountRecords(first));
        Assert.Equal(1, src.Repo.CountRecords(extra));

        var current = src.Repo.CollectionIdsInGroup(root);
        var mark = src.Repo.MarkGroupForDelete(root, current);
        Assert.Null(src.Repo.GetCollection(extra));
        src.Repo.UnmarkForDelete(mark);
        Assert.NotNull(src.Repo.GetCollection(extra));
    }

    [SkippableTheory]
    [InlineData("sqlite", "sqlite", false)]
    [InlineData("postgres", "sqlite", false)]
    [InlineData("sqlite", "postgres", false)]
    [InlineData("postgres", "postgres", false)]
    [InlineData("sqlite", "sqlite", true)]
    [InlineData("postgres", "postgres", true)]
    public void Move_confirms_earlier_batches_are_still_in_the_target(string origin, string destination, bool field)
    {
        using var src = new MultiUserTestDatabase(origin);
        using var dst = new MultiUserTestDatabase(destination);
        var col = SampleData.AddCollection(src.Repo, "Переезд").Id!.Value;
        var text = SampleData.AddField(src.Repo, col, "Код").Id!.Value;
        var first = SampleData.AddRecord(src.Repo, col, "Первая строка").Id!.Value;
        src.Repo.SetFieldValue(first, text, "Контроль");
        SampleData.AddRecord(src.Repo, col, "Вторая строка");
        var sourceId = src.Repo.EnsureRelationBaseId();
        var destId = dst.Repo.EnsureRelationBaseId();
        var changed = false;
        using var other = dst.OpenContext();
        var probe = new Progress(done =>
        {
            if (changed || done != 2) return;
            // Клиент не открывает скрытую копию. Имитируем внешнюю правку
            // после фиксации последней порции перед публикацией.
            Assert.DoesNotContain(dst.Repo.GetAllCollections(), c => c.Name == "Переезд");
            var to = other.DbCollections.AsNoTracking().Single(c => c.Name == "Переезд").Id;
            var n = field
                ? other.DbFields.Where(f => f.CollectionId == to && f.Name == "Код").ExecuteDelete()
                : other.DbRecords.Where(r => r.CollectionId == to && r.Title == "Первая строка").ExecuteDelete();
            Assert.Equal(1, n);
            changed = true;
        });
        Assert.Throws<ConstructorRepository.CopyChangedException>(() =>
            dst.Repo.MoveCollectionIsolated(src.Path, col, null, probe, batchSize: 1,
                sourceDbId: sourceId, targetDbId: destId));
        Assert.True(changed);
        using var real = src.OpenContext();
        Assert.NotNull(new ConstructorRepository(real).GetCollection(col));
        Assert.Equal(2, real.DbRecords.Count(r => r.CollectionId == col));
        Assert.Equal("Контроль", real.DbFieldValues.Single(v => v.FieldId == text && v.RecordId == first).Value);
        Assert.False(other.DbCollections.Any(c => c.Name == "Переезд"));
    }

    [SkippableTheory]
    [InlineData("sqlite", "sqlite", "value")]
    [InlineData("sqlite", "sqlite", "date")]
    [InlineData("postgres", "postgres", "value")]
    [InlineData("postgres", "postgres", "date")]
    [InlineData("sqlite", "postgres", "value")]
    [InlineData("postgres", "sqlite", "date")]
    public void Move_detects_partial_data_loss_even_if_the_row_and_column_survived(
        string origin, string destination, string missing)
    {
        using var src = new MultiUserTestDatabase(origin);
        using var dst = new MultiUserTestDatabase(destination);
        var col = SampleData.AddCollection(src.Repo, "Переезд").Id!.Value;
        var text = SampleData.AddField(src.Repo, col, "Код").Id!.Value;
        var date = SampleData.AddCalendarDateField(src.Repo, col, position: 2000).Id!.Value;
        var first = SampleData.AddRecord(src.Repo, col, "Первая строка").Id!.Value;
        src.Repo.SetFieldValue(first, text, "Контроль");
        src.Repo.SetFieldValue(first, date, "2026-12-21");
        SampleData.AddRecord(src.Repo, col, "Вторая строка", 2000);
        using var other = dst.OpenContext();
        var changed = false;
        var probe = new Progress(done =>
        {
            if (changed || done != 2) return;
            var to = other.DbCollections.AsNoTracking().Single(c => c.Name == "Переезд").Id;
            var id = other.DbRecords.AsNoTracking().Single(r => r.Title == "Первая строка" && r.CollectionId == to).Id;
            var n = missing == "date"
                ? other.CalendarIndex.Where(v => v.CollectionId == to && v.RecordId == id).ExecuteDelete()
                : other.DbFieldValues.Where(v => v.RecordId == id && v.Value == "Контроль").ExecuteDelete();
            Assert.Equal(1, n);
            changed = true;
        });
        Assert.Throws<ConstructorRepository.CopyChangedException>(() =>
            dst.Repo.MoveCollectionIsolated(src.Path, col, null, probe, batchSize: 1,
                sourceDbId: src.Repo.EnsureRelationBaseId(), targetDbId: dst.Repo.EnsureRelationBaseId()));
        Assert.True(changed);
        using var real = src.OpenContext();
        Assert.Equal(2, real.DbRecords.Count(r => r.CollectionId == col));
        Assert.Equal("Контроль", real.DbFieldValues.Single(v => v.FieldId == text && v.RecordId == first).Value);
        Assert.Equal(1, real.CalendarIndex.Count(v => v.RecordId == first && v.FieldId == date));
        Assert.False(other.DbCollections.Any(c => c.Name == "Переезд"));
    }

    [SkippableTheory]
    [InlineData("sqlite", "sqlite")]
    [InlineData("postgres", "postgres")]
    public void Move_does_not_remove_the_source_when_the_receiver_ignores_an_edge(string origin, string destination)
    {
        using var src = new MultiUserTestDatabase(origin);
        using var dst = new MultiUserTestDatabase(destination);
        var col = SampleData.AddCollection(src.Repo, "Две записи").Id!.Value;
        var link = src.Repo.AddField(new DbField
        {
            CollectionId = col, Name = "Сосед", FieldType = "relation",
            ConfigJson = new RelationConfig(col, false).ToConfigJson()
        }).Id!.Value;
        var first = SampleData.AddRecord(src.Repo, col, "Первая строка").Id!.Value;
        var second = SampleData.AddRecord(src.Repo, col, "Вторая строка", 2000).Id!.Value;
        src.Repo.SetLinks(link, first, [second]);
        using var other = dst.OpenContext();
        if (other.IsPostgres)
            other.Database.ExecuteSqlRaw("""
                CREATE FUNCTION skip_one_link() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NULL; END; $$;
                CREATE TRIGGER skip_link BEFORE INSERT ON db_record_links FOR EACH ROW EXECUTE FUNCTION skip_one_link();
                """);
        else
            other.Database.ExecuteSqlRaw("""
                CREATE TRIGGER skip_link BEFORE INSERT ON db_record_links BEGIN SELECT RAISE(IGNORE); END;
                """);

        Assert.Throws<ConstructorRepository.CopyChangedException>(() =>
            dst.Repo.MoveCollectionIsolated(src.Path, col, null, batchSize: 1,
                sourceDbId: src.Repo.EnsureRelationBaseId(), targetDbId: dst.Repo.EnsureRelationBaseId()));
        Assert.Equal(second, Assert.Single(src.Repo.GetLinks(link, first)).Id);
        Assert.Equal(2, src.Repo.CountRecords(col));
        Assert.False(other.DbCollections.Any(c => c.Name == "Две записи"));
    }

    private sealed class Progress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Copy_protects_the_source_until_the_marker_and_old_cards_cannot_write_after_it(string profile)
    {
        using var src = new MultiUserTestDatabase(profile);
        using var dst = new TempDatabase(dbId: 2, name: "приемник");
        var col = SampleData.AddCollection(src.Repo, "Переезд").Id!.Value;
        var keep = SampleData.AddCollection(src.Repo, "Остается").Id!.Value;
        var text = SampleData.AddField(src.Repo, col, "Код").Id!.Value;
        var id = SampleData.AddRecord(src.Repo, col, "Первый").Id!.Value;
        src.Repo.SetFieldValue(id, text, "До копирования");
        SampleData.AddRecord(src.Repo, col, "Второй");
        var sibling = SampleData.AddRecord(src.Repo, keep, "По соседству").Id!.Value;
        var link = SampleData.AddField(src.Repo, keep, "Связь", "relation");
        link.ConfigJson = new Core.Models.RelationConfig(col, false).ToConfigJson();
        src.Repo.UpdateField(link);
        var own = src.Repo.EnsureRelationBaseId();
        Assert.True(own > 0);
        var called = false;
        using var neighbour = src.OpenContext();
        var stale = new ConstructorRepository(neighbour);
        Assert.NotNull(stale.GetCollection(col));
        var probe = new Progress(done =>
        {
            if (called || done != 1) return;
            called = true;
            if (!neighbour.IsPostgres) return; // Для SQLite блокировку проверяет CrossMoveBatchTests.
            void Rejected(FormattableString sql) =>
                Assert.Equal("55006", Assert.Throws<PostgresException>(() => neighbour.Database.ExecuteSql(sql)).SqlState);
            Rejected($"UPDATE db_records SET title='Пропадет' WHERE id={id}");
            Rejected($"UPDATE db_field_values SET value='Пропадет' WHERE recordid={id}");
            Rejected($"DELETE FROM db_records WHERE id={id}");
            Rejected($"UPDATE db_collections SET name='Пропадет' WHERE id={col}");
            // У старого клиента локальная ссылка могла содержать номер своей
            // базы. Оба варианта должны защищать переносимую цель.
            foreach (var targetBase in new[] { 0, own })
                Rejected($"""
                    INSERT INTO db_record_links(fieldid, fromrecordid, torecordid, targetdbid, position)
                    VALUES ({link.Id!.Value}, {sibling}, {id}, {targetBase}, 1000)
                    """);
            Assert.Equal(1, neighbour.Database.ExecuteSql($"UPDATE db_records SET title='Сохранено' WHERE id={sibling}"));
        });
        ConstructorRepository.DeleteMark? mark = null;
        var moved = dst.Constructor.MoveCollectionIsolated(src.Path, col, null, probe, batchSize: 1,
            sourceDbId: 1, targetDbId: 2, deferSourceDelete: m => mark = m);
        Assert.True(called);
        Assert.NotNull(mark);
        Assert.Equal(2, dst.Constructor.CountRecords(moved));
        if (neighbour.IsPostgres)
        {
            // Команда от прежнего клиента, у которого нет клиентской проверки.
            var direct = Assert.Throws<PostgresException>(() =>
                neighbour.Database.ExecuteSql($"UPDATE db_records SET title='Поздняя запись' WHERE id={id}"));
            Assert.Equal("55006", direct.SqlState);
            Assert.Equal(1, neighbour.Database.ExecuteSql($"UPDATE db_records SET title='Другая коллекция' WHERE id={sibling}"));
        }
        Assert.Throws<DbUpdateConcurrencyException>(() => stale.SetRecordTitle(id, "Поздняя правка"));
        Assert.Throws<DbUpdateConcurrencyException>(() => stale.SetFieldValue(id, text, "Поздняя правка"));
        Assert.Throws<DbUpdateConcurrencyException>(() => SampleData.AddRecord(stale, col, "Еще одна"));
        Assert.Equal("До копирования", stale.GetFieldValues(id)[text]);
        long count = -1;
        var steps = new List<int>();
        src.Repo.DeleteMarked(mark, new Progress(steps.Add), volume: n => count = n);
        Assert.Equal(2, count);
        Assert.Equal(count, steps.Last());
        Assert.Equal(0, src.Repo.CountRecords(col));
        Assert.Equal(1, src.Repo.CountRecords(keep));
        using var check = new SmartBase.Database.AppDbContext(dst.Path);
        Assert.Equal("До копирования", check.DbFieldValues.Single().Value);
        Assert.Contains(check.DbRecords.AsNoTracking(), r => r.CollectionId == moved && r.Title == "Первый");
    }

    [SkippableFact]
    public void Failure_handing_off_background_cleanup_keeps_the_published_copy_and_later_edits()
    {
        using var src = new MultiUserTestDatabase("sqlite");
        using var dst = new TempDatabase(dbId: 2, name: "приемник");
        var id = SampleData.AddCollection(src.Repo, "К переносу").Id!.Value;
        SampleData.AddRecord(src.Repo, id, "Перенесенная запись");
        int published = 0;
        ConstructorRepository.DeleteMark? pending = null;
        Assert.Throws<ConstructorRepository.MoveIncompleteException>(() =>
            dst.Constructor.MoveCollectionIsolated(src.Path, id, null, sourceDbId: 1, targetDbId: 2,
                deferSourceDelete: mark =>
                {
                    pending = mark;
                    published = dst.Constructor.GetAllCollections().Single(c => c.Name == "К переносу").Id!.Value;
                    SampleData.AddRecord(dst.Constructor, published, "Новая правка");
                    throw new IOException("Прервалась передача задания");
                }));
        Assert.NotNull(pending);
        Assert.True(published > 0);
        Assert.Equal(2, dst.Constructor.CountRecords(published));
        src.Repo.DeleteMarked(pending);
        Assert.Equal(0, src.Repo.CountRecords(id));
        Assert.Equal(2, dst.Constructor.CountRecords(published));
    }

    [SkippableFact]
    public void An_older_repeatable_snapshot_cannot_write_after_a_confirmed_move()
    {
        using var src = new MultiUserTestDatabase("postgres");
        using var dst = new TempDatabase(dbId: 2, name: "приемник");
        var col = SampleData.AddCollection(src.Repo, "К переносу").Id!.Value;
        var id = SampleData.AddRecord(src.Repo, col, "Версия до переноса").Id!.Value;
        using var neighbour = src.OpenContext();
        using var tx = neighbour.Database.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        Assert.Equal("Версия до переноса", neighbour.DbRecords.AsNoTracking().Single(r => r.Id == id).Title);
        ConstructorRepository.DeleteMark? mark = null;
        var moved = dst.Constructor.MoveCollectionIsolated(src.Path, col, null,
            sourceDbId: 1, targetDbId: 2, deferSourceDelete: m => mark = m);
        Assert.NotNull(mark);
        var error = Assert.Throws<PostgresException>(() =>
            neighbour.Database.ExecuteSql($"UPDATE db_records SET title='Опоздавшая правка' WHERE id={id}"));
        Assert.Equal("40001", error.SqlState);
        tx.Rollback();
        src.Repo.DeleteMarked(mark);
        Assert.Equal(1, dst.Constructor.CountRecords(moved));
    }

    [SkippableTheory]
    [InlineData("disabled")]
    [InlineData("wrong-table")]
    [InlineData("wrong-event")]
    public void Disabled_server_guard_prevents_publishing_a_copy(string damage)
    {
        using var src = new MultiUserTestDatabase("postgres");
        using var dst = new TempDatabase(dbId: 2, name: "приемник");
        var col = SampleData.AddCollection(src.Repo, "Переезд").Id!.Value;
        SampleData.AddRecord(src.Repo, col, "Первый");
        var before = dst.Constructor.GetAllCollections().Count;
        using var ctx = src.OpenContext();
        if (damage == "disabled")
            ctx.Database.ExecuteSqlRaw("ALTER TABLE db_records DISABLE TRIGGER sb_move_update");
        else
        {
            // Во всех таблицах по-прежнему 39 триггеров с правильными именами,
            // но UPDATE db_records остался без защиты.
            ctx.Database.ExecuteSqlRaw("DROP TRIGGER sb_move_update ON db_records");
            if (damage == "wrong-table")
                ctx.Database.ExecuteSqlRaw("""
                    CREATE TABLE extra_rows (id integer);
                    CREATE TRIGGER sb_move_update AFTER UPDATE ON extra_rows
                        REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
                        FOR EACH STATEMENT EXECUTE FUNCTION sb_move_guard();
                    """);
            else
                ctx.Database.ExecuteSqlRaw("""
                    CREATE TRIGGER sb_move_update AFTER INSERT ON db_records
                        REFERENCING NEW TABLE AS new_rows
                        FOR EACH STATEMENT EXECUTE FUNCTION sb_move_guard();
                    """);
        }
        Assert.Throws<InvalidOperationException>(() => dst.Constructor.MoveCollectionIsolated(src.Path, col, null));
        Assert.Equal(1, src.Repo.CountRecords(col));
        Assert.Equal(before, dst.Constructor.GetAllCollections().Count);
    }
}
