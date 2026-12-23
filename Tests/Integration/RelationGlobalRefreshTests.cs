using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SmartBase.Core.Models;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Integration;

public sealed class RelationGlobalRefreshTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cross_database_auto_lookup_chain_refreshes_in_dependency_order_from_reverse_input_order(bool mountedOnly)
    {
        using var f = new Fixture();
        f.A.Constructor.SetRecordTitle(f.RootRecord, "new");
        Func<CancellationToken, IReadOnlyList<RelationAutoApplyResult>> work;
        using (mountedOnly ? RelationDbResolver.UseScopedResolver(_ => null, _ => 0) : null)
            work = ConstructorRepository.CaptureAutoRefreshGraph(
                [f.C.Constructor, f.B.Constructor, f.A.Constructor], [f.RootChange], mountedOnly: mountedOnly);
        var results = work(CancellationToken.None);
        Assert.Equal(2, results.Count);
        Assert.All(results, result => Assert.True(result.Applied, result.Message));
        Assert.Equal([f.NewChoice], f.B.Constructor.GetLinkTargetIds(f.MiddleAuto, f.MiddleRecord));
        Assert.Empty(f.C.Constructor.GetLinkEdges(f.LastAuto, f.OldRecord));
        Assert.Equal([(f.MiddleRecord, f.B.LinkId)], f.C.Constructor.GetLinkEdges(f.LastAuto, f.NewRecord));
    }

    [Fact]
    public void An_unavailable_upstream_database_preserves_the_whole_dependent_chain()
    {
        using var f = new Fixture();
        f.A.Constructor.SetRecordTitle(f.RootRecord, "new");
        var work = ConstructorRepository.CaptureAutoRefreshGraph(
            [f.C.Constructor, f.B.Constructor], [f.RootChange], refreshAll: true);
        var results = work(CancellationToken.None);
        Assert.Equal(2, results.Count);
        Assert.All(results, result => Assert.False(result.Applied));
        Assert.Contains(results, result => result.Status == RelationAutoStatus.Unavailable);
        f.AssertOldEdges();
    }

    [Fact]
    public void A_damaged_cross_database_cycle_is_rejected_before_any_rule_writes()
    {
        using var f = new Fixture();
        var toLast = f.B.Constructor.AddField(new DbField
        {
            CollectionId = f.MiddleCollection, Name = "Запись последней базы", FieldType = "relation",
            ConfigJson = new RelationConfig(f.LastCollection, true, TargetDbId: f.C.LinkId).ToConfigJson(),
        });
        f.B.Constructor.SetLinkEdges(toLast.Id!.Value, f.MiddleRecord, [new(f.C.LinkId, f.OldRecord)]);
        var lastValue = f.B.Constructor.AddField(new DbField
        {
            CollectionId = f.MiddleCollection, Name = "Связь последней базы", FieldType = "lookup",
            ConfigJson = new RelationComputedConfig(toLast.Id.Value, f.LastAuto.ToString()).ToConfigJson(),
        });
        // Имитируем существующую поврежденную настройку в файле базы, минуя валидатор UI.
        var entity = f.B.Context.DbFields.Single(x => x.Id == f.MiddleAuto);
        entity.ConfigJson = new RelationConfig(f.ChoicesCollection, true,
            Auto: new(lastValue.Id!.Value.ToString(), RelationConfig.TitleField)).ToConfigJson();
        f.B.Context.SaveChanges();
        f.A.Constructor.SetRecordTitle(f.RootRecord, "new");
        var work = ConstructorRepository.CaptureAutoRefreshGraph(
            [f.C.Constructor, f.B.Constructor, f.A.Constructor], [f.RootChange], refreshAll: true);
        var result = Assert.Single(work(CancellationToken.None));
        Assert.Equal(RelationAutoStatus.InvalidRule, result.Status);
        f.AssertOldEdges();
    }

    // Чужая правка: журнал называет базу, но не коллекцию и не свойство. Пересчитываются только
    // правила, зависящие от этой базы, — правка в посторонней базе не трогает ни одного правила.
    [Fact]
    public void A_remote_change_recomputes_only_rules_that_depend_on_that_database()
    {
        using var f = new Fixture();
        using var other = new TempDatabase(dbId: 4);
        SampleData.AddCollection(other.Constructor, "Посторонняя");
        ConstructorRepository[] all = [f.C.Constructor, f.B.Constructor, f.A.Constructor, other.Constructor];

        var unrelated = ConstructorRepository.CaptureAutoRefreshGraph(all,
            [new RelationDataChange(other.Path, other.LinkId, RelationDataChange.AnyCollection)]);
        Assert.Empty(unrelated(CancellationToken.None));

        f.A.Constructor.SetRecordTitle(f.RootRecord, "new");
        var related = ConstructorRepository.CaptureAutoRefreshGraph(all,
            [new RelationDataChange(f.A.Path, f.A.LinkId, RelationDataChange.AnyCollection)]);
        var results = related(CancellationToken.None);
        Assert.Equal(2, results.Count);
        Assert.All(results, result => Assert.True(result.Applied, result.Message));
        Assert.Equal([f.NewChoice], f.B.Constructor.GetLinkTargetIds(f.MiddleAuto, f.MiddleRecord));
        Assert.Equal([(f.MiddleRecord, f.B.LinkId)], f.C.Constructor.GetLinkEdges(f.LastAuto, f.NewRecord));
    }

    // Окно держит списки свойств-связей баз в памяти: проход на очередную правку не открывает
    // каждую базу заново, пока в ней не правили свойства. Своя правка свойства забывает список
    // своей базы (шина), остальные базы не перечитываются. По спискам же окно решает, ссылается
    // ли видимая таблица на изменившуюся базу.
    [Fact]
    public void Window_pass_reads_rule_lists_once_until_fields_change()
    {
        using var f = new Fixture();
        using var reads = new RuleListReads([f.A.Path, f.B.Path, f.C.Path]);
        ConstructorRepository.ForgetRelationCatalog();
        void Pass() => ConstructorRepository.CaptureAutoRefreshGraph([f.C.Constructor, f.B.Constructor, f.A.Constructor],
            [new RelationDataChange(f.A.Path, f.A.LinkId, RelationDataChange.AnyCollection)],
            mountedOnly: false, cachedRules: true)(CancellationToken.None);

        Pass();
        Assert.Equal(3, reads.Count);
        Pass();
        Assert.Equal(3, reads.Count);

        Assert.True(ConstructorRepository.LinksTo(f.B.Path, f.MiddleCollection, f.A.LinkId));
        Assert.True(ConstructorRepository.LinksTo(f.C.Path, f.LastCollection, f.B.LinkId));
        Assert.False(ConstructorRepository.LinksTo(f.A.Path, f.RootCollection, f.B.LinkId));

        f.A.Constructor.AddField(new DbField { CollectionId = f.RootCollection, Name = "Новое свойство", FieldType = "text" });
        Assert.Null(ConstructorRepository.LinksTo(f.A.Path, f.RootCollection, f.B.LinkId));
        Pass();
        Assert.Equal(4, reads.Count);

        ConstructorRepository.ForgetRelationCatalog();
        Pass();
        Assert.Equal(7, reads.Count);
    }

    // Чтения списка свойств-связей (метка запроса) по файлам этих баз — параллельные тесты не в счет.
    private sealed class RuleListReads : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string[] _paths;
        private readonly List<IDisposable> _subscriptions = [];
        private readonly IDisposable _all;
        private int _count;
        public int Count => Volatile.Read(ref _count);

        public RuleListReads(string[] paths)
        {
            _paths = paths;
            _all = DiagnosticListener.AllListeners.Subscribe(this);
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name != "Microsoft.EntityFrameworkCore") return;
            lock (_subscriptions) _subscriptions.Add(listener.Subscribe(this,
                name => name == RelationalEventId.CommandExecuted.Name));
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is CommandExecutedEventData data
                && data.Command.CommandText.Contains(ConstructorRepository.RelationCatalogTag, StringComparison.Ordinal)
                && _paths.Any(p => data.Command.Connection?.ConnectionString.Contains(p, StringComparison.Ordinal) ?? false))
                Interlocked.Increment(ref _count);
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }
        public void Dispose()
        {
            _all.Dispose();
            lock (_subscriptions) foreach (var subscription in _subscriptions) subscription.Dispose();
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TempDatabase A { get; } = new(dbId: 1);
        public TempDatabase B { get; } = new(dbId: 2);
        public TempDatabase C { get; } = new(dbId: 3);
        private readonly Action<RelationDataChange> _ignore = _ => { };
        private readonly IDisposable _resolver;
        public int RootCollection { get; }
        public int RootRecord { get; }
        public int MiddleCollection { get; }
        public int MiddleRecord { get; }
        public int ChoicesCollection { get; }
        public int OldChoice { get; }
        public int NewChoice { get; }
        public int MiddleAuto { get; }
        public int LastCollection { get; }
        public int OldRecord { get; }
        public int NewRecord { get; }
        public int LastAuto { get; }
        public RelationDataChange RootChange => new(A.Path, A.LinkId, RootCollection, 0, RootRecord);

        public Fixture()
        {
            // Имитируем приложение: изменения выпускают событие, один подготовленный запуск
            // ниже должен обновить весь граф. Промежуточных headless-пересчетов здесь нет.
            ConstructorRepository.RelationDataChanged += _ignore;
            _resolver = RelationDbResolver.UseScopedResolver(id =>
                id == A.LinkId ? A.Constructor : id == B.LinkId ? B.Constructor : id == C.LinkId ? C.Constructor : null);
            try
            {
                RootCollection = SampleData.AddCollection(A.Constructor, "Корневые значения").Id!.Value;
                RootRecord = SampleData.AddRecord(A.Constructor, RootCollection, "old").Id!.Value;
                MiddleCollection = SampleData.AddCollection(B.Constructor, "Промежуточные записи").Id!.Value;
                MiddleRecord = SampleData.AddRecord(B.Constructor, MiddleCollection, "Промежуточная запись").Id!.Value;
                ChoicesCollection = SampleData.AddCollection(B.Constructor, "Варианты").Id!.Value;
                OldChoice = SampleData.AddRecord(B.Constructor, ChoicesCollection, "old").Id!.Value;
                NewChoice = SampleData.AddRecord(B.Constructor, ChoicesCollection, "new").Id!.Value;
                var rootRelation = B.Constructor.AddField(new DbField
                {
                    CollectionId = MiddleCollection, Name = "Корневая запись", FieldType = "relation",
                    ConfigJson = new RelationConfig(RootCollection, true, TargetDbId: A.LinkId).ToConfigJson(),
                });
                B.Constructor.SetLinkEdges(rootRelation.Id!.Value, MiddleRecord, [new(A.LinkId, RootRecord)]);
                var rootLookup = B.Constructor.AddField(new DbField
                {
                    CollectionId = MiddleCollection, Name = "Ключ корня", FieldType = "lookup",
                    ConfigJson = new RelationComputedConfig(rootRelation.Id.Value).ToConfigJson(),
                });
                MiddleAuto = B.Constructor.AddField(new DbField
                {
                    CollectionId = MiddleCollection, Name = "Выбранный вариант", FieldType = "relation",
                    ConfigJson = new RelationConfig(ChoicesCollection, true,
                        Auto: new(rootLookup.Id!.Value.ToString(), RelationConfig.TitleField)).ToConfigJson(),
                }).Id!.Value;
                var selectedLookup = B.Constructor.AddField(new DbField
                {
                    CollectionId = MiddleCollection, Name = "Название варианта", FieldType = "lookup",
                    ConfigJson = new RelationComputedConfig(MiddleAuto).ToConfigJson(),
                });
                LastCollection = SampleData.AddCollection(C.Constructor, "Конечные записи").Id!.Value;
                OldRecord = SampleData.AddRecord(C.Constructor, LastCollection, "old").Id!.Value;
                NewRecord = SampleData.AddRecord(C.Constructor, LastCollection, "new").Id!.Value;
                LastAuto = C.Constructor.AddField(new DbField
                {
                    CollectionId = LastCollection, Name = "Промежуточная запись", FieldType = "relation",
                    ConfigJson = new RelationConfig(MiddleCollection, true, TargetDbId: B.LinkId,
                        Auto: new(RelationConfig.TitleField, selectedLookup.Id!.Value.ToString())).ToConfigJson(),
                }).Id!.Value;
                AssertOldEdges();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void AssertOldEdges()
        {
            Assert.Equal([OldChoice], B.Constructor.GetLinkTargetIds(MiddleAuto, MiddleRecord));
            Assert.Equal([(MiddleRecord, B.LinkId)], C.Constructor.GetLinkEdges(LastAuto, OldRecord));
            Assert.Empty(C.Constructor.GetLinkEdges(LastAuto, NewRecord));
        }

        public void Dispose()
        {
            _resolver.Dispose();
            ConstructorRepository.RelationDataChanged -= _ignore;
            C.Dispose();
            B.Dispose();
            A.Dispose();
        }
    }
}
