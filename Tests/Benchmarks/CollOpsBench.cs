using System.Diagnostics;
using System.Text;
using Npgsql;
using SmartBase.Database;
using SmartBase.Database.Repositories;

namespace SmartBase.Tests.Benchmarks;

/// <summary>
/// Дубль, удаление и перенос одной большой коллекции на SQLite и PostgreSQL — теми же методами,
/// что зовет боковая панель. На каждую операцию: время, ЦП процесса программы, ЦП сервера
/// PostgreSQL и пик памяти. Прогон: дубль и удаление на SQLite, перенос SQLite → SQLite и обратно,
/// SQLite → PostgreSQL, дубль и удаление на PostgreSQL, PostgreSQL → PostgreSQL и обратно в SQLite.
/// Удаление мерится дважды: прежним путем целиком и путем панели — отметка (столько ждет человек)
/// и удаление в фоне бережным темпом. Перенос мерится как в панели: копия (ожидание) и отдельно
/// удаление исходника в фоне. Коллекция после круга возвращается в исходную базу, поэтому
/// прогонов может быть несколько.
///
/// ЦП сервера берется из cpu.stat его контейнера (cgroup v2, строка usage_usec): путь задает
/// --pg-cpu-stat. Без него столбец нулевой. Итоги и методика — в
/// docs/developer/architecture/performance/collection-ops.md.
/// </summary>
internal static class CollOpsBench
{
    private sealed record Row(int Run, string Op, double WallMs, double AppCpuMs, double PgCpuMs, long PeakRssMb);

    private static readonly List<Row> Rows = [];
    private static string? _pgCpuStat;

    public static int Run(string[] args)
    {
        SQLitePCL.Batteries_V2.Init();
        Console.OutputEncoding = Encoding.UTF8;

        var src     = BenchUtil.ArgStr(args, "--db");
        var colName = BenchUtil.ArgStr(args, "--col") ?? "Широкая";
        var runs    = BenchUtil.ArgInt(args, "--runs") ?? 3;
        var noPg    = args.Contains("--no-pg");
        _pgCpuStat  = BenchUtil.ArgStr(args, "--pg-cpu-stat");
        // --bulk N: только массовая заливка на PostgreSQL в трех схемах (см. Bulk).
        if (BenchUtil.ArgInt(args, "--bulk") is { } bulk) return Bulk(bulk, runs);
        if (src is null || !File.Exists(src))
        {
            Console.WriteLine("Нужен --db PATH: стенд из Tests/DbGenerator (например --profile wide --count 100000 --columns 16 --fill 11).");
            return 1;
        }
        static string Cs(string db) =>
            $"Host=localhost;Port=5455;Username=postgres;Password=postgres;Database={db};Timeout=5;CommandTimeout=0";
        var csA = Cs(BenchUtil.ArgStr(args, "--pg-a") ?? "collops_a");
        var csB = Cs(BenchUtil.ArgStr(args, "--pg-b") ?? "collops_b");

        // Исходный файл не меняется: работаем на копии рядом с ним.
        var dir  = Path.GetDirectoryName(Path.GetFullPath(src))!;
        var work = Path.Combine(dir, "collops-work.db");
        var tgt  = Path.Combine(dir, "collops-target.db");
        foreach (var p in new[] { work, tgt })
            foreach (var s in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(p + s)) File.Delete(p + s);
        File.Copy(src, work);

        if (!noPg)
            foreach (var cs in new[] { csA, csB })
            {
                CreateDatabase(cs);
                Exec(cs, "DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;");
            }

        using var lite  = DatabaseManager.Open(9401, "work", work);
        using var liteT = DatabaseManager.Open(9402, "target", tgt);
        using var pgA   = noPg ? null : DatabaseManager.Open(9403, "pgA", csA, provider: "postgres");
        using var pgB   = noPg ? null : DatabaseManager.Open(9404, "pgB", csB, provider: "postgres");

        var col = lite.Constructor.GetAllCollections().First(c => c.Name == colName).Id!.Value;
        Console.WriteLine($"Коллекция «{colName}»: {lite.Constructor.CountRecords(col):N0} записей; прогонов {runs}");

        for (var run = 1; run <= runs; run++)
        {
            var dup = Measure(run, "SQLite: дубль", () => lite.Constructor.DuplicateCollectionIsolated(col));
            Measure(run, "SQLite: удаление", () => { lite.Constructor.DeleteCollectionIsolated(dup); return 0; });
            BackgroundDelete(run, "SQLite", lite.Constructor, col);

            ConstructorRepository.DeleteMark? mark = null;
            var t = Measure(run, "Перенос SQLite → SQLite", () =>
                liteT.Constructor.MoveCollectionIsolated(lite.Constructor.DbPath, col, null, sourceDbId: 9401, targetDbId: 9402,
                                                         deferSourceDelete: m => mark = m));
            Measure(run, "  исходник SQLite в фоне", () => { lite.Constructor.DeleteMarked(mark!); return 0; });
            col = Measure(run, "Перенос SQLite → SQLite (обратно)", () =>
                lite.Constructor.MoveCollectionIsolated(liteT.Constructor.DbPath, t, null, sourceDbId: 9402, targetDbId: 9401,
                                                        deferSourceDelete: m => mark = m));
            Measure(run, "  исходник SQLite в фоне", () => { liteT.Constructor.DeleteMarked(mark!); return 0; });
            if (noPg) continue;

            var a = Measure(run, "Перенос SQLite → PostgreSQL", () =>
                pgA!.Constructor.MoveCollectionIsolated(lite.Constructor.DbPath, col, null, sourceDbId: 9401, targetDbId: 9403,
                                                        deferSourceDelete: m => mark = m));
            Measure(run, "  исходник SQLite в фоне", () => { lite.Constructor.DeleteMarked(mark!); return 0; });
            var dupA = Measure(run, "PostgreSQL: дубль", () => pgA!.Constructor.DuplicateCollectionIsolated(a));
            Measure(run, "PostgreSQL: удаление", () => { pgA!.Constructor.DeleteCollectionIsolated(dupA); return 0; });
            BackgroundDelete(run, "PostgreSQL", pgA!.Constructor, a);
            var b = Measure(run, "Перенос PostgreSQL → PostgreSQL", () =>
                pgB!.Constructor.MoveCollectionIsolated(pgA!.Constructor.DbPath, a, null, sourceDbId: 9403, targetDbId: 9404,
                                                        deferSourceDelete: m => mark = m));
            Measure(run, "  исходник PostgreSQL в фоне", () => { pgA!.Constructor.DeleteMarked(mark!); return 0; });
            col = Measure(run, "Перенос PostgreSQL → SQLite", () =>
                lite.Constructor.MoveCollectionIsolated(pgB!.Constructor.DbPath, b, null, sourceDbId: 9404, targetDbId: 9401,
                                                        deferSourceDelete: m => mark = m));
            Measure(run, "  исходник PostgreSQL в фоне", () => { pgB!.Constructor.DeleteMarked(mark!); return 0; });
        }

        Console.WriteLine();
        Console.WriteLine("run\top\twall_ms\tapp_cpu_ms\tpg_cpu_ms\tpeak_rss_mb");
        foreach (var r in Rows)
            Console.WriteLine($"{r.Run}\t{r.Op}\t{r.WallMs:0}\t{r.AppCpuMs:0}\t{r.PgCpuMs:0}\t{r.PeakRssMb}");
        return 0;
    }

    // Удаление, как его теперь делает боковая панель: отметка (столько ждет человек), затем
    // удаление в фоне бережным темпом. Копия для удаления — новый дубль, его время не пишется.
    private static void BackgroundDelete(int run, string db, ConstructorRepository repo, int col)
    {
        var copy = repo.DuplicateCollectionIsolated(col);
        ConstructorRepository.DeleteMark? mark = null;
        Measure(run, $"{db}: удаление, ожидание (отметка)", () => { mark = repo.MarkCollectionForDelete(copy); return 0; });
        Measure(run, $"  {db}: удаление в фоне, бережно", () => { repo.DeleteMarked(mark!); return 0; });
    }

    // Массовая заливка на PostgreSQL (BulkAddRecords: N записей × 10 текстовых свойств) в трех
    // схемах: прежняя — внешние ключи и команда на значение; проверка целым запросом и команда на
    // значение; проверка целым запросом и одна команда на пачку (unnest, нынешний путь). База
    // collops_a пересоздается на каждый вариант.
    private static int Bulk(int records, int runs)
    {
        var cs = "Host=localhost;Port=5455;Username=postgres;Password=postgres;Database=collops_a;Timeout=5;CommandTimeout=0";
        CreateDatabase(cs);
        var variants = new (string Name, bool ForeignKeys, bool OneCommand)[]
        {
            ("внешние ключи, команда на значение", true, false),
            ("проверка целым запросом, команда на значение", false, false),
            ("проверка целым запросом, unnest", false, true),
        };
        Console.WriteLine($"Массовая заливка PostgreSQL: {records:N0} записей × 10 свойств; прогонов {runs}");
        try
        {
            for (var run = 1; run <= runs; run++)
                foreach (var (name, fk, one) in variants)
                {
                    Exec(cs, "DROP SCHEMA IF EXISTS public CASCADE; CREATE SCHEMA public;");
                    using var pg = DatabaseManager.Open(9403, "pgA", cs, provider: "postgres");
                    if (fk)
                        Exec(cs, SmartBase.Database.Migrations.Pg.StatementForeignKeysPg.DropTriggersSql + ";" +
                                 SmartBase.Database.Migrations.Pg.StatementForeignKeysPg.RestoreForeignKeysSql);
                    ConstructorRepository.PgValuesInOneCommand = one;
                    var repo = pg.Constructor;
                    var col = repo.AddCollection(new SmartBase.Core.Models.DbCollection { Name = "Заливка" }).Id!.Value;
                    var fields = Enumerable.Range(1, 10).Select(i => repo.AddField(new SmartBase.Core.Models.DbField
                        { CollectionId = col, Name = $"Свойство {i}", FieldType = "text", Position = i * 1000 }).Id!.Value).ToList();
                    var rows = Enumerable.Range(0, records).Select(r => new BulkRecordRow($"Запись {r}",
                        fields.Select((_, f) => (string?)$"значение {r} {f}").ToList()));
                    Measure(run, name, () => repo.BulkAddRecords(col, fields, rows, records, default).Count);
                }
        }
        finally { ConstructorRepository.PgValuesInOneCommand = true; }

        Console.WriteLine();
        Console.WriteLine("run\top\twall_ms\tapp_cpu_ms\tpg_cpu_ms\tpeak_rss_mb");
        foreach (var r in Rows)
            Console.WriteLine($"{r.Run}\t{r.Op}\t{r.WallMs:0}\t{r.AppCpuMs:0}\t{r.PgCpuMs:0}\t{r.PeakRssMb}");
        return 0;
    }

    private static int Measure(int run, string op, Func<int> action)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        var cpu0 = proc.TotalProcessorTime;
        var pg0  = PgCpuUs();
        long peak = 0;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            var p = Process.GetCurrentProcess();
            while (!stop.IsCancellationRequested)
            {
                p.Refresh();
                peak = Math.Max(peak, p.WorkingSet64);
                try { await Task.Delay(100, stop.Token); } catch (OperationCanceledException) { }
            }
        });
        var sw = Stopwatch.StartNew();
        var result = action();
        sw.Stop();
        stop.Cancel();
        sampler.Wait();
        proc.Refresh();
        var appCpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
        var pgCpu  = (PgCpuUs() - pg0) / 1000.0;
        Rows.Add(new Row(run, op, sw.Elapsed.TotalMilliseconds, appCpu, pgCpu, peak / 1048576));
        Console.WriteLine($"[{run}] {op}: {BenchUtil.Fmt(sw.Elapsed.TotalMilliseconds)}; ЦП программы {appCpu / 1000:0.00} с; " +
                          $"ЦП PostgreSQL {pgCpu / 1000:0.00} с; пик памяти {peak / 1048576} МБ");
        return result;
    }

    private static long PgCpuUs()
    {
        if (_pgCpuStat is null || !File.Exists(_pgCpuStat)) return 0;
        foreach (var line in File.ReadLines(_pgCpuStat))
            if (line.StartsWith("usage_usec ", StringComparison.Ordinal)) return long.Parse(line[11..]);
        return 0;
    }

    private static void CreateDatabase(string cs)
    {
        var builder = new NpgsqlConnectionStringBuilder(cs);
        var name = builder.Database!;
        builder.Database = "postgres";
        using var conn = new NpgsqlConnection(builder.ConnectionString);
        conn.Open();
        using var check = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @n", conn);
        check.Parameters.AddWithValue("n", name);
        if (check.ExecuteScalar() is null)
            using (var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", conn)) create.ExecuteNonQuery();
    }

    private static void Exec(string cs, string sql)
    {
        using var conn = new NpgsqlConnection(cs);
        conn.Open();
        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.ExecuteNonQuery();
    }
}
