using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SmartBase.Database;

namespace SmartBase.Tests.Sections;

// Независимая проверка профиля wide. В нем позиции записей и свойств уникальны,
// записи идут в порядке Id, а связи указывают только внутрь коллекции. В копии
// номера новые, поэтому сравниваем позиции и значения. Два открытых чтения вместо
// загрузки миллионов значений в память или сравнения только количества строк.
internal static class WideCopyCheck
{
    internal static string Compare(string path, int source, int copy, int timeout)
    {
        using var left = new AppDbContext(path);
        using var right = new AppDbContext(path);
        left.Database.OpenConnection();
        right.Database.OpenConnection();
        DbCommand Query(AppDbContext db, int collection, string sql)
        {
            var cmd = db.Database.GetDbConnection().CreateCommand();
            cmd.CommandTimeout = timeout;
            cmd.CommandText = sql;
            var id = cmd.CreateParameter();
            id.ParameterName = "@id";
            id.Value = collection;
            cmd.Parameters.Add(id);
            return cmd;
        }

        long CompareRows(string name, string sql, string order, string? sqliteOrder = null)
        {
            // В SQLite проход по (CollectionId, Position, Id) оставляет значения
            // в порядке первичного ключа записи. При сортировке по v.RecordId
            // обе стороны хранят во временном дереве все миллионы ячеек.
            sql += " ORDER BY " + (left.IsPostgres ? order : sqliteOrder ?? order);
            using var a = Query(left, source, sql);
            using var b = Query(right, copy, sql);
            using var x = a.ExecuteReader();
            using var y = b.ExecuteReader();
            long n = 0;
            while (x.Read())
            {
                if (!y.Read()) throw new InvalidDataException($"{name} — нет строки {n + 1} в копии");
                for (int i = 0; i < x.FieldCount; i++)
                    if (!Equals(x.GetValue(i), y.GetValue(i)))
                        throw new InvalidDataException($"{name} — расхождение в строке {n + 1}, {x.GetName(i)}");
                n++;
            }
            if (y.Read()) throw new InvalidDataException($"{name} — лишняя строка в копии");
            return n;
        }

        var fields = CompareRows("Свойства", """
            SELECT Position, Name, FieldType FROM db_fields WHERE CollectionId = @id
            """, "Position, Id");
        var rows = CompareRows("Записи", """
            SELECT Position, Title, StartDt, EndDt, AllDay, Color
            FROM db_records WHERE CollectionId = @id
            """, "Id", "Position, Id");
        // После вставки статистика PostgreSQL может еще не знать о новой
        // коллекции. Тогда для каждой ячейки просматривается список полей.
        // Соединяем по уникальному Id, принадлежность проверяем в проекции.
        // У чужой или отсутствующей записи позиция остается NULL.
        var values = CompareRows("Значения", """
            SELECT r.Position, CASE WHEN f.CollectionId = @id THEN f.Position END AS FieldPos, v.Value
            FROM db_field_values v JOIN db_records r ON r.Id = v.RecordId
            LEFT JOIN db_fields f ON f.Id = v.FieldId
            WHERE r.CollectionId = @id
            """, "v.RecordId, v.FieldId", "r.Position, r.Id, v.FieldId");
        var events = CompareRows("Даты", """
            SELECT CASE WHEN r.CollectionId = @id THEN r.Position END AS RecordPos,
                   CASE WHEN f.CollectionId = @id THEN f.Position END AS FieldPos,
                   c.StartIso, c.EndIso, c.AllDay
            FROM calendar_index c LEFT JOIN db_records r ON r.Id = c.RecordId
            LEFT JOIN db_fields f ON f.Id = c.FieldId
            WHERE c.CollectionId = @id
            """, "c.RecordId, c.FieldId", "c.AllDay, c.EndIso, c.StartIso, c.RecordId, c.FieldId");
        var links = CompareRows("Связи", """
            SELECT r.Position, CASE WHEN f.CollectionId = @id THEN f.Position END AS FieldPos,
                   CASE WHEN t.CollectionId = @id THEN t.Position END AS TargetPos,
                   l.TargetDbId, l.Position AS LinkPos
            FROM db_record_links l JOIN db_records r ON r.Id = l.FromRecordId
            LEFT JOIN db_fields f ON f.Id = l.FieldId
            LEFT JOIN db_records t ON t.Id = l.ToRecordId
            WHERE r.CollectionId = @id
            """, "l.FromRecordId, l.FieldId, l.Position, l.ToRecordId", "r.Position, r.Id, l.FieldId, l.Position, l.ToRecordId");
        return string.Create(CultureInfo.InvariantCulture,
            $"records={rows} fields={fields} values={values} dates={events} links={links}");
    }
}
