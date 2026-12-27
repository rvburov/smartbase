using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SmartBase.Database.Repositories;

namespace SmartBase.Database;

public sealed partial class DatabaseManager
{
    // Только действие «Создать». Пустой файл, выбранный для подключения,
    // сам по себе не дает разрешения записывать в него схему.
    internal static void CreateSqliteFile(string path)
    {
        using (File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        var ours = true;
        try
        {
            using var db = new AppDbContext(path);
            OpenFresh(db);
            if (new FileInfo(path).Length != 0)
            {
                ours = false;
                throw new IOException("Файл изменился во время создания базы.");
            }
            db.Database.Migrate();
        }
        catch when (ours)
        {
            // Файл завели здесь же, данных в нем нет. Оставленный, он занял бы имя: создать базу
            // заново программа не даст («уже существует»), а подключить недоделанную нельзя.
            AppDbContext.ResetPool(path);
            foreach (var file in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static DatabaseManager OpenRegisteredSqlite(int dbId, string name, string path,
        int expectedBaseId, Action<string, double?>? stage)
    {
        if (!File.Exists(path)) throw new MountBlockedException("файл не найден");
        if (!NetworkPath.IsNetwork(path) && IsMarkedShared(path)) NetworkPath.ForceNetwork(path);
        var db = new AppDbContext(path);
        try
        {
            // Держим то же подключение от проверки до конца инициализации.
            // Вложенные OpenConnection и CloseConnection EF используют счетчик.
            OpenFresh(db);
            CheckRegisteredFile(db, expectedBaseId);
            var manager = new DatabaseManager(dbId, name, path, "sqlite", stage, db);
            try { db.Database.CloseConnection(); }
            catch { Workspace.Release(manager); throw; }
            return manager;
        }
        catch
        {
            db.Dispose();
            // Отказ не оставляет файл открытым. Иначе подключение к пустому или чужому файлу
            // осталось бы в пуле, и Windows не дала бы удалить или переименовать файл до выхода
            // из программы.
            AppDbContext.ResetPool(path);
            throw;
        }
    }

    private static void OpenFresh(AppDbContext db)
    {
        // Пул по тому же имени мог сохранить дескриптор прежнего файла.
        // Если сброс не удался, продолжать на таком подключении нельзя.
        SqliteGate.ClearPool((SqliteConnection)db.Database.GetDbConnection());
        db.Database.OpenConnection();
    }

    private static void CheckRegisteredFile(AppDbContext db, int expectedBaseId)
    {
        using var cmd = db.Database.GetDbConnection().CreateCommand();
        // Эти три таблицы были уже в первой схеме. У ранних баз нет db_meta.
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' " +
                          "AND name IN ('db_records','db_collections','db_fields')";
        if (Convert.ToInt32(cmd.ExecuteScalar()) != 3)
            throw new MountBlockedException("нет структуры базы SmartBase");

        if (HasTable(db, "db_meta"))
        {
            cmd.CommandText = "SELECT Value FROM db_meta WHERE Key = $key";
            cmd.Parameters.Add(new SqliteParameter("$key", ConstructorRepository.RelationBaseKey));
            if (cmd.ExecuteScalar() is { } raw)
            {
                if (!int.TryParse(Convert.ToString(raw), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    || !RelationDbResolver.IsLinkId(id))
                    throw new MountBlockedException("некорректный номер базы");
                if (expectedBaseId != 0 && id != expectedBaseId)
                    throw new MountBlockedException("по этому пути другая база");
                return;
            }
        }
        if (expectedBaseId != 0) throw new MountBlockedException("номер прежней базы не найден");
    }
}
