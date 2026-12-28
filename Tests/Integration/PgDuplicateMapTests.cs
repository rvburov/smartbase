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

    // Один раз выполнить действие перед командой EF, текст которой содержит marker, — на потоке
    // команды, до ее отправки серверу.
    private sealed class BeforeCommand : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _marker;
        private readonly Action _action;
        private readonly IDisposable _all;
        private readonly List<IDisposable> _listeners = [];
        private int _fired;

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
                && Interlocked.Exchange(ref _fired, 1) == 0)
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
