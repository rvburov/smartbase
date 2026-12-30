using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    // При переносе это последнее подтверждение в приемнике перед удалением источника.
    // Обычный NORMAL в WAL или выключенный synchronous_commit допускают потерю уже
    // подтвержденной записи при отключении питания. Усиливаем только публикацию,
    // не промежуточные пакеты. Для SQLite режим задается ДО начала транзакции
    // на выделенном контексте приемника, который закроется после переноса.
    private static void PrepareMoveFile(AppDbContext target)
    {
        if (target.IsPostgres) return;
        if (target.Database.GetDbConnection().State != System.Data.ConnectionState.Open)
            target.Database.OpenConnection();
        target.Database.ExecuteSqlRaw("PRAGMA main.synchronous=FULL;");
    }

    private static void RequireMoveCommit(AppDbContext target)
    {
        if (target.IsPostgres)
            target.Database.ExecuteSqlRaw("SET LOCAL synchronous_commit = on;");
    }

    private static AppDbContext OpenTransferSource(string path, int sourceDbId)
    {
        if (PgConnectionInfo.IsPostgresConnectionString(path) || !NetworkPath.IsKnownNetwork(path))
            return new AppDbContext(path);
        if (sourceDbId <= 0 && NetworkPath.IsNetwork(path))
            throw new IOException("Не удалось подтвердить номер общей базы перед переносом.");
        return new AppDbContext(path) { ExpectedBaseId = sourceDbId };
    }

    // Только прямой синхронный вызов разрешает компенсацию не начавшегося удаления.
    // В окне копия после фиксации всегда остается у пользователей.
    private long? _publishedVersion;
    private string? _publishedToken;

    private void WatchPublishedCopy(bool synchronous)
    {
        if (!synchronous) return;
        if (!db.IsPostgres)
        {
            // PRAGMA data_version сравним только на одном открытом подключении.
            // Оставляем его открытым до выхода из операции. Даже изменение другой
            // коллекции делает компенсацию небезопасной.
            if (db.Database.GetDbConnection().State != System.Data.ConnectionState.Open)
                db.Database.OpenConnection();
            _publishedVersion = ReadExternalWriteVersion();
            return;
        }
        // Публикация на сервере и одноразовое разрешение отката фиксируются вместе.
        // Первая же правка в приемнике сбрасывает разрешение в своей транзакции.
        var token = Guid.NewGuid().ToString("N");
        if (db.Database.ExecuteSqlInterpolated($"""
                UPDATE db_meta SET value = {token} WHERE key IN ('move.revision','move.undo')
                """) == 2)
            _publishedToken = token;
    }

    private void ReleasePublishedCopy()
    {
        if (_publishedToken is not { } token) return;
        try
        {
            db.Database.ExecuteSqlInterpolated($"""
                UPDATE db_meta SET value = '' WHERE key = 'move.undo' AND value = {token}
                """);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Лишняя метка безопасна. Сама по себе она не запускает удаление,
            // а следующее изменение сбросит ее.
            Serilog.Log.Warning("Отметка переноса останется до следующей записи. Ошибка {Type}",
                ex.GetType().Name);
        }
    }

    private bool UndoUnchangedCopy(int id, bool group)
    {
        PendingCopy? mark = null;
        try
        {
            if (!db.IsPostgres && db.Database.GetDbConnection().State != System.Data.ConnectionState.Open)
                return false;
            using (var tx = db.Database.BeginTransaction())
            {
                if (db.IsPostgres)
                {
                    if (_publishedToken is not { } token || !MoveSourceGuard.HasWriteGuards(db)
                        || db.Database.ExecuteSqlInterpolated($"""
                            UPDATE db_meta SET value = '' WHERE key = 'move.undo' AND value = {token}
                            """) != 1) return false;
                }
                else if (_publishedVersion is not long before || before != ReadExternalWriteVersion())
                    return false;

                // Без промежутка для новой правки между проверкой и скрытием.
                mark = BeginPending(db, group ? PendingKind.MovedGroup : PendingKind.MovedCollection, id);
                tx.Commit();
            }
            if (group) DeleteGroupData(id, null, null, false, null, false, gentle: true, beat: mark);
            else DeleteCollectionData(id, null, null, false, null, false, gentle: true, beat: mark);
            DropPending(db, mark);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (mark is not null) ActivePending.TryRemove(mark.Key, out _);
            Serilog.Log.Warning("Не удалось подтвердить откат переноса. Ошибка {Type}", ex.GetType().Name);
            return false;
        }
    }

    // До подтверждения приемника у источника нет маркера удаления. Его защищает транзакция:
    // SQLite резервирует запись как и прежде, PostgreSQL исключает правки только переносимых
    // коллекций. При пропадании клиента замки снимаются автоматически. После копирования
    // сохраняем маркер в этой же транзакции, без промежутка для записи между ней и маркером.
    private sealed class MoveSourceGuard : IDisposable
    {
        public AppDbContext Context { get; }
        public string Path => Context.DbPath;
        private readonly IDbContextTransaction _transaction;
        public bool AttemptedCommit { get; private set; }
        public bool Confirmed { get; private set; }

        public MoveSourceGuard(string path, int sourceDbId, int id, bool group,
            IReadOnlyCollection<int>? expected = null)
        {
            Context = OpenTransferSource(path, sourceDbId);
            try
            {
                Context.ApplyBulkPerformancePragmas();
                _transaction = Context.Database.BeginTransaction();
                if (Context.IsPostgres)
                {
                    // Ноль переключает обработчики команд с обычного быстрого пути на
                    // проверку номеров коллекций. -1 фиксирует дерево на время переноса группы.
                    Lock(0);
                    // Старую базу без обработчиков записи нельзя считать защищенной.
                    if (!HasWriteGuards(Context))
                        throw new InvalidOperationException("Для безопасного переноса обновите структуру исходной базы.");
                    if (group) Lock(-1);
                    var source = new ConstructorRepository(Context);
                    if (group)
                        foreach (var collection in source.CollectionIdsInGroup(id)) Lock(collection);
                    else Lock(id);
                }
                var repo = new ConstructorRepository(Context);
                if (group)
                {
                    // С момента подтверждения и проверки прав сосед мог
                    // добавить в ветку еще одну коллекцию. Теперь дерево
                    // защищено вплоть до установки маркера удаления.
                    var ids = repo.CollectionIdsInGroup(id);
                    if (expected is not null && !ids.ToHashSet().SetEquals(expected))
                        throw new DbUpdateConcurrencyException("Состав группы изменился. Повторите перенос.");
                    foreach (var collection in ids)
                        repo.RequireEditableCollection(collection);
                }
                else repo.RequireEditableCollection(id);
            }
            catch
            {
                Context.Dispose();
                throw;
            }
        }

        // Имя триггера уникально только внутри таблицы. Одного общего числа
        // недостаточно при частично восстановленной схеме. Проверяем на тех
        // же таблицах, которые будут меняться, событие AFTER STATEMENT (биты
        // pg_trigger.tgtype) и имена таблиц перехода из JournalScopePg.
        public static bool HasWriteGuards(AppDbContext context) =>
            context.Database.SqlQueryRaw<bool>("""
                SELECT count(*) = 39 AS "Value"
                FROM pg_trigger t JOIN pg_class r ON r.oid = t.tgrelid
                WHERE t.tgfoid = to_regprocedure('sb_move_guard()')
                  AND t.tgenabled IN ('O', 'A') AND t.tgqual IS NULL AND pg_table_is_visible(r.oid)
                  AND r.relname IN (
                    'db_groups', 'db_collections', 'db_fields', 'db_records', 'db_field_values',
                    'db_record_links', 'calendar_index', 'ui_col_widths', 'ui_row_heights',
                    'ui_collection_settings', 'column_meta', 'record_display', 'cell_style')
                  AND ((t.tgname = 'sb_move_insert' AND t.tgtype = 4 AND t.tgnewtable = 'new_rows')
                    OR (t.tgname = 'sb_move_delete' AND t.tgtype = 8 AND t.tgoldtable = 'old_rows')
                    OR (t.tgname = 'sb_move_update' AND t.tgtype = 16
                        AND t.tgoldtable = 'old_rows' AND t.tgnewtable = 'new_rows'))
                """).Single();

        private void Lock(int id)
        {
            var taken = Context.Database.SqlQuery<bool>(
                $"""SELECT pg_try_advisory_xact_lock(1396854093, {id}) AS "Value" """).Single();
            if (!taken)
                throw new InvalidOperationException("В исходной базе идет запись. Повторите перенос после ее завершения.");
        }

        public void Commit()
        {
            AttemptedCommit = true;
            _transaction.Commit();
            Confirmed = true;
        }

        public void Dispose()
        {
            try { _transaction.Dispose(); }
            finally { Context.Dispose(); }
        }
    }
}
