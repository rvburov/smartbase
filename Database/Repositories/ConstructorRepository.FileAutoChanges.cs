using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace SmartBase.Database.Repositories;

/// <summary>Сохраненный запрос: только адрес, id и потокобезопасный кеш прав; общего DbContext нет.</summary>
public sealed record FileAutoWork(string DbPath, int FieldId, int? RecordId, PermissionService? Permissions)
{
    internal int[]? Batch { get; init; }
    internal int[]? Selected => Batch ?? (RecordId is int id ? [id] : null);
}

// В одной транзакции и в очереди окна одинаковая граница порции. После 128 правок
// прежний код забывал номера и повторно подбирал файлы для всей коллекции, даже
// если остальные записи с измененными именами файлов никто не редактировал.
internal sealed class FileAutoBatch
{
    private readonly Dictionary<(string Path, int Field, PermissionService? Access), Selection> _groups = [];

    private sealed class Selection(FileAutoWork first)
    {
        private readonly HashSet<int> _rows = [];
        private readonly List<FileAutoWork> _pages = [];
        private bool _all;

        public void Add(FileAutoWork work)
        {
            if (_all) return;
            if (work.Batch is { } batch)
            {
                foreach (var id in batch) AddRow(id);
            }
            else if (work.RecordId is int id) AddRow(id);
            else
            {
                _all = true;
                _rows.Clear();
                _pages.Clear();
                _pages.Add(work);
            }
        }

        private void AddRow(int id)
        {
            _rows.Add(id);
            if (_rows.Count < ChangeScope.Limit) return;
            _pages.Add(CurrentPage());
            _rows.Clear();
        }

        private FileAutoWork CurrentPage() => first with
        {
            RecordId = _rows.Count == 1 ? _rows.First() : null,
            Batch = _rows.Count == 1 ? null : [.. _rows],
        };

        public IEnumerable<FileAutoWork> Pages()
        {
            foreach (var page in _pages) yield return page;
            if (_rows.Count > 0) yield return CurrentPage();
        }
    }

    public bool Any => _groups.Count > 0;
    public void Clear() => _groups.Clear();

    public void Add(FileAutoWork work)
    {
        var key = (work.DbPath, work.FieldId, work.Permissions);
        if (!_groups.TryGetValue(key, out var selected)) _groups[key] = selected = new(work);
        selected.Add(work);
    }

    // Для отката вложенной команды достаточно ссылок на неизменяемые полные
    // порции и снимка последней. Само создание точки отката группу не делит.
    public FileAutoWork[] Snapshot() => _groups.Values.SelectMany(s => s.Pages()).ToArray();

    public FileAutoWork[] Take()
    {
        var pages = Snapshot();
        Clear();
        return pages;
    }
}

public partial class ConstructorRepository
{
    public static event Action<FileAutoWork>? FileAutoWorkRequested;
    public static event Func<string, bool>? FileAutoWorkSupported;
    private static readonly ConditionalWeakTable<AppDbContext, FileAutoBatch> PendingFiles = new();

    private bool CanQueueFileWork() => FileAutoWorkRequested is not null &&
        (FileAutoWorkSupported is not { } supported || supported.GetInvocationList().Cast<Func<string, bool>>()
            .Any(accepts => InvokePublicWriteCallback(() => accepts(DbPath))));

    private void QueueAutoFileWork(FileAutoWork work)
    {
        if (db.Database.CurrentTransaction is not null) PendingFiles.GetValue(db, _ => new()).Add(work);
        else PublishFileWork(work);
    }

    private static void PublishFileWork(FileAutoWork work)
    {
        try { FileAutoWorkRequested?.Invoke(work); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Serilog.Log.Warning("Не удалось поставить обновление файлов в очередь; прежние привязки сохранены"); }
    }

    internal static void FileAutoTransactionStarted(AppDbContext context)
    {
        if (PendingFiles.TryGetValue(context, out var pending)) pending.Clear();
    }

    internal static void FileAutoTransactionCommitted(AppDbContext context)
    {
        SqliteGate.ReleaseConnectionAdmission(context.Database.GetDbConnection());
        if (!PendingFiles.TryGetValue(context, out var pending)) return;
        foreach (var item in pending.Take()) PublishFileWork(item);
    }

    /// <summary>Вызывается планировщиком в фоне. Все чтения и запись — на своем контексте.</summary>
    public static FileAutoResolveResult ExecuteFileAutoWork(FileAutoWork work, CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var context = NewIntegrityContext(work.DbPath, writable: true);
            if (!context.IsPostgres && NetworkPath.IsKnownNetwork(work.DbPath))
            {
                // Очередь может пережить замену каталога. Не считываем номер из
                // текущего файла как эталон, используем прежнее подключение.
                if (work.Permissions?.ExpectedBaseId is not > 0) return FileAutoResolveResult.Unavailable;
                context.ExpectedBaseId = work.Permissions.ExpectedBaseId;
            }
            return new ConstructorRepository(context) { Permissions = work.Permissions }
                .ResolveAutoFileFieldCore(work.FieldId, null, ct, refresh: false, records: work.Selected);
        }
        catch (OperationCanceledException) { return FileAutoResolveResult.Cancelled; }
        catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or UnauthorizedAccessException)
        { return FileAutoResolveResult.Unavailable; }
    }
}
