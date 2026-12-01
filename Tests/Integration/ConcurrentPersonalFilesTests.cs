using System.Collections.Concurrent;
using SmartBase.Database;

namespace SmartBase.Tests.Integration;

/// <summary>
/// Личные app.db принадлежат отдельным пользователям. Проверяем параллельную запись настроек,
/// не приписывая глобальному AppSettings несколько хранилищ сразу.
/// </summary>
public sealed class ConcurrentPersonalFilesTests
{
    [Fact]
    public void Thousand_independent_personal_stores_roundtrip_settings_without_static_store_races()
    {
        using var root = new TempDir();
        try
        {
            // Это 1000 отдельных пользовательских наборов данных, выполняемых восемью
            // работниками. Личные настройки не являются общей многопользовательской БД.
            RunUsers(1000, 8, client =>
            {
                var home = Directory.CreateDirectory(Path.Combine(root.Path, $"Участник {client:D4}")).FullName;
                var source = Path.Combine(home, "database.db");
                var system = Path.Combine(home, "app.db");
                var first = $"Имя {client}";
                var last = $"Фамилия {client}";
                try
                {
                    using (var registry = DatabaseRegistry.Open(source, system))
                    {
                        Assert.True(registry.IsFreshInstall);
                        registry.Set("profile.firstName", first);
                        registry.Set("profile.lastName", "Прежнее");
                        registry.Set("profile.lastName", last);
                        registry.Set("profile.department", $"Подразделение {client % 10}");
                        registry.Set("ext.concurrent.temporary", "Удалить");
                        registry.Remove("ext.concurrent.temporary");
                        registry.Remove("ext.concurrent.temporary");
                        Assert.Null(registry.Get("ext.concurrent.temporary"));
                        Assert.Equal(first, registry.Get("profile.firstName"));
                        Assert.Equal(last, registry.Get("profile.lastName"));
                        Assert.Equal(3, registry.KeysWithPrefix("profile.").Count);
                    }
                    using (var reopened = DatabaseRegistry.Open(source, system))
                    {
                        Assert.False(reopened.IsFreshInstall);
                        Assert.Equal(first, reopened.Get("profile.firstName"));
                        Assert.Equal(last, reopened.Get("profile.lastName"));
                        Assert.Equal($"Подразделение {client % 10}", reopened.Get("profile.department"));
                        Assert.Empty(reopened.KeysWithPrefix("ext.concurrent."));
                    }
                }
                finally
                {
                    // Не держим 1000 простаивающих SQLite-хендлов в одном процессе:
                    // сбрасываем только пул этой уже закрытой личной базы, не соседей.
                    using var key = SqliteGate.NewConnection($"Data Source={system}");
                    SqliteGate.ClearPool(key);
                }
            });
            Assert.Equal(1000, Directory.GetFiles(root.Path, "app.db", SearchOption.AllDirectories).Length);
            Assert.Empty(Directory.GetFiles(root.Path, "*.sbtmp", SearchOption.AllDirectories));
        }
        finally
        {
            // После завершения ВСЕХ работников, перед удалением только нашей фикстуры:
            // pooled SQLite-хендлы на Windows могут еще удерживать app.db открытыми.
            SqliteGate.ClearAllPools();
        }
    }

    private static void RunUsers(int count, int workers, Action<int> action)
    {
        var errors = new ConcurrentQueue<Exception>();
        var ready = new CountdownEvent(workers);
        var start = new ManualResetEventSlim(false);
        var threads = Enumerable.Range(0, workers).Select(worker => new Thread(() =>
        {
            try
            {
                ready.Signal();
                if (!start.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Барьер файловых сессий не освобожден");
                for (var client = worker; client < count; client += workers)
                {
                    try { action(client); }
                    catch (Exception ex) { errors.Enqueue(new InvalidOperationException($"Личный набор данных {client}", ex)); }
                }
            }
            catch (Exception ex) { errors.Enqueue(ex); }
        }) { IsBackground = true, Name = "personal-files" }).ToArray();
        var launched = new List<Thread>();
        var prepared = false;
        var joined = true;
        try
        {
            foreach (var thread in threads) { thread.Start(); launched.Add(thread); }
            prepared = ready.Wait(TimeSpan.FromSeconds(30));
        }
        finally
        {
            start.Set();
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            foreach (var thread in launched)
            {
                var remaining = TimeSpan.FromMinutes(3) - deadline.Elapsed;
                joined &= thread.Join(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }
            if (joined) { ready.Dispose(); start.Dispose(); }
        }
        Assert.True(prepared, "Файловые сессии не подготовились вовремя");
        Assert.True(joined, "Файловые сессии не завершились за три минуты");
        Assert.True(errors.IsEmpty, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
    }
}
