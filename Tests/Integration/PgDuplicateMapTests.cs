using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Дубль коллекции на PostgreSQL берет состав копии из своей временной карты записей. Прежде число
/// записей считалось до карты: запись, которую сосед добавил между счетом и картой, попадала в карту
/// и в копию, а ее значения и строка календаря — нет (пакеты шли до старого числа). Здесь сосед
/// добавляет запись ровно в этот момент — перед командой, строящей карту (событие EF о команде).
/// Без стенда PostgreSQL (порт 5455) тест помечается Skipped.
/// </summary>
public sealed class PgDuplicateMapTests
{
    private const int DbId = 133;

    [Theory]
    [InlineData(1000, 10_000, 200, 199_000, 201)]
    [InlineData(1000, 10_000, 200, 3800, 3000)]
    [InlineData(1000, 10_000, 200, 0, 3000)]
    [InlineData(20, 10_000, 10_000, 200_000, 10_000)]
    [InlineData(1, int.MaxValue, 200_000, 0, 3_000_000)]
    [InlineData(0, 10_000, 10_000, 0, 10_000)]
    [InlineData(int.MaxValue, 10_000, 1, int.MaxValue, 1)]
    [InlineData(1000, 25, 25, 0, 25)]
    public void Copy_batch_follows_density_without_exceeding_the_row_or_cell_limit(
        int fields, int limit, int initial, int values, int next)
    {
        var pacer = new ConstructorRepository.PgValueBatch(fields, limit);
        Assert.Equal(initial, pacer.Rows);
        pacer.Observe(initial, values);
        Assert.Equal(next, pacer.Rows);
    }

    [Fact]
    public void Sparse_first_rows_do_not_keep_the_batch_large_when_the_rest_are_dense()
    {
        var pacer = new ConstructorRepository.PgValueBatch(1000, 10_000);
        pacer.Observe(pacer.Rows, 0);
        Assert.Equal(3000, pacer.Rows);
        pacer.Observe(pacer.Rows, 3_000_000);
        Assert.Equal(200, pacer.Rows);
    }

    [SkippableFact]
    public void Copy_batch_follows_the_index_when_sparse_rows_turn_dense()
    {
        using var pg = new MultiUserTestDatabase("postgres");
        using var db = pg.OpenContext();
        var batch = new ConstructorRepository.PgValueBatch(1000, 10_000);
        batch.Observe(100, 1900);
        Assert.Equal(3000, batch.Rows);
        Assert.Equal(3100L, batch.CopyEnd(db, 100, 10_100)); // без постоянного снимка не расширяем

        using var tx = db.Database.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        // Только временные таблицы этого подключения. Пустые записи в начале,
        // затем ровно 200 000 значений и еще одно на следующей записи.
        db.Database.ExecuteSqlRaw("""
            CREATE TEMP TABLE _dup_rmap (rn bigint PRIMARY KEY, old_id integer) ON COMMIT DROP;
            INSERT INTO _dup_rmap SELECT n, n * 3 FROM generate_series(1, 10100) n;
            CREATE TEMP TABLE db_field_values (
                RecordId integer, FieldId integer, PRIMARY KEY (RecordId, FieldId)) ON COMMIT DROP;
            INSERT INTO pg_temp.db_field_values
              SELECT n * 3, f FROM generate_series(301, 500) n CROSS JOIN generate_series(1, 1000) f;
            ANALYZE _dup_rmap;
            ANALYZE pg_temp.db_field_values;
            """);
        Assert.Equal(10_100L, batch.CopyEnd(db, 100, 20_000));
        Assert.Equal(6350L, batch.CopyEnd(db, 500, 6350));
        db.Database.ExecuteSqlRaw("INSERT INTO pg_temp.db_field_values VALUES (1503, 1)");
        Assert.Equal(500L, batch.CopyEnd(db, 100, 10_100));
        Assert.Equal(500L, batch.CopyEnd(db, 100, 500));
        // Первую сверхлимитную запись не делим на части.
        db.Database.ExecuteSqlRaw("INSERT INTO pg_temp.db_field_values SELECT 1500, 1000 + n FROM generate_series(1, 200000) n");
        Assert.Equal(500L, batch.CopyEnd(db, 499, 10_100));
    }

    [SkippableTheory]
    [InlineData(true, 1, "off")]
    [InlineData(false, 1, "off")]
    [InlineData(true, 10, "on")]
    public void Only_multi_batch_copy_suspends_jit_and_restores_the_parent_transaction(
        bool enabled, int limit, string during)
    {
        using var pg = new MultiUserTestDatabase("postgres");
        pg.Manager.WaitMaintenance();
        var repo = pg.Repo;
        var db = pg.Manager.Context;
        int source = SampleData.AddCollection(repo).Id!.Value;
        int text = SampleData.AddField(repo, source, "Текст").Id!.Value;
        for (int i = 0; i < 3; i++)
        {
            var row = SampleData.AddRecord(repo, source, $"Запись {i}").Id!.Value;
            repo.SetFieldValue(row, text, $"Значение {i}");
        }

        using var tx = db.Database.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        int copy = repo.CreateCollectionShell(source).Collection.Id!.Value;
        var marker = ConstructorRepository.BeginPending(db,
            ConstructorRepository.PendingKind.DuplicateCollection, copy, singleTx: true);
        db.Database.ExecuteSqlRaw(enabled ? "SET LOCAL jit = on" : "SET LOCAL jit = off");
        db.Database.ExecuteSqlRaw("""
            CREATE TEMP TABLE test_jit (observed text) ON COMMIT DROP;
            CREATE FUNCTION pg_temp.observe_copy_mode() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO test_jit VALUES (current_setting('jit'));
                RETURN NEW;
            END $$;
            CREATE TRIGGER test_jit_copy AFTER INSERT ON db_field_values
                FOR EACH ROW EXECUTE FUNCTION pg_temp.observe_copy_mode();
            """);
        repo.CopyCollectionData(source, copy, batchSize: limit, pending: marker, finishPending: true);

        var seen = db.Database.SqlQueryRaw<string>("SELECT observed FROM test_jit").ToList();
        Assert.Equal(Enumerable.Repeat(during, 3), seen);
        Assert.Equal(enabled ? "on" : "off",
            db.Database.SqlQueryRaw<string>("SELECT current_setting('jit')").ToList().Single());
        tx.Rollback();
    }

    [SkippableFact]
    public void Collection_record_and_transfer_maps_use_the_actual_sequence_once_per_row()
    {
        using var pg = new MultiUserTestDatabase("postgres");
        using var src = new MultiUserTestDatabase("sqlite");
        pg.Manager.WaitMaintenance();
        src.Manager.WaitMaintenance();
        var repo = pg.Repo;
        int col = SampleData.AddCollection(repo, "Исходник").Id!.Value;
        int transfer = SampleData.AddCollection(src.Repo, "Перенос").Id!.Value;
        string[] names = ["Первая", "Вторая", "Третья"];
        int[] ids = names.Select((name, i) => SampleData.AddRecord(repo, col, name, 10 + i).Id!.Value).ToArray();
        for (int i = 0; i < names.Length; i++)
            SampleData.AddRecord(src.Repo, transfer, names[i], 10 + i);
        // Имя и соседние номера нельзя угадывать. Для трех путей используем
        // одну последовательность с другим именем и шагом, проверяем порядок.
        Exec(pg.Path, """
            DO $$
            BEGIN
                EXECUTE format('ALTER SEQUENCE %s RENAME TO "Номера теста"',
                    pg_get_serial_sequence('db_records', 'id')::regclass);
            END $$;
            ALTER SEQUENCE "Номера теста" INCREMENT BY 7;
            """);
        var copy = repo.DuplicateCollectionIsolated(col);
        var selection = repo.DuplicateRecordsMappedIsolated(col, ids.Reverse().ToArray());
        var moved = repo.MoveCollectionIsolated(src.Path, transfer, null, batchSize: 2,
            sourceDbId: src.Repo.EnsureRelationBaseId(), targetDbId: repo.EnsureRelationBaseId());
        using var read = pg.OpenContext();
        var data = read.DbRecords.Where(r => r.CollectionId == copy || r.CollectionId == moved ||
                r.CollectionId == col && !Enumerable.Contains(ids, r.Id)).OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.Title }).ToList();
        Assert.Equal(9, data.Count);
        Assert.Equal(names.Concat(names).Concat(names), data.Select(row => row.Title));
        Assert.Equal(ids, selection.Select(m => m.SrcId));
        Assert.Equal(data.Skip(3).Take(3).Select(row => row.Id), selection.Select(m => m.NewId));
        for (int i = 1; i < data.Count; i++) Assert.Equal(7, data[i].Id - data[i - 1].Id);
    }

    [SkippableFact]
    public void Record_added_while_the_copy_map_is_built_keeps_its_values_and_calendar_row()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        var cs = PgTestServer.ConnectionString(PgTestServer.Database1);
        Exec(cs, "DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;");
        using var pg = DatabaseManager.Open(DbId, "pg-duplicate-map", cs, provider: "postgres");
        var repo = pg.Constructor;
        var col = SampleData.AddCollection(repo, "Источник").Id!.Value;
        var text = SampleData.AddField(repo, col, "Текст").Id!.Value;
        var date = SampleData.AddCalendarDateField(repo, col, "Срок").Id!.Value;
        foreach (var n in new[] { 1, 2 })
        {
            var record = SampleData.AddRecord(repo, col, $"Запись {n}").Id!.Value;
            repo.SetFieldValue(record, text, $"значение {n}");
            repo.SetFieldValue(record, date, $"2026-12-2{n}");
        }

        // Соседняя копия программы добавляет запись (со значением и датой), когда дубль уже посчитал
        // записи, но карту еще не построил.
        var added = 0;
        using var hook = new BeforeCommand("CREATE TEMP TABLE _dup_rmap", () =>
        {
            added = (int)Scalar(cs, $@"INSERT INTO db_records (collectionid, createdat, updatedat, createdby, updatedby,
                                                             position, title, allday)
                                       VALUES ({col}, '2026-12-28', '2026-12-28', 'сосед', 'сосед', 999000, 'Соседская', 1)
                                       RETURNING id");
            Exec(cs, $@"INSERT INTO db_field_values (recordid, fieldid, value) VALUES ({added}, {text}, 'соседское');
                        INSERT INTO calendar_index (recordid, fieldid, collectionid, startiso, endiso, allday)
                        VALUES ({added}, {date}, {col}, '2026-12-28', '2026-12-28', 1);");
        });

        var copy = repo.DuplicateCollectionIsolated(col);

        Assert.NotEqual(0, added);
        Assert.NotEqual(0, copy);
        long Count(string sql, int c) => Scalar(cs, string.Format(sql, c));
        const string records = "SELECT COUNT(*) FROM db_records WHERE collectionid = {0}";
        const string values = "SELECT COUNT(*) FROM db_field_values v JOIN db_records r ON r.id = v.recordid WHERE r.collectionid = {0}";
        const string calendar = "SELECT COUNT(*) FROM calendar_index WHERE collectionid = {0}";
        Assert.Equal(3, Count(records, col));
        Assert.Equal(Count(records, col), Count(records, copy));
        Assert.Equal(Count(values, col), Count(values, copy));
        Assert.Equal(Count(calendar, col), Count(calendar, copy));
        Assert.Equal(1, Scalar(cs, $@"SELECT COUNT(*) FROM db_field_values v JOIN db_records r ON r.id = v.recordid
                                      WHERE r.collectionid = {copy} AND r.title = 'Соседская' AND v.value = 'соседское'"));
        Assert.Contains(repo.GetAllCollections(), c => c.Id == copy);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Delete_ranges_keep_interleaved_records_and_links_to_the_neighbor(string provider)
    {
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var victim = SampleData.AddCollection(repo, "Убираем").Id!.Value;
        var other = SampleData.AddCollection(repo, "Оставляем").Id!.Value;
        var removedDate = SampleData.AddCalendarDateField(repo, victim, "Срок").Id!.Value;
        var keptDate = SampleData.AddCalendarDateField(repo, other, "Дата").Id!.Value;
        var kept = new List<int>();
        var removed = new List<int>();
        for (int i = 0; i < 7; i++)
        {
            var a = SampleData.AddRecord(repo, victim, $"А{i}").Id!.Value;
            var b = SampleData.AddRecord(repo, other, $"Б{i}").Id!.Value;
            repo.SetFieldValue(a, removedDate, "2026-12-21");
            repo.SetFieldValue(b, keptDate, $"2026-12-2{i}");
            removed.Add(a);
            kept.Add(b);
        }
        int Link(int target, int row, string name)
        {
            var f = SampleData.AddField(repo, other, name, "relation");
            f.ConfigJson = new SmartBase.Core.Models.RelationConfig(target, false).ToConfigJson();
            repo.UpdateField(f);
            repo.SetLinks(f.Id!.Value, kept[^1], [row]);
            return f.Id.Value;
        }
        Link(victim, removed[1], "На удаляемую");
        int own = Link(other, kept[0], "На соседнюю");

        using var ctx = db.OpenContext();
        var dates = ctx.DbFieldValues.Where(v => v.FieldId == keptDate).OrderBy(v => v.RecordId).Select(v => v.Value).ToList();
        Assert.Equal(kept.Count, dates.Count);
        repo.DeleteCollectionData(victim, batchSize: 3);

        Assert.Equal(kept, ctx.DbRecords.Where(r => r.CollectionId == other).OrderBy(r => r.Id).Select(r => r.Id).ToList());
        Assert.False(ctx.DbRecords.Any(r => r.CollectionId == victim));
        Assert.Equal(kept, ctx.CalendarIndex.Where(c => c.FieldId == keptDate).OrderBy(c => c.RecordId).Select(c => c.RecordId).ToList());
        Assert.False(ctx.CalendarIndex.Any(c => c.FieldId == removedDate));
        Assert.Equal(dates, ctx.DbFieldValues.Where(v => v.FieldId == keptDate)
            .OrderBy(v => v.RecordId).Select(v => v.Value).ToList());
        var preserved = Assert.Single(ctx.DbRecordLinks);
        Assert.Equal(own, preserved.FieldId);
        Assert.Equal(kept[0], preserved.ToRecordId);
    }

    [SkippableTheory]
    [InlineData(2)]
    [InlineData(4)]
    public void Postgres_rejects_a_skipped_delete_even_in_the_last_partial_page(int batchSize)
    {
        using var db = new MultiUserTestDatabase("postgres");
        var repo = db.Repo;
        var col = SampleData.AddCollection(repo, "Удаление").Id!.Value;
        var date = SampleData.AddCalendarDateField(repo, col, "Срок").Id!.Value;
        foreach (var title in new[] { "Первая", "Вторая" })
            repo.SetFieldValue(SampleData.AddRecord(repo, col, title).Id!.Value, date, "2026-12-21");
        using var ctx = db.OpenContext();
        ctx.Database.ExecuteSqlRaw("""
            CREATE FUNCTION test_skip_delete() RETURNS TRIGGER AS $$
            BEGIN
                IF OLD.title = 'Вторая' THEN RETURN NULL; END IF;
                RETURN OLD;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER skip_delete BEFORE DELETE ON db_records
                FOR EACH ROW EXECUTE FUNCTION test_skip_delete();
            """);
        Assert.Throws<ConstructorRepository.CopyChangedException>(() =>
            repo.DeleteCollectionData(col, batchSize: batchSize));
        Assert.Equal(2, ctx.DbRecords.Count(r => r.CollectionId == col));
        Assert.Equal(2, ctx.DbFieldValues.Count(v => v.FieldId == date));
        Assert.Equal(2, ctx.CalendarIndex.Count(c => c.FieldId == date));
    }

    [SkippableFact]
    public void Copy_stops_before_publication_if_postgres_skips_an_inserted_record()
    {
        using var db = new MultiUserTestDatabase("postgres");
        var repo = db.Repo;
        var col = SampleData.AddCollection(repo, "Заказы").Id!.Value;
        SampleData.AddRecord(repo, col, "Первый");
        SampleData.AddRecord(repo, col, "Второй");
        using var ctx = db.OpenContext();
        var before = ctx.DbCollections.OrderBy(c => c.Id).Select(c => c.Id).ToArray();
        // BEFORE INSERT может подавить строку без ошибки команды. Принимаем
        // только полную порцию, даже когда у пропущенной записи нет свойств.
        ctx.Database.ExecuteSqlRaw("""
            CREATE FUNCTION test_skip_copy() RETURNS TRIGGER AS $$
            BEGIN
                IF NEW.title = 'Второй' THEN RETURN NULL; END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER skip_copy BEFORE INSERT ON db_records
                FOR EACH ROW EXECUTE FUNCTION test_skip_copy();
            """);
        Assert.Throws<ConstructorRepository.CopyChangedException>(() => repo.DuplicateCollectionIsolated(col));
        Assert.Equal(before, ctx.DbCollections.OrderBy(c => c.Id).Select(c => c.Id).ToArray());
        Assert.Equal(2, ctx.DbRecords.Count(r => r.CollectionId == col));
        Assert.False(ctx.DbMeta.Any(m => m.Key.StartsWith("pending.")));
        ctx.Database.ExecuteSqlRaw("DROP TRIGGER skip_copy ON db_records");
        var copy = repo.DuplicateCollectionIsolated(col);
        Assert.Equal(2, ctx.DbRecords.Count(r => r.CollectionId == copy));
    }

    [SkippableFact]
    public void Calendar_and_field_value_come_from_one_snapshot_despite_a_concurrent_edit()
    {
        Skip.IfNot(PgTestServer.IsAvailable, "Стенд PostgreSQL sb-pg (порт 5455) не поднят");
        var cs = PgTestServer.ConnectionString(PgTestServer.Database1);
        Exec(cs, "DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;");
        using var pg = DatabaseManager.Open(DbId, "pg-duplicate-map", cs, provider: "postgres");
        var repo = pg.Constructor;
        var col = SampleData.AddCollection(repo, "Источник").Id!.Value;
        var date = SampleData.AddCalendarDateField(repo, col, "Срок").Id!.Value;
        var record = SampleData.AddRecord(repo, col, "Запись").Id!.Value;
        repo.SetFieldValue(record, date, "2026-12-21");
        using var hook = new BeforeCommand("INSERT INTO calendar_index", () =>
            repo.SetFieldValue(record, date, "2026-12-27"));
        var copy = repo.DuplicateCollectionIsolated(col);

        long Consistent(int collection, string day) => Scalar(cs, $@"
            SELECT COUNT(*) FROM calendar_index i JOIN db_field_values v
              ON v.recordid=i.recordid AND v.fieldid=i.fieldid
            WHERE i.collectionid={collection} AND LEFT(i.startiso, 10)='{day}' AND v.value='{day}'");
        Assert.Equal(1, Consistent(col, "2026-12-27"));
        Assert.Equal(1, Consistent(copy, "2026-12-21"));
    }

    [SkippableTheory]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    [InlineData("postgres", false)]
    [InlineData("postgres", true)]
    public void Failed_sync_removal_cannot_undo_a_published_copy_edited_by_a_neighbor(string destination, bool group)
        => CheckPublishedMove(destination, group, direct: false);

    [SkippableTheory]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    [InlineData("postgres", false)]
    [InlineData("postgres", true)]
    public void Direct_move_also_keeps_a_renamed_copy_after_a_neighbors_edit(string destination, bool group)
        => CheckPublishedMove(destination, group, direct: true);

    private static void CheckPublishedMove(string destination, bool group, bool direct)
    {
        using var src = new MultiUserTestDatabase("sqlite");
        using var dst = new MultiUserTestDatabase(destination);
        src.Manager.WaitMaintenance();
        dst.Manager.WaitMaintenance();
        var root = src.Repo.AddGroup(new SmartBase.Core.Models.DbGroup { Name = "Отдел" }).Id!.Value;
        var collection = SampleData.AddCollection(src.Repo, "Архив", root).Id!.Value;
        SampleData.AddRecord(src.Repo, collection, "Первая запись");
        int from = src.Repo.EnsureRelationBaseId(), to = dst.Repo.EnsureRelationBaseId();
        src.Manager.Context.Database.ExecuteSqlRaw("""
            CREATE TRIGGER stop_remove BEFORE DELETE ON db_records
            BEGIN SELECT RAISE(ABORT, 'Остановка удаления'); END;
            """);
        // Первая попытка очистки идет после подтверждения цели. Изменяем заголовок
        // независимым подключением без записи в журнал приложения и без изменения числа строк.
        int touched = 0;
        void EditCopy()
        {
            if (touched != 0) return;
            using var client = dst.OpenContext();
            touched = client.DbRecords.Where(r => r.Title == "Первая запись")
                .ExecuteUpdate(s => s.SetProperty(r => r.Title, "После переноса"));
        }
        using var hook = new BeforeCommand("CREATE TEMP TABLE _del_ids", EditCopy);
        // С прежней парой Export/Import у удаления другая первая команда EF.
        using var oldCollection = new BeforeCommand("DELETE FROM \"db_collections\"", EditCopy);
        using var oldRecord = new BeforeCommand("DELETE FROM \"db_records\"", EditCopy);
        const string name = "Новое имя до публикации";
        var failure = Record.Exception(() =>
        {
            if (direct && group)
                ConstructorRepository.MoveGroup(src.Repo, dst.Repo, root, null, name);
            else if (direct)
                ConstructorRepository.MoveCollection(src.Repo, dst.Repo, collection, null, name);
            else if (group)
                dst.Repo.MoveGroupIsolated(src.Path, root, null, sourceDbId: from, targetDbId: to);
            else
                dst.Repo.MoveCollectionIsolated(src.Path, collection, null, sourceDbId: from, targetDbId: to);
        });
        Assert.Equal(1, touched);
        using var read = dst.OpenContext();
        Assert.Equal("После переноса", Assert.Single(read.DbRecords.AsNoTracking()).Title);
        if (direct)
            Assert.Equal(name, group ? Assert.Single(read.DbGroups).Name : Assert.Single(read.DbCollections).Name);
        Assert.IsType<ConstructorRepository.MoveIncompleteException>(failure);
        Assert.Equal(1, src.Repo.CountRecords(collection));
        Assert.DoesNotContain(read.DbMeta, row => row.Key.StartsWith("pending."));
        Assert.DoesNotContain(src.Manager.Context.DbMeta, row => row.Key.StartsWith("pending."));
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Direct_move_of_a_group_keeps_the_name_and_nested_collection(string provider)
    {
        using var src = new MultiUserTestDatabase(provider);
        using var dst = new MultiUserTestDatabase("sqlite");
        var root = src.Repo.AddGroup(new SmartBase.Core.Models.DbGroup { Name = "Корень" }).Id!.Value;
        var child = src.Repo.AddGroup(new SmartBase.Core.Models.DbGroup { Name = "Ветка", ParentId = root }).Id!.Value;
        var parent = dst.Repo.AddGroup(new SmartBase.Core.Models.DbGroup { Name = "Папка" }).Id!.Value;
        var collection = SampleData.AddCollection(src.Repo, "Журнал", child).Id!.Value;
        SampleData.AddRecord(src.Repo, collection, "Строка");
        var copied = ConstructorRepository.MoveGroup(src.Repo, dst.Repo, root, parent, "Сохраненное имя");
        Assert.Equal("Сохраненное имя", copied.Name);
        Assert.Equal(parent, copied.ParentId);
        using var read = dst.OpenContext();
        var nested = read.DbGroups.Single(g => g.ParentId == copied.Id);
        Assert.Equal("Ветка", nested.Name);
        var moved = read.DbCollections.Single(c => c.GroupId == nested.Id);
        Assert.Equal("Журнал", moved.Name);
        Assert.Equal("Строка", read.DbRecords.Single(r => r.CollectionId == moved.Id).Title);
        Assert.False(src.Manager.Context.DbGroups.Any(g => g.Id == root || g.Id == child));
        Assert.False(src.Manager.Context.DbCollections.Any(c => c.Id == collection));
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Copy_field_maps_take_two_commands_regardless_of_the_column_count(string provider)
    {
        using var database = new MultiUserTestDatabase(provider);
        var repo = database.Repo;
        int collection = SampleData.AddCollection(repo, "Широкая").Id!.Value;
        var fields = Enumerable.Range(1, 1000).Select(i => new SmartBase.Database.Entities.DbFieldEntity
        {
            CollectionId = collection, Position = i, Name = $"Свойство {i}",
        }).ToArray();
        using (var write = database.OpenContext())
        {
            write.DbFields.AddRange(fields);
            write.SaveChanges();
        }
        var row = SampleData.AddRecord(repo, collection, "Первая строка").Id!.Value;
        repo.SetFieldValue(row, fields[^1].Id, "Последнее значение");
        using var all = new BeforeCommand("INSERT INTO _relation_copy_fmap", () => { });
        using var part = new BeforeCommand("INSERT INTO _dup_fmap", () => { });
        var copy = repo.DuplicateCollectionIsolated(collection);
        using var read = database.OpenContext();
        Assert.Equal(1000, read.DbFields.Count(f => f.CollectionId == copy));
        var last = read.DbFields.Single(f => f.CollectionId == copy && f.Position == 1000);
        Assert.Equal("Последнее значение", read.DbFieldValues.Single(v => v.FieldId == last.Id).Value);
        Assert.Equal(1, all.Count);
        Assert.Equal(1, part.Count);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Copy_field_maps_reject_changes_of_type_under_the_same_name(string provider)
    {
        using var database = new MultiUserTestDatabase(provider);
        var repo = database.Repo;
        var ctx = database.Manager.Context;
        int collection = SampleData.AddCollection(repo).Id!.Value;
        var date = SampleData.AddCalendarDateField(repo, collection, "Срок").Id!.Value;
        var row = SampleData.AddRecord(repo, collection, "Строка").Id!.Value;
        repo.SetFieldValue(row, date, "2026-12-21");

        int copy;
        ConstructorRepository.PendingCopy marker;
        using (var tx = ctx.Database.BeginTransaction())
        {
            copy = repo.CreateCollectionShell(collection).Collection.Id!.Value;
            marker = ConstructorRepository.BeginPending(ctx,
                ConstructorRepository.PendingKind.DuplicateCollection, copy, singleTx: ctx.IsPostgres);
            tx.Commit();
        }
        using var other = database.OpenContext();
        other.DbFields.Where(f => f.Id == date)
            .ExecuteUpdate(s => s.SetProperty(f => f.FieldType, "text").SetProperty(f => f.IsCalStart, false));
        var failure = Assert.Throws<ConstructorRepository.CopyChangedException>(() =>
            repo.CopyCollectionData(collection, copy, null, pending: marker, finishPending: true));
        Assert.Contains("Состав свойств", failure.Message);
        Assert.False(other.DbCollections.Any(c => c.Id == copy));
        Assert.True(other.DbRecords.Any(r => r.Id == row));
        Assert.False(other.DbMeta.Any(m => m.Key == marker.Key));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Link_batch_may_end_inside_one_record_and_a_missing_final_edge_cancels_publication(bool skipLast)
    {
        using var db = new MultiUserTestDatabase("postgres");
        var repo = db.Repo;
        var col = SampleData.AddCollection(repo, "Связи").Id!.Value;
        var link = repo.AddField(new SmartBase.Core.Models.DbField
        {
            Name = "Пары", CollectionId = col, FieldType = "relation",
            ConfigJson = new SmartBase.Core.Models.RelationConfig(col, true).ToConfigJson()
        }).Id!.Value;
        using var ctx = db.OpenContext();
        // 159 * 159 = 25 281. В каждой записи 158 местных ссылок и одна
        // внешняя с тем же номером цели. Пакет из 25 000 заканчивается внутри набора.
        const int count = 159;
        ctx.Database.ExecuteSqlInterpolated($"""
            INSERT INTO db_records (CollectionId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy, Position, Title, AllDay)
            SELECT {col}, '2026-12-28', '2026-12-28', 'Тест', 'Тест', n, n::text, 1 FROM generate_series(1, {count}) AS n;
            INSERT INTO db_record_links (FieldId, FromRecordId, ToRecordId, TargetDbId, Position)
            SELECT {link}, a.Id, b.Id, 0, b.Position
            FROM db_records a CROSS JOIN db_records b
            WHERE a.CollectionId = {col} AND b.CollectionId = {col} AND a.Id <> b.Id;
            INSERT INTO db_record_links (FieldId, FromRecordId, ToRecordId, TargetDbId, Position)
            SELECT {link}, a.Id, b.Id, 2147483647, 1000 + a.Position
            FROM db_records a JOIN db_records b ON b.Position = 1 AND b.CollectionId = a.CollectionId
            WHERE a.CollectionId = {col};
            """);
        var first = ctx.DbRecords.Single(r => r.CollectionId == col && r.Position == 1).Id;
        if (skipLast)
        {
            ctx.Database.ExecuteSqlRaw("""
                CREATE FUNCTION test_skip_last_link() RETURNS TRIGGER AS $$
                BEGIN
                    IF NEW.position = 1159 THEN RETURN NULL; END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;
                CREATE TRIGGER skip_last_link BEFORE INSERT ON db_record_links
                    FOR EACH ROW EXECUTE FUNCTION test_skip_last_link();
                """);
            Assert.Throws<ConstructorRepository.CopyChangedException>(() => repo.DuplicateCollectionIsolated(col));
            Assert.Single(ctx.DbFields.Where(f => f.Name == "Пары"));
            Assert.Equal(count * count, ctx.DbRecordLinks.Count(l => l.FieldId == link));
            return;
        }
        var copy = repo.DuplicateCollectionIsolated(col);
        var mapped = ctx.DbFields.Single(f => f.CollectionId == copy && f.Name == "Пары").Id;
        var positions = ctx.DbRecords.Where(r => r.CollectionId == copy).ToDictionary(r => r.Id, r => r.Position);
        var links = ctx.DbRecordLinks.AsNoTracking().Where(l => l.FieldId == mapped).ToList();
        Assert.Equal(count * count, links.Count);
        Assert.Equal(count, links.Count(l => l.TargetDbId == int.MaxValue));
        foreach (var edge in links)
        {
            int from = positions[edge.FromRecordId];
            if (edge.TargetDbId == 0)
            {
                Assert.Equal(edge.Position, positions[edge.ToRecordId]);
                Assert.NotEqual(from, edge.Position);
            }
            else
            {
                Assert.Equal(int.MaxValue, edge.TargetDbId);
                Assert.Equal(first, edge.ToRecordId);
                Assert.Equal(1000 + from, edge.Position);
            }
        }
    }

    [SkippableFact]
    public void Group_copy_uses_one_snapshot_for_all_collections_and_their_edges_in_postgres()
    {
        using var database = new MultiUserTestDatabase("postgres");
        var repo = database.Repo;
        int group = repo.AddGroup(new SmartBase.Core.Models.DbGroup { Name = "Договоры" }).Id!.Value;
        var a = SampleData.AddCollection(repo, "А", group).Id!.Value;
        var b = SampleData.AddCollection(repo, "Б", group).Id!.Value;
        var left = SampleData.AddRecord(repo, a, "Версия 1").Id!.Value;
        var right = SampleData.AddRecord(repo, b, "Версия 1").Id!.Value;
        var link = repo.AddField(new SmartBase.Core.Models.DbField
        {
            Name = "Парная запись", CollectionId = a, FieldType = "relation",
            ConfigJson = new SmartBase.Core.Models.RelationConfig(b, false).ToConfigJson()
        }).Id!.Value;
        using var other = database.OpenContext();
        other.Database.ExecuteSqlInterpolated($"""
            INSERT INTO db_record_links (FieldId, FromRecordId, ToRecordId, TargetDbId, Position)
            VALUES ({link}, {left}, {right}, 0, 1)
            """);
        using var edit = new BeforeCommand("INSERT INTO calendar_index", () =>
        {
            using var tx = other.Database.BeginTransaction();
            other.DbRecords.Where(r => r.Id == left || r.Id == right)
                .ExecuteUpdate(s => s.SetProperty(r => r.Title, "Версия 2"));
            other.DbRecordLinks.Where(l => l.FieldId == link).ExecuteDelete();
            tx.Commit();
        });
        var copy = repo.DuplicateGroupIsolated(group);
        Assert.True(edit.Count > 0);
        var ids = other.DbCollections.Where(c => c.GroupId == copy).Select(c => c.Id);
        var actual = other.DbRecords.AsNoTracking().Where(r => ids.Contains(r.CollectionId)).ToArray();
        Assert.Equal(2, actual.Length);
        Assert.All(actual, row => Assert.Equal("Версия 1", row.Title));
        var edge = other.DbRecordLinks.Single(l => l.FieldId != link);
        Assert.Contains(actual, r => r.Id == edge.FromRecordId);
        Assert.Contains(actual, r => r.Id == edge.ToRecordId);
        Assert.Equal(2, other.DbRecords.Count(r => (r.Id == left || r.Id == right) && r.Title == "Версия 2"));
        Assert.False(other.DbRecordLinks.Any(l => l.FieldId == link));
        Assert.False(other.DbMeta.Any(m => m.Key.StartsWith("pending.")));
    }

    // Один раз выполнить действие перед командой EF, текст которой содержит marker, — на потоке
    // команды, до ее отправки серверу.
    private sealed class BeforeCommand : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _marker;
        private readonly Action _action;
        private readonly IDisposable _all;
        private readonly List<IDisposable> _listeners = [];
        private int _fired;
        public int Count => Volatile.Read(ref _fired);

        public BeforeCommand(string marker, Action action)
        {
            _marker = marker;
            _action = action;
            _all = DiagnosticListener.AllListeners.Subscribe(this);
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == DbLoggerCategory.Name)
                lock (_listeners) _listeners.Add(listener.Subscribe(this));
        }

        public void OnNext(KeyValuePair<string, object?> e)
        {
            if (e.Key == RelationalEventId.CommandExecuting.Name && e.Value is CommandEventData data
                && data.Command.CommandText.Contains(_marker, StringComparison.Ordinal)
                && Interlocked.Increment(ref _fired) == 1)
                _action();
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }

        public void Dispose()
        {
            _all.Dispose();
            lock (_listeners) foreach (var l in _listeners) l.Dispose();
        }
    }

    private static void Exec(string cs, string sql)
    {
        using var conn = new NpgsqlConnection(cs);
        conn.Open();
        using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.ExecuteNonQuery();
    }

    private static long Scalar(string cs, string sql)
    {
        using var conn = new NpgsqlConnection(cs);
        conn.Open();
        using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }
}
