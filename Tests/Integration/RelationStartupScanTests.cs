using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Entities;
using Microsoft.EntityFrameworkCore;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

public sealed class RelationStartupScanTests
{
    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Plain_match_reads_only_key_settings_and_the_requested_property(string provider)
    {
        // EF запоминает наличие слушателя при первом запросе контекста.
        using var enable = new DatePeriodScalingTests.Commands(null);
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var source = SampleData.AddCollection(repo, "Заказы").Id!.Value;
        var target = SampleData.AddCollection(repo, "Клиенты").Id!.Value;
        var code = SampleData.AddField(repo, source, "Код").Id!.Value;
        using (var ctx = db.OpenContext())
        {
            ctx.DbFields.AddRange(Enumerable.Range(1, 128).Select(i => new DbFieldEntity
            {
                CollectionId = source, Name = $"Другое {i}", FieldType = "text", Position = 2000 + i,
            }));
            ctx.SaveChanges();
        }
        var clients = repo.BulkAddRecords(target, [], [new BulkRecordRow("ABC", [])], 1, default);
        var rows = repo.BulkAddRecords(source, [code],
            [new BulkRecordRow("Первый", ["ABC"]), new BulkRecordRow("Второй", [null])], 2, default);
        var field = new DbField
        {
            CollectionId = source, Name = "Компания", FieldType = "relation",
            ConfigJson = new RelationConfig(target, true,
                Auto: new(code.ToString(), RelationConfig.TitleField)).ToConfigJson(),
        };
        using (var commands = new DatePeriodScalingTests.Commands(db.Path))
        {
            var preview = repo.PreviewAutoRelation(field);
            Assert.True(preview.CanApply);
            Assert.Equal(1, preview.Added);
            Assert.NotEmpty(commands.Snapshot);
            Assert.DoesNotContain(commands.Snapshot, sql => sql.Contains("db_fields", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("Position", StringComparison.OrdinalIgnoreCase)
                && !sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase));
        }
        var expected = repo.ReadRelationPropertyValues(source, code.ToString());
        using var reads = new DatePeriodScalingTests.Commands(db.Path);
        var values = repo.ReadRelationPropertyValues(source, code.ToString(), [rows[1], clients[0], rows[0], rows[1]]);
        Assert.Equal(expected, values);
        Assert.Collection(values, v => Assert.Equal("ABC", v.Raw), v => Assert.Empty(v.Raw));
        Assert.Contains(reads.Snapshot, sql => sql.Contains("db_field_values", StringComparison.OrdinalIgnoreCase)
            && sql.Contains("db_records", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(reads.Snapshot, sql => sql.Contains("CreatedBy", StringComparison.OrdinalIgnoreCase));
    }

    [SkippableTheory]
    [InlineData("sqlite", false)]
    [InlineData("postgres", false)]
    [InlineData("sqlite", true)]
    [InlineData("postgres", true)]
    public void Popular_target_updates_old_and_new_matches_across_pages_without_a_global_rebuild(
        string provider, bool title)
    {
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var source = SampleData.AddCollection(repo, "Заявки").Id!.Value;
        var target = SampleData.AddCollection(repo, "Компании").Id!.Value;
        var key = SampleData.AddField(repo, source, "Код").Id!.Value;
        var clients = repo.BulkAddRecords(target, [],
            [new BulkRecordRow("A", []), new BulkRecordRow("C", [])], 2, default);
        var rows = repo.BulkAddRecords(source, [key], Enumerable.Range(0, 1101).Select(i =>
        {
            var value = i < 550 ? "A" : i < 1100 ? "B" : "C";
            return new BulkRecordRow(value, [value]);
        }), 1101, default);
        var field = new DbField
        {
            CollectionId = source, Name = "Компания", FieldType = "relation",
            ConfigJson = new RelationConfig(target, false,
                Auto: new(title ? RelationConfig.TitleField : key.ToString(), RelationConfig.TitleField)).ToConfigJson()
        };
        var relation = repo.SaveAutoRelationField(field, repo.PreviewAutoRelation(field));
        using var ctx = db.OpenContext();
        // Контрольная запись C изменена без уведомления. На событие A → B
        // она реагировать не должна. Отдельно проверяем полное восстановление.
        if (title)
            ctx.DbRecords.Where(r => r.Id == rows[1100]).ExecuteUpdate(s => s.SetProperty(r => r.Title, "D"));
        else
            ctx.DbFieldValues.Where(v => v.RecordId == rows[1100] && v.FieldId == key)
                .ExecuteUpdate(s => s.SetProperty(v => v.Value, "D"));
        ctx.DbRecords.Where(r => r.Id == clients[0]).ExecuteUpdate(s => s.SetProperty(r => r.Title, "B"));
        var change = new RelationDataChange(db.Path, repo.MountedBaseId, target, 0, clients[0]);
        var run = ConstructorRepository.CaptureAutoRefreshGraph([repo], [change]);
        var result = Assert.Single(run(default));
        Assert.True(result.Applied, result.Message);
        Assert.Equal(1100, result.Changed);
        var linked = ctx.DbRecordLinks.AsNoTracking()
            .Where(l => l.FieldId == relation && l.ToRecordId == clients[0]).OrderBy(l => l.FromRecordId)
            .Select(l => l.FromRecordId).ToArray();
        Assert.Equal(rows.Skip(550).Take(550), linked);
        Assert.Equal([clients[1]], repo.GetLinkTargetIds(relation, rows[1100]));
        var recover = ConstructorRepository.CaptureAutoRefreshGraph([repo], [], refreshAll: true);
        Assert.Equal(1, Assert.Single(recover(default)).Changed);
        Assert.Empty(repo.GetLinkTargetIds(relation, rows[1100]));
    }

    [SkippableTheory]
    [InlineData("sqlite", true)]
    [InlineData("sqlite", false)]
    [InlineData("postgres", true)]
    [InlineData("postgres", false)]
    public void A_small_source_does_not_load_the_entire_directory_on_recovery(string provider, bool byTitle)
    {
        // EF запоминает наличие слушателя при первом запросе контекста.
        using var enable = new DatePeriodScalingTests.Commands(null);
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var source = SampleData.AddCollection(repo, "Заказы").Id!.Value;
        var target = SampleData.AddCollection(repo, "Клиенты").Id!.Value;
        var key = SampleData.AddField(repo, target, "Код").Id!.Value;
        var field = new DbField
        {
            CollectionId = source, Name = "Контрагент", FieldType = "relation",
            ConfigJson = new RelationConfig(target, true, Auto: new(RelationConfig.TitleField,
                byTitle ? RelationConfig.TitleField : key.ToString())).ToConfigJson(),
        };
        var relation = repo.SaveAutoRelationField(field, repo.PreviewAutoRelation(field));
        var clients = repo.BulkAddRecords(target, [key], Enumerable.Range(1, 5001)
            .Select(i => new BulkRecordRow($"Компания {i}", [$"Ключ {i}"])), 5001, default);
        var run = ConstructorRepository.CaptureAutoRefreshGraph([repo], [], refreshAll: true);
        void Check(int changed)
        {
            using var commands = new DatePeriodScalingTests.Commands(db.Path);
            var result = Assert.Single(run(default));
            Assert.True(result.Applied, result.Message);
            Assert.Equal(changed, result.Changed);
            var queries = commands.Snapshot.Where(sql => sql.Contains("db_records", StringComparison.OrdinalIgnoreCase)).ToArray();
            Assert.NotEmpty(queries);
            // Нельзя выдать в приложение все заголовки и отсортировать их.
            // Список номеров для совпавших ключей и страницы с LIMIT допустимы.
            Assert.DoesNotContain(queries, sql => sql.Contains("Title", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase)
                && !sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase));
        }
        Check(0);
        // Имитируем пропущенное уведомление. Без подписчика репозиторий
        // сразу же подбирает цель при вставке, до проверяемого восстановления.
        var missed = new List<RelationDataChange>();
        ConstructorRepository.RelationDataChanged += missed.Add;
        int row;
        try
        {
            row = repo.BulkAddRecords(source, [],
                [new(byTitle ? "Компания 5001" : "Ключ 5001", [])], 1, default).Single();
        }
        finally { ConstructorRepository.RelationDataChanged -= missed.Add; }
        Assert.Single(missed);
        Assert.Empty(repo.GetLinkTargetIds(relation, row));
        Check(1);
        Assert.Equal([clients[^1]], repo.GetLinkTargetIds(relation, row));
        Check(0);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Title_lookup_checks_both_ends_and_reverts_prior_pages_on_a_late_conflict(string provider)
    {
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var source = SampleData.AddCollection(repo, "Заказы").Id!.Value;
        var target = SampleData.AddCollection(repo, "Клиенты").Id!.Value;
        var clients = repo.BulkAddRecords(target, [], Enumerable.Range(1, 2050)
            .Select(i => new BulkRecordRow($"Компания {i}", [])), 2050, default);
        var rows = repo.BulkAddRecords(source, [], Enumerable.Range(0, 1026)
            .Select(i => new BulkRecordRow($"Компания {i + 1}", [])), 1026, default);
        var field = new DbField
        {
            CollectionId = source, Name = "Контрагент", FieldType = "relation",
            ConfigJson = new RelationConfig(target, true,
                Auto: new(RelationConfig.TitleField, RelationConfig.TitleField)).ToConfigJson(),
        };
        var relation = repo.SaveAutoRelationField(field, repo.PreviewAutoRelation(field));
        var run = ConstructorRepository.CaptureAutoRefreshGraph([repo], [], refreshAll: true);
        using var ctx = db.OpenContext();
        void Rename(int row, string value) => Assert.Equal(1, ctx.DbRecords.Where(r => r.Id == row)
            .ExecuteUpdate(s => s.SetProperty(r => r.Title, value)));
        Rename(rows[784], "Компания 2049");
        Rename(clients[1025], "Другой заголовок");
        var result = Assert.Single(run(default));
        Assert.True(result.Applied, result.Message);
        Assert.Equal(2, result.Changed);
        Assert.Equal([clients[2048]], repo.GetLinkTargetIds(relation, rows[784]));
        Assert.Empty(repo.GetLinkTargetIds(relation, rows[1025]));

        Rename(rows[784], "компания 2049");
        Rename(clients[2049], "Компания 1026");
        Rename(clients[1025], "Компания 1026");
        Assert.Equal(RelationAutoStatus.Ambiguous, Assert.Single(run(default)).Status);
        Assert.Equal([clients[2048]], repo.GetLinkTargetIds(relation, rows[784]));
        Rename(clients[2049], "Компания 2050");
        Assert.Equal(2, Assert.Single(run(default)).Changed);
        Assert.Empty(repo.GetLinkTargetIds(relation, rows[784]));
        Assert.Equal([clients[1025]], repo.GetLinkTargetIds(relation, rows[1025]));
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Unscoped_refresh_checks_exact_keys_and_edges_past_the_first_page(string provider)
    {
        using var enable = new DatePeriodScalingTests.Commands(null);
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var source = SampleData.AddCollection(repo, "Заказы").Id!.Value;
        var target = SampleData.AddCollection(repo, "Клиенты").Id!.Value;
        var sourceKey = SampleData.AddField(repo, source, "Ключ").Id!.Value;
        var targetKey = SampleData.AddField(repo, target, "Код").Id!.Value;
        var clients = repo.BulkAddRecords(target, [targetKey],
            [new("Первый", ["A"]), new("Второй", ["a"]), new("Пустой", [""]), new("Еще", ["B"])], 4, default);
        var orders = repo.BulkAddRecords(source, [sourceKey],
            Enumerable.Range(0, 1030).Select(i => new BulkRecordRow($"Запись {i}", [i == 580 ? "" : "A"])),
            1030, default);
        var field = new DbField
        {
            CollectionId = source, Name = "Клиент", FieldType = "relation",
            ConfigJson = new RelationConfig(target, true,
                Auto: new(sourceKey.ToString(), targetKey.ToString())).ToConfigJson(),
        };
        var id = repo.SaveAutoRelationField(field, repo.PreviewAutoRelation(field));
        var run = ConstructorRepository.CaptureAutoRefreshGraph([repo], [], refreshAll: true);
        using var context = db.OpenContext();
        var edges = context.DbRecordLinks.Where(l => l.FieldId == id);
        Assert.Equal(1029, edges.Count());
        Assert.Equal(0, Assert.Single(run(default)).Changed);

        // Первая порция с исправлением не должна заставлять все остальные
        // страницы перечитывать схему. При том же пропуске в середине
        // первая и вторая порции уже требуют полного разбора.
        int RepairOne(int row)
        {
            Assert.Equal(1, edges.Where(e => e.FromRecordId == row).ExecuteDelete());
            using var commands = new DatePeriodScalingTests.Commands(db.Path);
            var applied = Assert.Single(run(default));
            Assert.True(applied.Applied, applied.Message);
            Assert.Equal(1, applied.Changed);
            var reads = commands.Snapshot.Count(q => q.Contains("db_fields", StringComparison.OrdinalIgnoreCase));
            Assert.True(reads > 0);
            Assert.Equal([clients[0]], repo.GetLinkTargetIds(id, row));
            return reads;
        }
        var middle = RepairOne(orders[600]);
        var first = RepairOne(orders[1]);
        Assert.True(first <= middle, $"Чтений схемы при исправлении в начале {first}, в середине {middle}");

        void Set(int row, int key, string code) => Assert.Equal(1, context.DbFieldValues
            .Where(v => v.RecordId == row && v.FieldId == key)
            .ExecuteUpdate(s => s.SetProperty(v => v.Value, code)));
        // Во второй порции потеряно ребро, в последней изменен регистр.
        var missing = orders[590];
        var last = orders[^1];
        Assert.Equal(1, edges.Where(e => e.FromRecordId == missing).ExecuteDelete());
        Set(last, sourceKey, "a");
        var result = Assert.Single(run(default));
        Assert.True(result.Applied, result.Message);
        Assert.Equal(2, result.Changed);
        Assert.Equal([clients[0]], repo.GetLinkTargetIds(id, missing));
        Assert.Equal([clients[1]], repo.GetLinkTargetIds(id, last));
        Assert.Empty(repo.GetLinkTargetIds(id, orders[580]));

        // Один подходящий ключ только на последней странице, а цели
        // неоднозначны. Возврат к обычному подбору обязателен.
        Set(missing, sourceKey, "не совпадает");
        Set(clients[3], targetKey, "a");
        Assert.Equal(RelationAutoStatus.Ambiguous, Assert.Single(run(default)).Status);
        Assert.Equal(1029, edges.Count());
        Assert.Equal([clients[0]], repo.GetLinkTargetIds(id, missing));
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Recovery_pages_share_one_rollback_and_a_clean_pass_needs_no_writer(string provider)
    {
        using var db = new MultiUserTestDatabase(provider);
        var repo = db.Repo;
        var source = SampleData.AddCollection(repo, "Заказы").Id!.Value;
        var target = SampleData.AddCollection(repo, "Клиенты").Id!.Value;
        var key = SampleData.AddField(repo, target, "Код").Id!.Value;
        int Add(string value)
        {
            var record = SampleData.AddRecord(repo, target, value).Id!.Value;
            repo.SetFieldValue(record, key, value);
            return record;
        }

        var a = Add("A");
        var b = Add("B");
        var conflict = Add("B");
        var auto = new DbField
        {
            CollectionId = source, Name = "Клиент", FieldType = "relation",
            ConfigJson = new RelationConfig(target, true,
                Auto: new(RelationConfig.TitleField, key.ToString())).ToConfigJson(),
        };
        var id = repo.SaveAutoRelationField(auto, repo.PreviewAutoRelation(auto));
        var changes = new List<RelationDataChange>();
        ConstructorRepository.RelationDataChanged += changes.Add;
        List<int> added;
        try
        {
            added = repo.BulkAddRecords(source, [],
                Enumerable.Range(0, 520).Select(i => new BulkRecordRow(i == 519 ? "B" : "A", [])),
                520, default);
        }
        finally { ConstructorRepository.RelationDataChanged -= changes.Add; }
        using var ctx = db.OpenContext();
        // На границе порций одно значение позиции. Порядок задается парой с номером строки.
        ctx.DbRecords.Where(r => r.CollectionId == source).ExecuteUpdate(s => s.SetProperty(r => r.Position, 1000));
        ConstructorRepository.ForgetRelationCatalog();
        var run = ConstructorRepository.CaptureAutoRefreshGraph([repo], [], refreshAll: true);
        var rejected = Assert.Single(run(default));
        Assert.Equal(RelationAutoStatus.Ambiguous, rejected.Status);
        Assert.False(ctx.DbRecordLinks.Any(l => l.FieldId == id));
        var log = ctx.ChangeLog.Where(l => l.TargetType == "records" && l.Action == "update" && l.TargetName == "Клиент");
        Assert.False(log.Any());

        ctx.DbFieldValues.Where(v => v.RecordId == conflict && v.FieldId == key)
            .ExecuteUpdate(s => s.SetProperty(v => v.Value, "C"));
        var success = Assert.Single(run(default));
        Assert.True(success.Applied, success.Message);
        Assert.Equal(520, success.Changed);
        Assert.Equal([512L, 8L], log.OrderBy(l => l.Id).Select(l => l.Count!.Value).ToArray());
        Assert.Equal(519, ctx.DbRecordLinks.Count(l => l.FieldId == id && l.ToRecordId == a));
        Assert.Equal([b], repo.GetLinkTargetIds(id, added[^1]));
        using var writing = ctx.Database.BeginTransaction();
        if (provider == "postgres")
            ctx.Database.ExecuteSqlRaw("LOCK TABLE db_record_links IN SHARE MODE");
        var clean = Assert.Single(run(default));
        Assert.True(clean.Applied, clean.Message);
        Assert.Equal(0, clean.Changed);
        writing.Rollback();
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Different_properties_keep_their_record_numbers_until_the_transaction_commits(string provider)
    {
        using var f = new RelationIntegrityFixture(provider);
        var repo = f.Source.Constructor;
        var one = SampleData.AddField(repo, f.SourceCollection, "Заметка").Id!.Value;
        var two = SampleData.AddField(repo, f.SourceCollection, "Цвет").Id!.Value;
        var other = SampleData.AddRecord(repo, f.SourceCollection, "Б").Id!.Value;
        var changes = new List<RelationDataChange>();
        ConstructorRepository.RelationDataChanged += changes.Add;
        try
        {
            using var tx = f.Source.Context.Database.BeginTransaction();
            repo.SetFieldValue(f.SourceRecord, one, "А");
            repo.SetFieldValue(other, two, "Зеленый");
            Assert.Empty(changes);
            tx.Commit();
        }
        finally { ConstructorRepository.RelationDataChanged -= changes.Add; }
        Assert.Equal(2, changes.Count);
        Assert.Equal(f.SourceRecord, Assert.Single(changes, c => c.ChangedFieldId == one).RecordId);
        Assert.Equal(other, Assert.Single(changes, c => c.ChangedFieldId == two).RecordId);
    }

    [SkippableTheory]
    [InlineData("sqlite", 2)]
    [InlineData("postgres", 2)]
    [InlineData("sqlite", 3000)]
    [InlineData("postgres", 3000)]
    public void Different_properties_in_the_journal_do_not_trigger_unrelated_rules(string provider, int count)
    {
        using var f = new RelationIntegrityFixture(provider);
        var repo = f.Source.Constructor;
        var ctx = f.Source.Context;
        var one = SampleData.AddField(repo, f.SourceCollection, "Заметка").Id!.Value;
        var two = SampleData.AddField(repo, f.SourceCollection, "Цвет").Id!.Value;
        var field = new DbField
        {
            CollectionId = f.SourceCollection, FieldType = "relation", Name = "По названию",
            ConfigJson = new RelationConfig(f.LocalCollection, false,
                Auto: new(RelationConfig.TitleField, RelationConfig.TitleField)).ToConfigJson(),
        };
        var id = repo.SaveAutoRelationField(field, repo.PreviewAutoRelation(field));
        ConstructorRepository.ForgetRelationCatalog();
        string? checkpoint = null;
        IReadOnlyList<RelationAutoApplyResult> Resume()
        {
            var recovery = new ConstructorRepository.RelationRecovery(checkpoint);
            var result = ConstructorRepository.CaptureWindowRefresh([repo], [], recovery)(default);
            Assert.NotNull(recovery.Next);
            checkpoint = recovery.Next;
            return result;
        }
        var scans = Core.BackgroundMetrics.AutoFull.Started;
        Assert.True(Assert.Single(Resume()).Applied);
        Assert.Equal(scans + 1, Core.BackgroundMetrics.AutoFull.Started);
        Assert.Empty(Resume());
        Assert.Equal(scans + 1, Core.BackgroundMetrics.AutoFull.Started);
        var keys = new[] { one, two };
        // Сохраненная порция большого столбца, который не участвует в правиле,
        // не должна превращать следующий вход в повторный расчет всех связей.
        ChangeScope.NoteFieldChunk(ctx, f.SourceCollection, one);
        Assert.Empty(Resume());
        Assert.Equal(scans + 1, Core.BackgroundMetrics.AutoFull.Started);
        ChangeScope.NoteFieldChunk(ctx, f.SourceCollection, two);
        var scopes = keys.Select(k => ChangeScope.For(f.SourceCollection, k, f.SourceRecord).Encode()).ToArray();
        void Journal(int i) => ctx.ChangeLog.Add(new ChangeLogEntity
        {
            Ts = DateTime.UtcNow.ToString("o"), Action = "update", TargetType = "record",
            ScopeJson = scopes[i % scopes.Length]
        });
        for (int i = 0; i < count; i++) Journal(i);
        ctx.SaveChanges();
        // Название не менялось. Ни одна из правок не требует запуска правила.
        Assert.Empty(Resume());
        Assert.Equal(scans + 1, Core.BackgroundMetrics.AutoFull.Started);
        // Между запусками вводили текст по буквам и вернули исходное
        // значение постороннего свойства. Изменения известны, хотя старой
        // строки истории больше нет.
        foreach (var note in new[] { "П", "Пр", "" })
        {
            repo.SetFieldValue(f.SourceRecord, one, note);
            Assert.Empty(Resume());
            Assert.Equal(scans + 1, Core.BackgroundMetrics.AutoFull.Started);
        }
        // Даже один пропуск внутри потока требует общей сверки. В пропущенном
        // сообщении мог быть ключ единственной измененной записи.
        ctx.DbRecords.Where(r => r.Id == f.SourceRecord).ExecuteUpdate(s => s.SetProperty(r => r.Title, "Локальная Б"));
        for (int i = 0; i < 3; i++) Journal(i);
        ctx.SaveChanges();
        var middle = ctx.ChangeLog.Max(e => e.Id) - 1;
        Assert.Equal(1, ctx.ChangeLog.Where(e => e.Id == middle).ExecuteDelete());
        Assert.Equal(1, Assert.Single(Resume()).Changed);
        Assert.Equal([f.LocalRecords[1]], repo.GetLinkTargetIds(id, f.SourceRecord));
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public void Recovery_skips_unchanged_rules_replays_a_committed_edit_and_falls_back_on_a_truncated_log(string provider)
    {
        using var f = new RelationIntegrityFixture(provider);
        var repo = f.Source.Constructor;
        var ctx = f.Source.Context;
        var field = new DbField
        {
            CollectionId = f.SourceCollection, FieldType = "relation", Name = "По названию",
            ConfigJson = new RelationConfig(f.LocalCollection, false,
                Auto: new(RelationConfig.TitleField, RelationConfig.TitleField)).ToConfigJson(),
        };
        var id = repo.SaveAutoRelationField(field, repo.PreviewAutoRelation(field));
        string? checkpoint = null;
        IReadOnlyList<RelationAutoApplyResult> Mount()
        {
            ConstructorRepository.ForgetRelationCatalog();
            var recovery = new ConstructorRepository.RelationRecovery(checkpoint);
            var result = ConstructorRepository.CaptureWindowRefresh([repo], [], recovery)(CancellationToken.None);
            Assert.True(recovery.Next is not null, string.Join(", ", result.Select(r => r.Message)));
            Assert.DoesNotContain(f.Source.Path, recovery.Next);
            checkpoint = recovery.Next;
            return result;
        }
        Assert.True(Assert.Single(Mount()).Applied);
        Assert.Empty(Mount());
        // Процесс завершился сразу после коммита, до получения события окном.
        using (var tx = ctx.Database.BeginTransaction())
        {
            ctx.DbRecords.Where(r => r.Id == f.SourceRecord).ExecuteUpdate(s => s.SetProperty(r => r.Title, "Локальная Б"));
            ctx.ChangeLog.Add(new ChangeLogEntity
            {
                TargetType = "record", Action = "update", Ts = DateTime.UtcNow.ToString("o"),
                ScopeJson = ChangeScope.For(f.SourceCollection, 0, f.SourceRecord).Encode(),
            });
            ctx.SaveChanges();
            if (ctx.IsPostgres)
            {
                // Видим прежнюю голову журнала. Еще не зафиксированная запись
                // не требует перечитать все записи и не позволяет продвинуть отметку.
                var concurrent = new ConstructorRepository.RelationRecovery(checkpoint);
                Assert.Empty(ConstructorRepository.CaptureWindowRefresh([repo], [], concurrent)(CancellationToken.None));
                Assert.Null(concurrent.Next);
                // Другой пользователь подтвердил уже следующий номер. После
                // рестарта понадобится и пропущенный нижний номер, и верхний.
                using var other = new AppDbContext(f.Source.Path);
                other.ChangeLog.Add(new ChangeLogEntity
                {
                    TargetType = "record", Action = "export", Ts = DateTime.UtcNow.ToString("o")
                });
                other.SaveChanges();
                var overtaken = new ConstructorRepository.RelationRecovery(checkpoint);
                var result = ConstructorRepository.CaptureWindowRefresh([repo], [], overtaken)(CancellationToken.None);
                Assert.All(result, r => Assert.True(r.Applied && r.Changed == 0, r.Message));
                Assert.Null(overtaken.Next);
            }
            tx.Commit();
        }
        Assert.Empty(repo.GetLinkTargetIds(id, f.SourceRecord));
        Assert.Equal(1, Assert.Single(Mount()).Changed);
        Assert.Equal([f.LocalRecords[1]], repo.GetLinkTargetIds(id, f.SourceRecord));
        // Запись о самом подборе не запускает его снова.
        Assert.Empty(Mount());
        // Возврат исходного ключа после перезапуска должен вернуть и саму
        // ссылку. Между двумя правками уже зафиксирован подбор.
        void MissedEdit(string title, int previous)
        {
            var missed = new List<RelationDataChange>();
            ConstructorRepository.RelationDataChanged += missed.Add;
            try { repo.SetRecordTitle(f.SourceRecord, title); }
            finally { ConstructorRepository.RelationDataChanged -= missed.Add; }
            Assert.NotEmpty(missed);
            Assert.Equal([previous], repo.GetLinkTargetIds(id, f.SourceRecord));
        }
        MissedEdit("Локальная А", f.LocalRecords[1]);
        Assert.Equal(1, Assert.Single(Mount()).Changed);
        Assert.Empty(Mount());
        MissedEdit("Локальная Б", f.LocalRecords[0]);
        Assert.Equal(1, Assert.Single(Mount()).Changed);
        Assert.Equal([f.LocalRecords[1]], repo.GetLinkTargetIds(id, f.SourceRecord));
        Assert.Empty(Mount());
        ctx.DbRecords.Where(r => r.Id == f.SourceRecord).ExecuteUpdate(s => s.SetProperty(r => r.Title, "Локальная А"));
        ctx.ChangeLog.ExecuteDelete();
        Assert.Equal(1, Assert.Single(Mount()).Changed);
        Assert.Equal([f.LocalRecords[0]], repo.GetLinkTargetIds(id, f.SourceRecord));
        var interrupted = new ConstructorRepository.RelationRecovery(checkpoint);
        var cancelled = ConstructorRepository.CaptureWindowRefresh([repo], [], interrupted)(new CancellationToken(true));
        Assert.Equal(RelationAutoStatus.Cancelled, Assert.Single(cancelled).Status);
        Assert.Null(interrupted.Next);
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task Mount_checks_only_the_catalog_and_only_a_full_report_can_be_used_for_repair(string provider)
    {
        using var f = new RelationIntegrityFixture(provider);
        var id = f.InsertEdge(f.Relation, f.SourceRecord, 0, 999990, bypassConstraints: true);
        var source = f.Source.Constructor;
        var passes = Core.BackgroundMetrics.Check.Started;
        var startup = await ConstructorRepository.CaptureStartupIntegrityScan()(source, CancellationToken.None);
        Assert.Equal(passes, Core.BackgroundMetrics.Check.Started);
        Assert.NotNull(startup);
        Assert.True(startup.ScannedFields > 0);
        Assert.Equal(0, startup.ScannedEdges);
        Assert.Empty(startup.Fingerprint);
        var full = await source.ScanRelationIntegrityAsync();
        Assert.Equal(passes + 1, Core.BackgroundMetrics.Check.Started);
        Assert.Equal(RelationIntegrityStatus.Completed, full.Status);
        Assert.NotEmpty(full.Fingerprint);
        Assert.Contains(full.Issues, i => i.EdgeId == id && i.Kind == RelationIntegrityIssueKind.MissingTargetRecord);
        Assert.Contains(id, f.EdgeIds());
    }

    [SkippableTheory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task Empty_source_is_skipped_but_an_orphan_edge_still_requires_diagnostics(string provider)
    {
        using var f = new RelationIntegrityFixture(provider);
        var scan = ConstructorRepository.CaptureStartupIntegrityScan();
        Task<RelationIntegrityReport?> Run() => scan(f.Source.Constructor, CancellationToken.None);
        Assert.Equal(RelationIntegrityStatus.Completed, (await Run())?.Status);
        f.ExecuteSource("DELETE FROM db_fields WHERE FieldType IN ('relation','lookup','rollup')");
        Assert.Null(await Run());
        var edge = f.InsertEdge(900003, f.SourceRecord, 0, f.LocalRecords[0], bypassConstraints: true);
        var report = await Run();
        Assert.NotNull(report);
        Assert.Equal(RelationIntegrityStatus.Completed, report.Status);
        Assert.Contains(report.Issues, issue => issue.EdgeId == edge && issue.Kind == RelationIntegrityIssueKind.MissingSourceField);
        Assert.Equal(edge, Assert.Single(f.EdgeIds()));
    }
}
