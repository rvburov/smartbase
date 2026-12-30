using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartBase.Core.Models;

namespace SmartBase.Database.Repositories;

public partial class ConstructorRepository
{
    // Только в настройках этого экземпляра программы. В общей базе чужой компьютер может
    // открыть другой набор баз или не иметь прав на часть тех же свойств.
    internal sealed class RelationRecovery(string? previous)
    {
        public const string Setting = "autoRelationCheckpoint1";
        internal string? Next { get; set; }
        internal string? Previous => previous;
    }

    private sealed record JournalHead(int Database, long Id, string Stamp, string? Unlogged);
    private sealed record PositionInGraph(string Schema, JournalHead[] Heads);

    // Состояние одного окна, используется последовательно фоновой очередью.
    // Для одиночной связи отсутствие ребра означает «нет совпадений» только
    // после успешного подбора. После конфликта это может быть и «несколько».
    internal sealed class AutoRefreshSession
    {
        internal HashSet<(int Database, int? Field, string? Config)> Checked = [];
    }

    internal static Func<CancellationToken, IReadOnlyList<RelationAutoApplyResult>> CaptureWindowRefresh(
        IReadOnlyList<ConstructorRepository> repositories, IReadOnlyList<RelationDataChange> changes,
        RelationRecovery? recovery, AutoRefreshSession? session = null, bool refreshAll = true)
    {
        var descriptors = repositories.GroupBy(r => r.DbPath, StringComparer.Ordinal).Select(g => g.First())
            .Select(r => new AutoConnection(r.MountedBaseId, r.DbPath, r.Permissions)).ToArray();
        var saved = changes.ToArray();
        return ct =>
        {
            if (recovery is not null) recovery.Next = null;
            var results = RefreshAutoRelationGraph(descriptors, saved, refreshAll, true, ct, recovery, session);
            if (recovery is not null && (ct.IsCancellationRequested || results.Any(r => !r.Applied)))
                recovery.Next = null;
            return results;
        };
    }

    // Границу берем ДО обработки. Запись, пришедшая во время подбора, попадет в следующий
    // проход даже при аварийном закрытии окна сразу после сохранения настроек. На чистом
    // повторном открытии читаем лишь последнюю строку журнала по первичному ключу.
    private static bool CanReplayJournal(RelationRecovery state, IReadOnlyList<AutoConnection> connections,
        IReadOnlyList<AutoRefreshNode> nodes, Func<AutoConnection, ConstructorRepository> open,
        List<RelationDataChange> changes, CancellationToken ct)
    {
        if (connections.Any(c => c.DbId <= 0) || connections.Select(c => c.DbId).Distinct().Count() != connections.Count)
            return false;
        var ids = connections.ToDictionary(c => c.Path, c => c.DbId, StringComparer.Ordinal);
        var schema = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            nodes.Select(n => new { Base = ids[n.Owner.DbPath], n.Field.CollectionId, n.Field.Id, n.Field.ConfigJson })
                .OrderBy(n => n.Base).ThenBy(n => n.Id))));
        PositionInGraph? old = null;
        if (!string.IsNullOrEmpty(state.Previous))
        {
            try { old = JsonSerializer.Deserialize<PositionInGraph>(state.Previous); }
            catch (JsonException) { /* утраченная отметка означает общий пересчет */ }
        }
        var ordered = connections.OrderBy(c => c.DbId).ToArray();
        var compatible = old?.Schema == schema && old.Heads is not null && old.Heads.All(h => h is not null)
            && old.Heads.Select(h => h.Database).SequenceEqual(ordered.Select(c => c.DbId));
        var heads = new List<JournalHead>();
        var stable = true;
        foreach (var c in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var ctx = open(c).AutoContext;
            var log = ctx.ChangeLog.AsNoTracking();
            var latest = log.OrderByDescending(e => e.Id).Select(e => new { e.Id, e.Ts }).FirstOrDefault();
            var unlogged = ctx.DbMeta.AsNoTracking().Where(m => m.Key == ChangeScope.UnloggedKey)
                .Select(m => m.Value).FirstOrDefault();
            var head = new JournalHead(c.DbId, latest?.Id ?? 0, latest?.Ts ?? "", unlogged);
            // Сначала верхний номер, затем писатели, потом хвост в СВЕЖЕМ снимке.
            // Если ранее выданный номер зафиксирован между двумя первыми запросами,
            // он уже попадет в хвост. С RepeatableRead он мог остаться невидимым.
            // Если писатель еще работает, не подтверждаем границу. При чистке
            // между запросами несовпадение числа строк расширит область сверки.
            if (ctx.IsPostgres && ctx.Database.SqlQueryRaw<bool>(
                "SELECT " + ChangePoller.PgJournalWriter + " AS \"Value\"").Single())
                stable = false;
            var prior = compatible ? old!.Heads![heads.Count] : null;
            heads.Add(head);
            if (prior is null || prior == head) continue;
            // При замене базы, чистке, слишком большом хвосте или пропуске номера используем
            // безопасную область только этой базы. Остальные правила от этого не зависят.
            // После рабочего дня могут накопиться тысячи точечных изменений
            // даже в соседней коллекции. Читаем только область записи по порядку
            // первичного ключа, без списка всех строк журнала в памяти.
            const int maxReplay = 32_768;
            void AllInBase() => changes.Add(new(c.Path, c.DbId, RelationDataChange.AnyCollection));
            if (prior.Unlogged != unlogged && prior.Id >= head.Id &&
                ChangeScope.ReadUndo(prior.Unlogged, unlogged, head.Id, head.Stamp) is { } undo &&
                (prior.Id == head.Id && prior.Stamp == head.Stamp || prior.Id > head.Id && undo.ReplacesCursor(prior.Id, prior.Stamp)))
            {
                changes.AddRange(undo.ToChanges(c.Path, c.DbId));
                continue;
            }
            var different = prior.Unlogged != unlogged;
            if (different && ChangeScope.ReadFieldChunk(prior.Unlogged, unlogged) is { } chunk)
            {
                changes.AddRange(chunk.ToChanges(c.Path, c.DbId));
                if (prior.Id == head.Id && prior.Stamp == head.Stamp) continue;
                different = false; // Обычные записи журнала проверяем независимо.
            }
            if (different || prior.Id < 0 || prior.Id >= head.Id || head.Id - prior.Id > maxReplay)
            {
                AllInBase();
                continue;
            }
            if (prior.Id > 0 && !log.Any(e => e.Id == prior.Id && e.Ts == prior.Stamp))
            {
                // Одна новая буква может заменить прежнюю последнюю строку.
                // Если вместо нее осталась строка с другим временем, была
                // подмена истории. Не доверяем одному номеру записи.
                var only = head.Id == prior.Id + 1 ? log.Where(e => e.Id >= prior.Id).OrderBy(e => e.Id)
                    .Select(e => new { e.Id, e.Ts, e.Action, e.TargetType, e.ScopeJson }).FirstOrDefault() : null;
                if (only is { Action: "update", TargetType: "record" } && only.Id == head.Id && only.Ts == head.Stamp &&
                    ChangeScope.Decode(only.ScopeJson) is { } replaced && replaced.ReplacesCursor(prior.Id, prior.Stamp))
                    changes.AddRange(replaced.ToChanges(c.Path, c.DbId));
                else AllInBase();
                continue;
            }
            var tail = log.Where(e => e.Id > prior.Id && e.Id <= head.Id).OrderBy(e => e.Id)
                .Select(e => new { e.Id, e.Action, e.ScopeJson });
            var byField = new Dictionary<(int Collection, int? Field), RelationDataChange>();
            var last = prior.Id;
            foreach (var e in tail)
            {
                ct.ThrowIfCancellationRequested();
                if (e.Id != last + 1) break;
                if (e.Action != "export")
                {
                    if (ChangeScope.Decode(e.ScopeJson) is not { } scope) break;
                    foreach (var change in scope.ToChanges(c.Path, c.DbId))
                    {
                        var key = (change.CollectionId, change.ChangedFieldId);
                        byField[key] = byField.TryGetValue(key, out var existing) ? existing.Merge(change) : change;
                    }
                }
                last = e.Id;
            }
            // Пробел, неизвестный формат и чистка между двумя SELECT одинаково
            // требуют сверки. Не подтверждаем выборочный результат по обрывку.
            if (last != head.Id) AllInBase();
            else changes.AddRange(byField.Values);
        }
        if (stable) state.Next = JsonSerializer.Serialize(new PositionInGraph(schema, [.. heads]));
        return compatible;
    }
}
