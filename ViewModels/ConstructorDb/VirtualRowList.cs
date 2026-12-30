using System.Collections;
using System.Collections.Specialized;
using Avalonia.Threading;
using Serilog;
using SmartBase.Core.Models;
using SmartBase.Database.Repositories;
using SmartBase.Logging;

namespace SmartBase.ViewModels.ConstructorDb;

/// <summary>
/// Виртуальная коллекция строк таблицы с LRU-кешем страниц. Сетка обращается к строкам по
/// индексу, данные грузятся из базы постранично в фоне: в памяти не более <c>_maxPages</c> ×
/// <see cref="PageSize"/> строк, предел страниц — от ширины ОКНА КОЛОНОК (см. <see cref="RowPaging.MaxPages"/>).
///
/// Источник строк — <see cref="RowSource"/>: порядок таблицы (keyset и смещение по индексу
/// коллекции), сортировка по индексу значений поля (голова непустых значений плюс хвост без
/// значения) или готовый список id (фильтр, типизированная сортировка) — см. drawn-grid.md, этап 1.
///
/// Значения ячеек читаются только для окна колонок (<see cref="SetFieldWindow"/>); при прокрутке
/// вбок недостающие поля видимых страниц дочитываются на месте (<see cref="TableRowVm.MergeValues"/>).
/// <see cref="EnsureRange"/> заводит страницы видимого окна, дочитку и одну упреждающую страницу
/// в сторону прокрутки. Число строк может быть оценкой (снимок без COUNT) — оно уточняется краем
/// прочитанных страниц и точным счетом (<see cref="SetCount"/>).
/// </summary>
internal sealed class VirtualRowList : IList<TableRowVm>, IList, INotifyCollectionChanged
{
    private const int PageSize = RowPaging.PageSize;
    // До какой глубины смещение в голове сортировки пробуется без ее длины (скан индекса до этой
    // глубины дешевле ожидания счета).
    private const int ShallowSkip = 2_000;

    /// <summary>До скольких строк выделение диапазона читается СИНХРОННО, без фона
    /// из готового кеша. При промахе <c>TableView.CellSelection</c> читает
    /// диапазон в фоне, даже если он небольшой.</summary>
    internal const int SyncRangeRows = RowPaging.SyncRangeRows;

    private int _maxPages;

    private readonly ConstructorRepository _repo;
    private readonly Task _priorEdits = Task.CompletedTask;
    private readonly int                   _collectionId;
    private List<DbField>                  _fields;          // меняется SetFields (свойство создано, удалено, сменило тип)
    private bool _hasDerived;
    private bool _directCaptions;
    private readonly bool                  _excludeHidden;   // исключать скрытые записи (окно «Отображение записей»)
    private readonly RowSource             _source;
    private readonly IReadOnlyList<int>?   _recordIds;       // режим списка id
    private readonly SortedRowSource?      _sorted;          // режим сортировки по индексу

    private readonly Dictionary<int, TableRowVm[]> _pages = [];
    // Стили имеют тот же срок жизни, что и строки. Нельзя накапливать их с каждой
    // прокрученной страницей: в коллекции могут быть оформлены миллионы записей.
    private readonly Dictionary<int, RowStyle> _styles = [];
    internal RowStyle StyleOf(int id) => _styles.GetValueOrDefault(id);

    private void ForgetPageData(IEnumerable<TableRowVm> rows)
    {
        foreach (var row in rows)
        {
            _styles.Remove(row.RecordId);
            _relLinks?.ForgetRecord(row.RecordId);
        }
    }

    private void RememberStyles(IEnumerable<int> ids, Dictionary<int, RowStyle> styles)
    {
        foreach (var id in ids)
            if (styles.TryGetValue(id, out var style)) _styles[id] = style;
            else _styles.Remove(id);
    }
    private readonly LinkedList<int> _lru = new();
    // page → курсор последней/первой строки страницы: keyset-загрузка соседних страниц при
    // последовательной прокрутке (конец предыдущей → вперед; начало следующей → назад). Живут и
    // для вытесненных страниц — курсоры дешевы и ускоряют прокрутку по глубине.
    private readonly Dictionary<int, PageCursor> _pageEnd   = [];
    private readonly Dictionary<int, PageCursor> _pageStart = [];
    // page → поля, значения которых у страницы есть (null — все поля коллекции).
    private readonly Dictionary<int, int[]?> _pageFields = [];
    // Страницы, ожидающие отложенного заполнения (показывают «Загрузка…»).
    private readonly HashSet<int> _pending = [];
    // Прыжок вглубь нередко открывает две страницы и буфер. Только первая
    // ищет смещение по индексу. Соседи ждут ее курсора без подключения к базе.
    private readonly Dictionary<int, TaskCompletionSource> _seeking = [];
    private long _dragUntil;
    internal int DeepPageReads { get; private set; }
    internal int PageRetries { get; private set; }
    // У страницы одна дочитка. Следующая берет уже актуальное окно колонок.
    private readonly HashSet<int> _topping = [];
    private readonly Dictionary<int, CancellationTokenSource> _pageWork = [];
    private IReadOnlyDictionary<int, string>? _sharedSchema;
    private int[] _allFieldIds;
    // Поколение кеша: растет при Reset; фоновые загрузки со старым поколением отбрасываются.
    private int _generation;
    private int _firstPage, _lastPage = -1;
    internal void StopLoading()
    {
        FinishOpening(false);
        _generation++;
        _dragUntil = 0;
        foreach (var work in _pageWork.Values) _ = CancelWorkAsync(work);
        _pageWork.Clear();
        foreach (var signal in _seeking.Values) signal.TrySetResult();
        _seeking.Clear();
    }

    private CancellationToken PageToken(int page)
    {
        if (!_pageWork.TryGetValue(page, out var work)) _pageWork[page] = work = new();
        return work.Token;
    }

    private void CancelPageWork(int page)
    {
        FinishSeek(page);
        if (!_pageWork.Remove(page, out var work)) return;
        _ = CancelWorkAsync(work);
    }

    // Запрос на отмену отмечается сразу. Обращение к серверу за отменой
    // не должно занимать поток окна при перетаскивании полосы прокрутки.
    private static async Task CancelWorkAsync(CancellationTokenSource work)
    {
        try { await work.CancelAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Log.Debug("Не удалось прервать чтение страницы, ее ответ будет отброшен ({Error})", ex.GetType().Name); }
        finally { work.Dispose(); }
    }
    private bool SamePage(int gen, int page, TableRowVm owner) => gen == _generation
        && _pages.TryGetValue(page, out var rows) && rows.Length > 0 && ReferenceEquals(rows[0], owner);
    // Ограничитель параллельных фоновых чтений (защита от всплеска при быстром драге скролла).
    // Смена вида одной общей базы не должна обходить лимит, когда драйвер еще держит
    // старые чтения. У новой базы после переподключения свой репозиторий и свои места.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ConstructorRepository, SemaphoreSlim>
        SharedPageReaders = new();
    private readonly SemaphoreSlim _loadGate;

    private int  _dataCount;        // меняется при структурном обновлении и уточнении счетчика
    private bool _countIsEstimate;  // число строк — оценка: край уточняется прочитанными страницами

    // Окно колонок: id полей, значения которых читаются со страницей (null — все).
    private int[]? _window;
    private int    _lastFirstRow = -1;   // прошлое видимое окно — направление упреждающей подгрузки

    // Сортировка по индексу: длина головы (записей с непустым значением) и ее фоновый счет.
    private int?       _headCount;
    private Task<int>? _headCountTask;

    // Кеш связей-relation (батч-префетч видимой страницы вместо N точечных GetLinks) и id полей-связей
    // коллекции. null-кеш → префетч выключен (ячейки читают связи сами).
    private readonly RelationLinksCache? _relLinks;
    private int[] _relationFieldIds;

    // Курсор keyset: в порядке таблицы и в хвосте сортировки — (Position, Id); в голове сортировки —
    // (Value, Id) по индексу значений.
    private readonly record struct PageCursor(string? Value, int Pos, int Id, bool Tail);

    // Постоянный экземпляр add-row — сравнивается по ссылке при ScrollIntoView.
    public TableRowVm AddRowItem { get; } = TableRowVm.AddRow();

    public int Count => _dataCount + 1;  // +1 под add-row в конце

    /// <summary>Число записей без строки «+».</summary>
    public int DataCount => _dataCount;

    /// <summary>Число записей пока оценочное (уточняется в фоне).</summary>
    public bool CountIsEstimate => _countIsEstimate;

    /// <summary>Источник строк, по которому листается список.</summary>
    public RowSource Source => _source;

    /// <summary>Длина головы сортированного вида, если уже известна.</summary>
    public int? HeadCount => _headCount;

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    /// <summary>Пользователь отредактировал ячейку какой-то строки прямо в таблице (аргумент — RecordId).
    /// Ретранслируется из <see cref="TableRowVm.Edited"/> всех строк списка — для живой синхронизации
    /// открытой панели «Страница записи».</summary>
    public event EventHandler<int>? RecordEdited;

    // Подписать строку: ее правки (из сеттера ячейки) ретранслируем наружу как RecordEdited.
    // Заглушки «Загрузка…» тоже подписываем — после Fill это тот же экземпляр, подписка сохраняется.
    private TableRowVm Track(TableRowVm row)
    {
        if (_sharedSchema is not null) row.SetSharedSchema(_collectionId, _sharedSchema);
        row.Edited += (_, rid) =>
        {
            // Строку сейчас перечитывает фон, и его ответ снят до этой правки: без нового чтения он
            // вернул бы на экран прежнее значение.
            if (_recordRequests.ContainsKey(rid)) _ = RefreshRecordAsync(rid, row);
            RecordEdited?.Invoke(this, rid);
        };
        return row;
    }

    /// <param name="recordIds">Готовый список id (фильтр/сортировка) — то же, что <see cref="IdListRowSource"/>.</param>
    /// <param name="knownCount">Число записей из снимка открытия (посчитано в фоне); без него — из базы.</param>
    /// <param name="source">Источник строк; null — порядок таблицы или список <paramref name="recordIds"/>.</param>
    /// <param name="countIsEstimate"><paramref name="knownCount"/> — оценка, край уточняется страницами и <see cref="SetCount"/>.</param>
    public VirtualRowList(ConstructorRepository repo, int collectionId, List<DbField> fields,
                          bool excludeHidden = false, IReadOnlyList<int>? recordIds = null,
                          RelationLinksCache? relLinks = null, int? knownCount = null,
                          RowSource? source = null, bool countIsEstimate = false)
    {
        _repo          = repo;
        _collectionId  = collectionId;
        _fields        = fields;
        _allFieldIds   = FieldIds(fields);
        _hasDerived    = HasDerivedFields(fields);
        _directCaptions = DirectCaptions(fields);
        _loadGate = repo.UsesSharedCellQueue ? SharedPageReaders.GetValue(repo, static _ => new(4, 4)) : new(4, 4);
        if (repo.UsesQueuedCellEdits)
        {
            _sharedSchema = FieldTypes(fields);
            // Быстрый возврат к таблице без фильтра обходит планирование запроса.
            // Разметка готова сразу, запрос страницы видит завершение прежней правки.
            _priorEdits = SharedCellEdits.BeforeRead(repo, collectionId);
        }
        _excludeHidden = excludeHidden;
        _source        = source ?? (recordIds is not null ? new IdListRowSource(recordIds) : RowSource.Plain);
        _recordIds     = (_source as IdListRowSource)?.Ids;
        _sorted        = _source as SortedRowSource;
        _relLinks      = relLinks;
        _relationFieldIds = fields.Where(f => f.FieldType == "relation" && f.Id is not null)
                                  .Select(f => f.Id!.Value).ToArray();
        _maxPages      = RowPaging.MaxPages(fields.Count);
        // Режим списка id: длина списка. Иначе — из снимка открытия коллекции, а без него — из базы.
        _dataCount       = _recordIds?.Count ?? knownCount ?? repo.CountRecords(collectionId, excludeHidden);
        _countIsEstimate = _recordIds is null && knownCount is not null && countIsEstimate;
    }

    private static Dictionary<int, string> FieldTypes(IEnumerable<DbField> fields) =>
        fields.Where(f => f.Id.HasValue).ToDictionary(f => f.Id!.Value, f => f.FieldType);

    private static int[] FieldIds(IEnumerable<DbField> fields) =>
        fields.Where(f => f.Id.HasValue).Select(f => f.Id!.Value).Order().ToArray();

    // Снимок таблицы уже содержит типы всех ее полей. Без снимка
    // (например, у отдельной проверки списка) оставляем проверку в базе.
    private static bool DirectCaptions(List<DbField> fields) => fields.All(f => f.FieldType != "relation"
        || RelationConfig.FromConfig(f.ConfigJson) is
            { Auto: null, HasCondition: false, DisplayField: RelationConfig.TitleField });

    private static bool HasDerivedFields(List<DbField> fields) =>
        fields.Count == 0 || fields.Any(f => f.FieldType is "lookup" or "rollup" or "date_period");

    // ── Окно колонок и видимый диапазон ────────────────────────────────────────

    /// <summary>Окно колонок: id полей, значения которых читаются со страницей (null — все поля).
    /// Уже загруженные страницы дочитываются при следующем <see cref="EnsureRange"/>.</summary>
    public void SetFieldWindow(IReadOnlyList<int>? fieldIds)
    {
        if (fieldIds is null || fieldIds.Count >= _fields.Count)
        {
            _window   = null;
            _maxPages = RowPaging.MaxPages(_fields.Count);
            return;
        }
        var arr = fieldIds.Distinct().ToArray();
        Array.Sort(arr);
        _window   = arr;
        _maxPages = RowPaging.MaxPages(Math.Max(1, arr.Length));
    }

    /// <summary>Текущее окно колонок (null — все поля).</summary>
    public IReadOnlyList<int>? FieldWindow => _window;

    /// <summary>Набор полей коллекции сменился без пересоздания списка (свойство создано, удалено,
    /// сменило тип): окно колонок меряется новым числом полей, а связи новых полей-связей
    /// подчитываются для загруженных строк — ячейка рисованной сетки читает связи только из кеша, и
    /// без этого новая колонка-связь показывала бы «связи нет» даже после правки.</summary>
    public void SetFields(List<DbField> fields)
    {
        var before = _relationFieldIds;
        _fields           = fields;
        _hasDerived       = HasDerivedFields(fields);
        _directCaptions   = DirectCaptions(fields);
        var current = FieldIds(fields);
        if (current.Except(_allFieldIds).Any())
        {
            // «Все поля» относится к прежнему снимку. Новый итог или период
            // дочитываем при показе, даже если раньше вся таблица помещалась по ширине.
            foreach (var page in _pages.Keys)
                if (_pageFields.GetValueOrDefault(page) is null) _pageFields[page] = _allFieldIds;
        }
        _allFieldIds = current;
        if (_sharedSchema is not null)
        {
            _sharedSchema = FieldTypes(fields);
            foreach (var page in _pages.Values)
                foreach (var row in page) row.SetSharedSchema(_collectionId, _sharedSchema);
        }
        _relationFieldIds = fields.Where(f => f.FieldType == "relation" && f.Id is not null)
                                  .Select(f => f.Id!.Value).ToArray();
        SetFieldWindow(_window);

        if (_relLinks is not null)
            foreach (var removed in before.Except(_relationFieldIds)) _relLinks.ForgetField(removed);
        var added = _relationFieldIds.Except(before).ToList();
        if (added.Count == 0 || _relLinks is null) return;
        var rows = _pages.Where(kv => !_pending.Contains(kv.Key))
                         .SelectMany(kv => kv.Value)
                         .Where(r => r.RecordId > 0)
                         .ToList();
        if (rows.Count == 0) return;
        PrimeRelationLinks(rows.Select(r => r.RecordId).ToList(), added);
        foreach (var row in rows) row.NotifyCellsChanged();
    }

    /// <summary>Видимое окно строк [first, last]: завести загрузку недостающих страниц, дочитать
    /// поля окна у загруженных, подгрузить одну страницу вперед по направлению прокрутки.
    /// Дешево — зовется на каждом сдвиге прокрутки.</summary>
    public void EnsureRange(int first, int last)
    {
        if (_dataCount == 0) return;
        first = Math.Clamp(first, 0, _dataCount - 1);
        last  = Math.Clamp(last, first, _dataCount - 1);
        var p0 = first / PageSize;
        var p1 = last  / PageSize;

        var moved = _firstPage != p0 || _lastPage != p1;
        (_firstPage, _lastPage) = (p0, p1);
        if (moved)
        {
            // При быстром драге не оставляем за очередью десятки уже невидимых
            // дальних страниц. Сохраняем соседний буфер в обоих направлениях.
            if (_seeking.Count != 0)
                foreach (var page in _seeking.Keys.ToArray())
                    if (page < p0 - 1 || page > p1 + 1)
                    {
                        // Первый переход без паузы. Если пользователь увел ползунок
                        // до ответа, ждем остановки лишь перед новым дальним поиском.
                        if (page >= 10_000 / PageSize) _dragUntil = Environment.TickCount64 + 50;
                        EvictPage(page);
                    }
            TrimLoadedColumns();
        }
        for (var p = p0; p <= p1; p++)
        {
            if (_pages.ContainsKey(p)) { Touch(p); TopUp(p); }
            else LoadPage(p);
            // В окно могла войти страница, которую заранее прочитали в буфер.
            if (_opening is not null && !_pending.Contains(p) && _pages.TryGetValue(p, out var ready))
            {
                int slot = p == p0 ? first % PageSize : 0;
                if (slot < ready.Length && !ready[slot].IsLoading) FinishOpening(true);
            }
        }

        var ahead = RowPaging.PrefetchPage(p0, p1, _lastFirstRow, first, RowPaging.PageCount(_dataCount));
        if (ahead is int a && !_pages.ContainsKey(a)) LoadPage(a);
        _lastFirstRow = first;
    }

    /// <summary>Ячейка (строка по индексу, поле) уже с данными: страница заполнена и поле входит в
    /// прочитанные — для стендов и проверок «все видимое пришло».</summary>
    public bool IsCellLoaded(int index, int fieldId)
    {
        if (index < 0 || index >= _dataCount) return true;
        var page = index / PageSize;
        if (!_pages.TryGetValue(page, out var rows) || _pending.Contains(page)) return false;
        if (index % PageSize >= rows.Length || rows[index % PageSize].IsLoading) return false;
        return !_pageFields.TryGetValue(page, out var loaded) || loaded is null || Array.IndexOf(loaded, fieldId) >= 0;
    }

    // ── Счетчик ───────────────────────────────────────────────────────────────

    /// <summary>Точное число записей пришло из фона: сменить протяженность, отбросить страницы за
    /// краем, укоротить страницу на краю. Заполненные страницы остаются теплыми.</summary>
    public void SetCount(int exact)
    {
        if (exact == 0) FinishOpening(false);
        _countIsEstimate = false;
        if (exact == _dataCount) return;
        ResizeTo(exact);
    }

    // Новая длина списка: страницы целиком за краем — вон, страница на краю — укорачивается
    // (заглушки за краем никогда не заполнятся, а строк там нет); мягкий Reset для сетки.
    private void ResizeTo(int count)
    {
        Resets++;
        GridTimings.Record("смена длины списка", 0, $"{_dataCount:N0} → {count:N0}");
        _dataCount = Math.Max(0, count);
        foreach (var page in _pages.Keys.ToList())
        {
            var skip = page * PageSize;
            if (skip >= _dataCount) { DropPage(page); continue; }
            var rows = _pages[page];
            var take = Math.Min(PageSize, _dataCount - skip);
            if (rows.Length > take)
            {
                ForgetPageData(rows.Skip(take));
                _pages[page] = rows[..take];
            }
        }
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    // Батч-префетч связей: по одному GetLinksBatch на каждое поле-связь ИЗ ОКНА вместо N точечных
    // GetLinks (по строке). Только UI-поток (общий _repo) — для синхронных путей (пересборка страниц,
    // точечное обновление записи); фоновые загрузки читают связи сами (PageLinks) и кладут их через
    // PrimeFromPage.
    private void PrimeRelationLinks(IReadOnlyList<int> recordIds, IReadOnlyList<int>? onlyFields)
    {
        if (_relLinks is null || _relationFieldIds.Length == 0 || recordIds.Count == 0) return;
        if (_repo.NeedsRelationSnapshot)
        {
            if (RelationFieldsIn(onlyFields) is { Length: > 0 } fields)
                _ = RefreshLinkBatchAsync(recordIds, fields);
            return;
        }
        PrimeFromPage(recordIds, _repo.ReadPageLinks(recordIds, RelationFieldsIn(onlyFields)));
    }

    private readonly Dictionary<(int Record, int Field), object> _linkRequests = [];
    private readonly Dictionary<int, object> _recordRequests = [];

    private async Task RefreshLinkBatchAsync(IReadOnlyList<int> recordIds, int[] fields)
    {
        var generation = _generation;
        var token = new object();
        var wanted = recordIds.ToHashSet();
        var owners = _pages.Values.SelectMany(page => page).Where(row => wanted.Contains(row.RecordId))
            .DistinctBy(row => row.RecordId).ToDictionary(row => row.RecordId);
        foreach (var id in owners.Keys)
            foreach (var field in fields) _linkRequests[(id, field)] = token;
        await _loadGate.WaitAsync();
        try
        {
            if (generation != _generation) return;
            var ids = owners.Keys.Where(id => fields.Any(f => _linkRequests.GetValueOrDefault((id, f)) == token)).ToList();
            if (ids.Count == 0) return;
            var data = await _repo.LoadValuesAsync(ids, [], fields);
            if (generation != _generation || !_repo.CanReadRelationCollection(_collectionId)) return;
            var current = _pages.Values.SelectMany(page => page)
                .Where(row => ReferenceEquals(owners.GetValueOrDefault(row.RecordId), row)).ToList();
            foreach (var field in fields)
            {
                var fresh = current.Where(row => _linkRequests.GetValueOrDefault((row.RecordId, field)) == token)
                    .Select(row => row.RecordId).ToList();
                if (!_relationFieldIds.Contains(field)) continue;
                if (data.Links.Targets.TryGetValue(field, out var targets)) _relLinks?.PrimeTargets(field, fresh, targets);
            }
            foreach (var row in current) row.NotifyCellsChanged();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (generation == _generation) SmartBase.Utils.DbErrors.HandleRead(ex, _repo.DbPath);
        }
        finally
        {
            foreach (var id in owners.Keys)
                foreach (var field in fields)
                    if (_linkRequests.GetValueOrDefault((id, field)) == token) _linkRequests.Remove((id, field));
            _loadGate.Release();
        }
    }

    private async Task RefreshRecordAsync(int id, TableRowVm row)
    {
        var generation = _generation;
        var token = _recordRequests[id] = new object();
        bool Current() => generation == _generation && _recordRequests.GetValueOrDefault(id) == token
            && ReferenceEquals(row, FindCachedByRecordId(id));
        await _loadGate.WaitAsync();
        try
        {
            if (!Current()) return;
            var data = await _repo.LoadPageAsync(_collectionId, reader =>
                new ConstructorRepository.RecordPage(reader.GetRecord(id) is { } r && r.CollectionId == _collectionId ? [r] : []), null);
            if (!Current() || !_repo.CanReadRelationCollection(_collectionId) || SharedCellEdits.Busy(_repo)
                || data.Page.Records.FirstOrDefault() is not { } rec) return;
            RememberStyles([id], data.RowStyles);
            row.SetStyle(data.CellStyles.GetValueOrDefault(id), notify: false);
            row.Fill(_repo, id, data.Values.GetValueOrDefault(id) ?? [], rec.Title ?? "",
                rec.CreatedAt ?? "", rec.UpdatedAt ?? "", rec.CreatedBy ?? "", rec.UpdatedBy ?? "");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (generation == _generation) SmartBase.Utils.DbErrors.HandleRead(ex, _repo.DbPath);
        }
        finally
        {
            if (_recordRequests.GetValueOrDefault(id) == token) _recordRequests.Remove(id);
            _loadGate.Release();
        }
    }

    // Связи, прочитанные фоном вместе со страницей или дочиткой, — в табличный кеш.
    private void PrimeFromPage(IReadOnlyList<int> recordIds, ConstructorRepository.PageLinks links)
    {
        if (_relLinks is null || recordIds.Count == 0) return;
        foreach (var (fid, batch) in links.Targets)
            if (_relationFieldIds.Contains(fid)) _relLinks.PrimeTargets(fid, recordIds, batch);
    }

    // Поля-связи среди запрошенных полей (null — все поля-связи коллекции); null, если связей нет.
    private int[]? RelationFieldsIn(IReadOnlyList<int>? fields)
    {
        if (_relLinks is null || _relationFieldIds.Length == 0) return null;
        if (fields is null) return _relationFieldIds;
        var hit = _relationFieldIds.Where(fields.Contains).ToArray();
        return hit.Length == 0 ? null : hit;
    }

    public TableRowVm this[int index]
    {
        get
        {
            if (index == _dataCount) return AddRowItem;

            var page = index / PageSize;
            var slot = index % PageSize;
            if (_pages.TryGetValue(page, out var rows)) Touch(page);
            else rows = LoadPage(page);
            return slot < rows.Length ? rows[slot] : AddRowItem;
        }
        set => throw new NotSupportedException();
    }

    // ── Загрузка страниц ──────────────────────────────────────────────────────

    /// <summary>
    /// Загружает страницу: создает строки-заглушки «Загрузка…» и грузит данные в ФОНОВОМ потоке
    /// (отдельное read-only подключение, WAL), затем на UI-потоке заполняет строки. UI-поток
    /// не трогает БД при прокрутке.
    /// </summary>
    private TableRowVm[] LoadPage(int page)
    {
        EvictOldestIfFull();

        var skip = page * PageSize;
        // При оценочной длине страница всегда полная: оценка могла оказаться меньше настоящего
        // числа строк, и укороченная страница уже не доросла бы. Лишние заглушки за настоящим краем
        // срежет ответ базы (ResizeTo в FillFromData).
        var take = _countIsEstimate ? PageSize : Math.Min(PageSize, _dataCount - skip);

        var placeholders = MakePlaceholders(page, skip, take);
        BeginBackgroundLoad(page, skip, take);
        return placeholders;
    }

    /// <summary>Сколько страниц заполнено данными за время жизни списка (для стендов).</summary>
    public int PagesFilled { get; private set; }

    /// <summary>Один раз при появлении первых данных в видимой области таблицы.</summary>
    private Action<bool>? _opening;
    public void MeasureOpening(Action<bool>? finish)
    {
        _opening = finish;
        if (_dataCount == 0 && !_countIsEstimate) FinishOpening(false);
    }

    private void FinishOpening(bool filled)
    {
        var finish = _opening;
        _opening = null;
        finish?.Invoke(filled);
    }

    /// <summary>Сколько раз список менял длину и слал Reset (для стендов).</summary>
    public int Resets { get; private set; }

    // Создает страницу-заглушку «Загрузка…», кладет в кеш и помечает ожидающей заполнения.
    private TableRowVm[] MakePlaceholders(int page, int skip, int take)
    {
        var ph = new TableRowVm[Math.Max(0, take)];
        for (var i = 0; i < ph.Length; i++) ph[i] = Track(TableRowVm.Loading(skip + i + 1));
        _pages[page] = ph;
        _pageFields[page] = _window;
        _lru.AddLast(page);
        _pending.Add(page);
        return ph;
    }

    // Стартует фоновую загрузку уже созданной страницы-заглушки: выбор записей собирается на
    // UI-потоке (без гонки с курсорами и списком id) и выполняется на изолированном репозитории.
    // Поколение фиксируем сейчас — если до прихода данных был Reset, результат отбрасывается.
    private void BeginBackgroundLoad(int page, int skip, int take, int attempt = 0, bool waitForCursor = true)
    {
        if (take == 0) { DropPage(page); return; }
        if (!_pages[page][0].IsLoading)
        {
            // Повтор после ошибки уже показанной страницы. За время
            // ожидания на ее старых позициях могут быть совсем другие строки.
            RefreshPage(page, _pages[page], null, attempt);
            return;
        }
        PageCursor? after  = page > 0 && _pageEnd.TryGetValue(page - 1, out var cur) ? cur : null;
        PageCursor? before = after is null && _pageStart.TryGetValue(page + 1, out var nxt) ? nxt : null;
        // При открытии сначала отдаем экран, потом запрашиваем буфер.
        // Две первые страницы иначе одновременно готовят одни и те же запросы.
        bool opening = page == 0 || page == 1 && _seeking.ContainsKey(0);
        bool deep = skip >= 10_000 && (_countIsEstimate || _dataCount - skip - take >= 10_000);
        if (_source is PlainRowSource && after is null && before is null && (opening || deep))
        {
            if (waitForCursor)
            {
                var neighbor = _seeking.GetValueOrDefault(page - 1) ?? _seeking.GetValueOrDefault(page + 1);
                _seeking[page] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var delay = deep ? Math.Clamp(_dragUntil - Environment.TickCount64, 0, 50) : 0;
                if (neighbor is not null || delay > 0)
                {
                    var token = PageToken(page);
                    var ready = neighbor?.Task ?? Task.Delay((int)delay, token);
                    _ = LoadAfterNeighborAsync(ready, _generation, page, _pages[page][0], attempt, token);
                    return;
                }
            }
            if (deep) DeepPageReads++;
        }
        var query = RecordsQuery(skip, take, after, before);
        _pageFields[page] = _window;
        _ = LoadPageBackgroundAsync(_generation, page, _pages[page][0], attempt, query, _window, RelationFieldsIn(_window));
    }

    private void FinishSeek(int page)
    {
        if (_seeking.Remove(page, out var signal)) signal.TrySetResult();
    }

    private async Task LoadAfterNeighborAsync(Task neighbor, int gen, int page, TableRowVm owner,
                                              int attempt, CancellationToken ct)
    {
        try { await neighbor.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        Dispatcher.UIThread.Post(() =>
        {
            if (!SamePage(gen, page, owner) || !_pending.Contains(page)) return;
            // Соседа могли вытеснить или не прочитать. Своя страница в этом
            // случае ищет позицию сама и не начинает ждать соседей по кругу.
            BeginBackgroundLoad(page, page * PageSize, _pages[page].Length, attempt, waitForCursor: false);
        });
    }

    // Фоновая загрузка страницы с ограничением параллелизма (семафор): при очень быстром
    // драге скроллбара не плодим сотни подключений/задач. Чтение — в фоне, заполнение — на UI.
    private async Task LoadPageBackgroundAsync(int gen, int page, TableRowVm owner, int attempt,
                                               Func<ConstructorRepository, ConstructorRepository.RecordPage> query,
                                               int[]? fields, int[]? relationFields,
                                               Dictionary<int, (TableRowVm Row, long Revision)>? refreshing = null)
    {
        var ct = PageToken(page);
        try
        {
            if (!_priorEdits.IsCompleted) await _priorEdits.WaitAsync(ct);
            await _loadGate.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        try
        {
            if (gen != _generation) return;   // устарело еще до старта (был Reset)
            // Пока задача ждала слот, пользователь мог проскроллить дальше и страницу вытеснили
            // из кеша. Тогда не тратим слот/запрос — быстрее дойдет очередь до страницы, на которой
            // пользователь остановился. (Возврат на эту страницу запросит загрузку заново.)
            if (!_pending.Contains(page) || !SamePage(gen, page, owner)) return;
            // Порог медленности страницы: медленная подгрузка при прокрутке — первый признак
            // деградации базы (сеть, раздутый файл), и виден он здесь раньше жалобы.
            using var slow = Diag.Measure("страница таблицы", Diag.UiPage,
                                          $"{SmartBase.Utils.DbErrors.Display(_repo.DbPath)}, коллекция {_collectionId}, страница {page}");
            var tq = GridTimings.Start();
            var data = await _repo.LoadVisiblePageAsync(_collectionId, query, fields, relationFields, _hasDerived, ct);
            GridTimings.Stop(tq, "страница (фон, запрос)", $"страница {page}, {(_sorted is not null ? "сортировка" : _recordIds is not null ? "список id" : "порядок таблицы")}, полей {fields?.Length.ToString() ?? "все"}");
            Dispatcher.UIThread.Post(() =>
            {
                if (!SamePage(gen, page, owner)) return;
                if (refreshing is null) FillFromData(gen, page, data);
                else ApplyRefresh(page, refreshing, data);
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ct.IsCancellationRequested) return;
            _ = RetryPageAsync(gen, page, owner, CanRetryRead(ex) ? attempt : 3, ct, refreshing: refreshing);
            SmartBase.Utils.DbErrors.HandleRead(ex, _repo.DbPath);
            if (!Database.DbHealthMonitor.IsUnavailableError(ex) && !Database.DbHealthMonitor.IsBusyError(ex)
                && Diag.Throttle("page-load-fail:" + _repo.DbPath, TimeSpan.FromMinutes(1)))
                Log.Warning(ex, "Страница таблицы не загрузилась: {Db:l}, коллекция {Collection}, страница {Page}",
                            SmartBase.Utils.DbErrors.Display(_repo.DbPath), _collectionId, page);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private static bool CanRetryRead(Exception error) =>
        Database.DbHealthMonitor.IsBusyError(error) ||
        Database.DbHealthMonitor.IsUnavailableError(error) && !Database.DbHealthMonitor.IsCorruptionError(error);

    private async Task RetryPageAsync(int gen, int page, TableRowVm owner, int attempt, CancellationToken ct,
                                      bool columns = false,
                                      Dictionary<int, (TableRowVm Row, long Revision)>? refreshing = null)
    {
        if (attempt < 3) PageRetries++;
        try { if (attempt < 3) await Task.Delay(500 << attempt, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        Dispatcher.UIThread.Post(() =>
        {
            if (!SamePage(gen, page, owner)) return;
            var visible = page >= _firstPage && page <= _lastPage;
            if (columns)
            {
                if (!_topping.Remove(page) || !visible) return;
                if (attempt < 3) TopUp(page, attempt + 1);
                else if (Diag.Throttle("page-retry:" + _repo.DbPath, TimeSpan.FromMinutes(1)))
                    SmartBase.Utils.DbErrors.Notify?.Invoke("Не удалось прочитать столбцы. Прокрутите таблицу для повтора.");
                return;
            }
            if (!_pending.Contains(page)) return;
            FinishSeek(page);
            if (!visible || attempt >= 3)
            {
                if (visible) FinishOpening(false);
                DropPage(page);
                if (visible && Diag.Throttle("page-retry:" + _repo.DbPath, TimeSpan.FromMinutes(1)))
                    SmartBase.Utils.DbErrors.Notify?.Invoke("Не удалось прочитать строки. Прокрутите таблицу для повтора.");
                return;
            }
            if (_headCountTask is { IsFaulted: true } or { IsCanceled: true }) _headCountTask = null;
            if (refreshing is null) BeginBackgroundLoad(page, page * PageSize, _pages[page].Length, attempt + 1);
            else RequestRefresh(page, owner, refreshing, attempt + 1);
        });
    }

    /// <summary>Заполняет ранее созданные строки-заглушки данными, пришедшими из фона (UI-поток).</summary>
    private void FillFromData(int gen, int page, ConstructorRepository.PageData data)
    {
        if (gen != _generation) return;                         // данные устарели (был Reset)
        if (!_pending.Remove(page)) return;                     // уже заполнена/сброшена
        if (!_pages.TryGetValue(page, out var rows)) return;    // вытеснена из кеша

        var t0 = GridTimings.Start();
        var records = data.Page.Records;
        if (page == 0 && records.Count == 0) FinishOpening(false);
        if (data.Page.HeadCount is int h && _headCount is null) _headCount = h;

        // Оценочная длина: край выясняется прочитанными страницами — короткая страница значит
        // конец списка, полная страница на самом краю — за ней может быть еще одна.
        if (_countIsEstimate)
        {
            var skip = page * PageSize;
            if (records.Count < rows.Length)
            {
                ResizeTo(skip + records.Count);
                if (!_pages.TryGetValue(page, out rows!)) return;
            }
            else if (skip + rows.Length >= _dataCount)
            {
                GridTimings.Record("смена длины списка", 0, $"{_dataCount:N0} → {skip + rows.Length + PageSize:N0} (полная страница на краю)");
                _dataCount = skip + rows.Length + PageSize;
                Resets++;
                CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            }
        }
        PagesFilled++;

        // Строки-заглушки заполняем реальными данными; на будущее (редактирование ячеек)
        // отдаем ОСНОВНОЙ репозиторий — фоновый контекст использовался только для чтения.
        var ids = records.Take(rows.Length).Select(r => r.Id!.Value).ToList();
        RememberStyles(ids, data.RowStyles);
        PrimeFromPage(ids, data.Links);
        for (var i = 0; i < records.Count && i < rows.Length; i++)
        {
            var rec    = records[i];
            var id     = rec.Id!.Value;
            var values = data.Values.TryGetValue(id, out var v) ? v : [];
            rows[i].SetStyle(data.CellStyles.GetValueOrDefault(id), notify: false);
            rows[i].Fill(_repo, id, values, rec.Title ?? "",
                         rec.CreatedAt ?? "", rec.UpdatedAt ?? "", rec.CreatedBy ?? "", rec.UpdatedBy ?? "");
        }

        RememberCursor(page, data.Page);
        FinishSeek(page);
        TrimLoadedColumns();
        TopUp(page);   // окно колонок могло сдвинуться, пока страница ехала
        GridTimings.Stop(t0, "заполнение страницы (UI)", $"страница {page}, строк {records.Count}");
        if (records.Count > 0 && page >= _firstPage && page <= _lastPage) FinishOpening(true);
    }

    // Дочитать поля окна, которых у загруженной страницы нет (прокрутка вбок после загрузки).
    private void TopUp(int page, int attempt = 0)
    {
        if (_pending.Contains(page) || _topping.Contains(page) || !_pages.TryGetValue(page, out var rows)) return;
        if (!_pageFields.TryGetValue(page, out var loaded) || loaded is null) return;   // все поля уже есть
        var wanted = _window ?? _allFieldIds;
        var missing = RowPaging.MissingFields(loaded, wanted, null);
        if (missing is null) return;
        var ids = rows.Where(r => r.RecordId > 0).Select(r => r.RecordId).ToList();
        if (ids.Count == 0) return;

        _topping.Add(page);
        _ = TopUpAsync(_generation, page, rows[0], ids, missing, attempt);
    }

    private async Task TopUpAsync(int gen, int page, TableRowVm owner, List<int> ids, int[] fields, int attempt)
    {
        var ct = PageToken(page);
        try { await _loadGate.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        try
        {
            if (!SamePage(gen, page, owner)) return;
            var t0 = GridTimings.Start();
            var data = await _repo.LoadVisibleValuesAsync(ids, fields, RelationFieldsIn(fields), _hasDerived, ct);
            GridTimings.Stop(t0, "дочитка колонок (фон, запрос)", $"страница {page}, полей {fields.Length}");
            Dispatcher.UIThread.Post(() => { if (SamePage(gen, page, owner)) ApplyTopUp(gen, page, ids, fields, data); });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ct.IsCancellationRequested) return;
            _ = RetryPageAsync(gen, page, owner, CanRetryRead(ex) ? attempt : 3, ct, columns: true);
            SmartBase.Utils.DbErrors.HandleRead(ex, _repo.DbPath);
            if (!Database.DbHealthMonitor.IsUnavailableError(ex) && !Database.DbHealthMonitor.IsBusyError(ex)
                && Diag.Throttle("page-topup-fail:" + _repo.DbPath, TimeSpan.FromMinutes(1)))
                Log.Warning(ex, "Дочитка колонок страницы не удалась: {Db:l}, коллекция {Collection}, страница {Page}",
                            SmartBase.Utils.DbErrors.Display(_repo.DbPath), _collectionId, page);
        }
        finally { _loadGate.Release(); }
    }

    // Дочитанные значения — в строки страницы (UI-поток).
    private void ApplyTopUp(int gen, int page, List<int> ids, int[] fields, ConstructorRepository.TopUpData data)
    {
        if (gen != _generation) return;
        _topping.Remove(page);
        if (!_pages.TryGetValue(page, out var rows) || _pending.Contains(page)) return;

        var t0 = GridTimings.Start();
        // Пока шло чтение, последняя страница могла укоротиться или сменить записи.
        // В этом случае прежний ответ не подходит даже для прогрева пустых ячеек.
        if (!rows.Where(r => r.RecordId > 0).Select(r => r.RecordId).SequenceEqual(ids))
        {
            if (page >= _firstPage && page <= _lastPage) TopUp(page);
            return;
        }
        _pageFields[page] = RowPaging.Union(_pageFields.GetValueOrDefault(page), fields);
        PrimeFromPage(ids, data.Links);
        var touched = data.Links.Count > 0;   // связи дочитаны — ячейки-связи перечитают кеш даже без значений
        foreach (var row in rows)
        {
            if (row.RecordId <= 0) continue;
            if (data.Values.TryGetValue(row.RecordId, out var v)) row.MergeValues(v);
            else if (touched) row.NotifyCellsChanged();
        }
        TrimLoadedColumns();
        if (page >= _firstPage && page <= _lastPage) TopUp(page);
        GridTimings.Stop(t0, "дочитка колонок (UI)", $"страница {page}, полей {fields.Length}, значений {data.Values.Count}");
    }

    // ── Выбор записей страницы по режиму ──────────────────────────────────────

    // Выбор записей строк [skip, skip + take) для изолированного репозитория — по источнику и
    // курсорам. Собирается на UI-потоке (срез списка id, известные длины), исполняется в фоне.
    private Func<ConstructorRepository, ConstructorRepository.RecordPage> RecordsQuery(int skip, int take, PageCursor? after, PageCursor? before)
    {
        var cid    = _collectionId;
        var hidden = _excludeHidden;

        if (_recordIds is { } ids)
        {
            var slice = new List<int>(Math.Max(0, take));
            for (var k = 0; k < take && skip + k < ids.Count; k++) slice.Add(ids[skip + k]);
            return repo => new ConstructorRepository.RecordPage(repo.GetRecordsByIdsOrdered(slice));
        }

        if (_sorted is { } sorted)
        {
            var head  = _headCount;
            var total = _countIsEstimate ? (int?)null : _dataCount;
            var task  = head is null ? EnsureHeadCountTask() : null;
            return repo => SortedPage(repo, sorted, cid, hidden, skip, take, after, before, head, task, total);
        }

        var exactTotal = _countIsEstimate ? (int?)null : _dataCount;
        if (after is { } a)
            return repo => new ConstructorRepository.RecordPage(repo.GetRecordsPageAfter(cid, a.Pos, a.Id, take, hidden));
        if (before is { } b)
            return repo => new ConstructorRepository.RecordPage(repo.GetRecordsPageBefore(cid, b.Pos, b.Id, take, hidden));
        return repo => new ConstructorRepository.RecordPage(repo.GetRecordsPage(cid, skip, take, hidden, exactTotal));
    }

    // Фоновый счет длины головы сортированного вида — заводится один раз, страницы, которым он
    // нужен (прыжок смещением), ждут его в фоне.
    private Task<int> EnsureHeadCountTask() =>
        _headCountTask ??= _repo.CountNonEmptyValuesAsync(_collectionId, _sorted!.FieldId, _excludeHidden);

    // Страница сортированного вида: голова (непустые значения по индексу) переходит в хвост (без
    // значения, порядок таблицы). Последовательная прокрутка не ждет счета головы: ее конец
    // выясняется по короткому ответу keyset-запроса. Прыжок смещением ждет счет (в фоне).
    private static ConstructorRepository.RecordPage SortedPage(ConstructorRepository repo, SortedRowSource s, int cid, bool hidden,
                                                               int skip, int take, PageCursor? after, PageCursor? before,
                                                               int? head, Task<int>? headTask, int? total)
    {
        var records = new List<DbRecord>(Math.Max(0, take));
        var values  = new List<string?>(Math.Max(0, take));
        if (take <= 0) return new ConstructorRepository.RecordPage(records, [], head);

        void AddHead(ConstructorRepository.RecordPage p)
        {
            records.AddRange(p.Records);
            for (var i = 0; i < p.Records.Count; i++) values.Add(p.SortValues?[i] ?? "");
        }
        void AddTail(List<DbRecord> rows)
        {
            records.AddRange(rows);
            for (var i = 0; i < rows.Count; i++) values.Add(null);
        }

        if (after is { } a)
        {
            if (!a.Tail)
            {
                var h = repo.GetRecordsSortedHead(cid, s.FieldId, s.Asc, hidden, take, a.Value, a.Id, null, null);
                AddHead(h);
                if (h.Records.Count < take)
                {
                    head = skip + h.Records.Count;   // до этой страницы — только голова, здесь она кончилась
                    AddTail(repo.GetRecordsWithoutValue(cid, s.FieldId, hidden, take - h.Records.Count,
                                                        null, null, null, null, skip: 0, tailCount: null, headCount: head));
                }
            }
            else
                AddTail(repo.GetRecordsWithoutValue(cid, s.FieldId, hidden, take, a.Pos, a.Id, null, null));
        }
        else if (before is { } b)
        {
            if (b.Tail)
            {
                var t = repo.GetRecordsWithoutValue(cid, s.FieldId, hidden, take, null, null, b.Pos, b.Id);
                if (t.Count < take)
                {
                    // Перед началом хвоста — конец головы: последние k ее строк со смещением с конца.
                    var k = take - t.Count;
                    head = skip + k;
                    AddHead(repo.GetRecordsSortedHead(cid, s.FieldId, s.Asc, hidden, k, null, null, null, null,
                                                      skip: head.Value - k, headCount: head));
                }
                AddTail(t);
            }
            else
                AddHead(repo.GetRecordsSortedHead(cid, s.FieldId, s.Asc, hidden, take, null, null, b.Value, b.Id));
        }
        else
        {
            if (head is null && skip <= ShallowSkip)
            {
                // Длина головы еще не сочтена, смещение мелкое: пробуем прямо в голове — полная
                // страница значит, что до счета дело не дошло; короткая выдает конец головы сама.
                // Пустой ответ при skip > 0 (страница целиком в хвосте) требует дождаться счета.
                var h = repo.GetRecordsSortedHead(cid, s.FieldId, s.Asc, hidden, take, null, null, null, null, skip: skip);
                if (h.Records.Count == take) { AddHead(h); return new ConstructorRepository.RecordPage(records, values.ToArray(), null); }
                if (h.Records.Count > 0 || skip == 0)
                {
                    head = skip + h.Records.Count;
                    AddHead(h);
                    AddTail(repo.GetRecordsWithoutValue(cid, s.FieldId, hidden, take - h.Records.Count,
                                                        null, null, null, null, skip: 0, tailCount: null, headCount: head));
                    return new ConstructorRepository.RecordPage(records, values.ToArray(), head);
                }
            }
            // Глубокое смещение без длины головы: ждем счет (в фоне) — иначе пробное смещение вперед
            // прошло бы весь индекс (9 млн записей — 4 с), а с длиной оно идет с ближнего края за мс.
            head ??= headTask is not null ? headTask.GetAwaiter().GetResult()
                                          : repo.CountNonEmptyValues(cid, s.FieldId, hidden);
            var (headTake, tailSkip, tailTake) = RowPaging.SplitSorted(skip, take, head.Value);
            if (headTake > 0)
                AddHead(repo.GetRecordsSortedHead(cid, s.FieldId, s.Asc, hidden, headTake, null, null, null, null,
                                                  skip: skip, headCount: head));
            if (tailTake > 0)
                AddTail(repo.GetRecordsWithoutValue(cid, s.FieldId, hidden, tailTake, null, null, null, null,
                                                    skip: tailSkip, tailCount: total is int n ? n - head : null, headCount: head));
        }

        return new ConstructorRepository.RecordPage(records, values.ToArray(), head);
    }

    // Строит реальные строки из записей + их значений (теплая пересборка страниц, RebuildPageSync).
    private TableRowVm[] BuildRows(int skip, ConstructorRepository.RecordPage page)
    {
        var records = page.Records;
        var ids     = records.Select(r => r.Id!.Value).ToList();
        var valMap  = _repo.GetFieldValuesBatch(ids, _window);
        var cellMap = _repo.GetCellStylesBatch(_collectionId, ids);
        RememberStyles(ids, _repo.GetRowStyles(_collectionId, ids.ToArray()));
        PrimeRelationLinks(ids, _window);

        var rows = new TableRowVm[records.Count];
        for (var i = 0; i < records.Count; i++)
        {
            var rec    = records[i];
            var id     = rec.Id!.Value;
            var values = valMap.TryGetValue(id, out var v) ? v : [];
            rows[i]    = Track(new TableRowVm(_repo, id, skip + i + 1, values, rec.Title ?? "",
                                              rec.CreatedAt ?? "", rec.UpdatedAt ?? "", rec.CreatedBy ?? "", rec.UpdatedBy ?? ""));
            rows[i].SetStyle(cellMap.GetValueOrDefault(id), notify: false);
        }
        RememberCursor(skip / PageSize, page);
        return rows;
    }

    // Сохраняет курсоры крайних строк страницы — keyset соседних страниц (конец → следующая вперед,
    // начало → предыдущая назад при прокрутке вверх). В голове сортировки курсор — значение и id.
    private void RememberCursor(int page, ConstructorRepository.RecordPage data)
    {
        var records = data.Records;
        if (records.Count == 0) return;
        _pageStart[page] = CursorOf(records[0],  data.SortValues?[0]);
        _pageEnd[page]   = CursorOf(records[^1], data.SortValues?[^1]);
    }

    private PageCursor CursorOf(DbRecord r, string? sortValue) =>
        _sorted is null
            ? new PageCursor(null, r.Position, r.Id!.Value, false)
            : sortValue is null
                ? new PageCursor(null, r.Position, r.Id!.Value, Tail: true)
                : new PageCursor(sortValue, r.Position, r.Id!.Value, Tail: false);

    // Страница, к которой обратились, уезжает в хвост LRU. Без этого список был FIFO:
    // порядок задавала только загрузка, и страница, на которой пользователь стоит, вылетала
    // из кеша просто потому, что загружена давно.
    private void Touch(int page)
    {
        var node = _lru.Last;
        while (node is not null && node.Value != page) node = node.Previous;
        if (node is null || node == _lru.Last) return;
        _lru.Remove(node);
        _lru.AddLast(node);
    }

    private void EvictOldestIfFull()
    {
        if (_pages.Count >= _maxPages) EvictPage(_lru.First!.Value);
    }

    // После нескольких горизонтальных прокруток страница хранит объединение
    // окон. Считаем все загруженные колонки, включая подписи связей, а не
    // ширину последнего окна. Курсоры для повторного чтения оставляем.
    internal long CachedCells
    {
        get
        {
            long count = 0;
            foreach (var (page, rows) in _pages)
                if (!_pending.Contains(page)) count += PageCells(page, rows);
            return count;
        }
    }

    private long PageCells(int page, TableRowVm[] rows) =>
        (long)rows.Length * (_pageFields.GetValueOrDefault(page)?.Length ?? _fields.Count);

    private void TrimLoadedColumns()
    {
        if (_lastPage < 0 || (long)_pages.Count * PageSize * _fields.Count <= RowPaging.CellBudget) return;
        var cells = CachedCells;
        for (var node = _lru.First; node is not null && cells > RowPaging.CellBudget;)
        {
            var page = node.Value;
            node = node.Next;
            // Видимые строки и буфер имеют приоритет. Вытесняем целую
            // страницу, чтобы кеш не выдавал пропущенное поле за пустое.
            if (page >= _firstPage - 1 && page <= _lastPage + 1 || _pending.Contains(page)) continue;
            cells -= PageCells(page, _pages[page]);
            EvictPage(page);
        }
    }

    /// <summary>Уведомить ВСЕ загруженные строки, что их ячейки надо перечитать — для правок,
    /// касающихся всей таблицы сразу (цвет колонки). Данных не трогает, загрузку не инициирует.</summary>
    public void NotifyAllCachedRows()
    {
        foreach (var rows in _pages.Values)
            foreach (var row in rows)
                row.NotifyCellsChanged();
    }

    /// <summary>Каждая строка загруженных страниц (заглушки «Загрузка…» тоже) — для правок, которые
    /// уже записаны в базу и должны дойти до кеша без перечитывания (оформление колонки или строки).</summary>
    public void ForEachCachedRow(Action<TableRowVm> action)
    {
        foreach (var rows in _pages.Values)
            foreach (var row in rows)
                action(row);
    }

    /// <summary>Ищет строку по RecordId в уже загруженных страницах (не инициирует загрузку).</summary>
    public TableRowVm? FindCachedByRecordId(int recordId)
    {
        foreach (var rows in _pages.Values)
            foreach (var row in rows)
                if (row.RecordId == recordId) return row;
        return null;
    }

    /// <summary>Строка по позиции, если ее страница уже загружена и заполнена; загрузку не
    /// заводит (в отличие от индексатора) — для проверок, которые идут на каждой раскладке.</summary>
    public TableRowVm? TryGetCached(int index)
    {
        if (index < 0 || index >= _dataCount) return null;
        var slot = index % PageSize;
        return _pages.TryGetValue(index / PageSize, out var rows) && slot < rows.Length
               && rows[slot] is { IsLoading: false } row
            ? row
            : null;
    }

    /// <summary>Если загружены все нужные значения, берем строки прямо из кеша.</summary>
    public IReadOnlyList<TableRowVm>? CachedRange(int start, int count, IReadOnlyList<int> fieldIds)
    {
        var end = (int)Math.Min((long)start + count, _dataCount);
        var result = new List<TableRowVm>(Math.Max(0, end - start));
        for (var index = Math.Max(0, start); index < end;)
        {
            var page = index / PageSize;
            if (!_pages.TryGetValue(page, out var rows) || _pending.Contains(page) || !PageHasFields(page, fieldIds))
                return null;
            var until = Math.Min(end, page * PageSize + rows.Length);
            if (until <= index) return null;
            for (; index < until; index++)
            {
                var row = rows[index % PageSize];
                if (row.IsLoading) return null;
                result.Add(row);
            }
        }
        return result;
    }

    /// <summary>
    /// При промахе кеша или большом выделении чтение идет в фоне
    /// порциями на отдельном подключении, с прогрессом и отменой, и берет значения только
    /// <paramref name="fieldIds"/> — операции над выделением больше не нужно. Кеш не трогается:
    /// строки-результаты отдельные, только для чтения.
    ///
    /// Порции идут keyset'ом от последней строки предыдущей (в порядке таблицы и в сортированном
    /// виде) и срезами списка id (при фильтре): смещение на каждой порции стоило бы O(глубины).
    /// </summary>
    public async Task<IReadOnlyList<TableRowVm>> MaterializeRangeAsync(int start, int count, IReadOnlyList<int> fieldIds,
                                                                     IProgress<double>? progress, CancellationToken ct)
    {
        const int Chunk = 2000;

        var end    = (int)Math.Min((long)start + count, _dataCount);
        var from   = Math.Max(0, start);
        var result = new List<TableRowVm>(Math.Max(0, end - from));

        PageCursor? cursor = null;
        var generation = _generation;
        for (var index = from; index < end;)
        {
            ct.ThrowIfCancellationRequested();
            var take  = Math.Min(Chunk, end - index);
            var query = RecordsQuery(index, take, cursor, null);
            var rows  = await _repo.ReadCellRowsAsync(_collectionId, query, fieldIds, ct).WaitAsync(ct);
            if (generation != _generation) throw new OperationCanceledException();
            if (rows.Count == 0) break;

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                result.Add(new TableRowVm(_repo, row.RecordId, index + i + 1, row.Values, row.Title,
                                          row.CreatedAt, row.UpdatedAt, row.CreatedBy, row.UpdatedBy));
            }

            var last = rows[^1];
            cursor = _recordIds is not null ? null
                : _sorted is null ? new PageCursor(null, last.Position, last.RecordId, false)
                : last.SortValue is null ? new PageCursor(null, last.Position, last.RecordId, Tail: true)
                : new PageCursor(last.SortValue, last.Position, last.RecordId, Tail: false);
            index += take;
            progress?.Report((double)(index - from) / Math.Max(1, end - from));
        }

        return result;
    }

    // Все ли нужные поля у страницы прочитаны (null у страницы — все поля; null в запросе — годится любая).
    private bool PageHasFields(int page, IReadOnlyList<int>? fieldIds)
    {
        if (fieldIds is null || fieldIds.Count == 0) return true;
        if (!_pageFields.TryGetValue(page, out var loaded) || loaded is null) return true;
        foreach (var f in fieldIds)
            if (Array.IndexOf(loaded, f) < 0) return false;
        return true;
    }

    /// <summary>Перечитывает данные ОДНОЙ записи и обновляет ее строку НА МЕСТЕ (если она сейчас в
    /// кеше) — для точечного обновления после правки записи в правой панели, без пересоздания списка
    /// и мелькания «Загрузка…». Строки нет в кеше (прокручена) → ничего не делаем (загрузится свежей).</summary>
    public void RefreshRecord(int recordId)
    {
        var row = FindCachedByRecordId(recordId);
        if (row is null) return;

        if (_repo.NeedsRelationSnapshot)
        {
            PrimeRelationLinks([recordId], _relLinks?.LoadedFields(recordId) ?? _window);
            _ = RefreshRecordAsync(recordId, row);
            return;
        }
        var rec = _repo.GetRecord(recordId);
        if (rec is null) return;                       // запись удалена — оставляем как есть до Reset

        var values = _repo.GetFieldValues(recordId);
        var cells  = _repo.GetCellStylesBatch(_collectionId, [recordId]);
        PrimeRelationLinks([recordId], _relLinks?.LoadedFields(recordId) ?? _window);   // связи записи могли измениться (правка в панели записи)
        row.SetStyle(cells.GetValueOrDefault(recordId), notify: false);
        row.Fill(_repo, recordId, values, rec.Title ?? "",
                 rec.CreatedAt ?? "", rec.UpdatedAt ?? "", rec.CreatedBy ?? "", rec.UpdatedBy ?? "");
    }

    /// <summary>Связи записи изменены правкой ячейки: редактор связи пишет их сам и выбрасывает запись из
    /// кеша, а рисованная ячейка читает только кеш — перечитываем связи этой записи и перерисовываем
    /// ее строку. Записи нет в кеше строк — ничего (прочитается при загрузке).</summary>
    public void RefreshLinks(int recordId, int? fieldId = null)
    {
        if (_relLinks is null || _relationFieldIds.Length == 0 || FindCachedByRecordId(recordId) is not { } row) return;
        PrimeRelationLinks([recordId], fieldId is int field ? [field] : _relLinks.LoadedFields(recordId) ?? _window);
        row.NotifyCellsChanged();
    }

    /// <summary>После переименования цели в этой базе обновляем только видимые ссылки на нее.</summary>
    public void RefreshRelationTargets(int targetId)
    {
        if (_relLinks is null || _relationFieldIds.Length == 0) return;
        var byField = new Dictionary<int, List<int>>();
        var affected = new HashSet<TableRowVm>();
        foreach (var rows in _pages.Values)
            foreach (var row in rows)
            {
                if (row.RecordId <= 0) continue;
                foreach (var field in _relationFieldIds)
                {
                    if (_relLinks.Targets(field, row.RecordId) is not { } links ||
                        !links.Any(l => l.Target.DbId == 0 && l.Target.RecordId == targetId)) continue;
                    if (!byField.TryGetValue(field, out var ids)) byField[field] = ids = [];
                    ids.Add(row.RecordId);
                    affected.Add(row);
                }
            }
        foreach (var (field, ids) in byField) PrimeRelationLinks(ids, [field]);
        foreach (var row in affected) row.NotifyCellsChanged();
    }

    // Удаленная правка ячейки не меняет состав обычной таблицы. Запрашиваем только
    // затронутые записи окна, без COUNT и сброса курсоров. Для простой подписи
    // достаточно источника и строк, действительно ссылающихся на измененную цель.
    // У вычислений и правил зависимость бывает косвенной. Запасной путь
    // ограничивается видимыми страницами и буфером.
    internal bool TryRefreshCells(IReadOnlySet<int> ids) => TryRefreshCells(ids, 0);

    internal bool TryRefreshCells(IReadOnlySet<int> ids, int changedDb)
    {
        if (_source is not PlainRowSource || _pending.Count != 0 || _topping.Count != 0
            || _recordRequests.Count != 0 || SharedCellEdits.Busy(_repo)) return false;
        var linked = _relationFieldIds.Length != 0;
        var broad = linked && (!_directCaptions || _relLinks is null)
            || _hasDerived && _fields.Any(f => f.FieldType is "lookup" or "rollup");
        foreach (var (page, rows) in _pages.ToArray())
        {
            if (rows.Length == 0) continue;
            HashSet<int>? affected = null;
            if (!broad)
            {
                foreach (var row in rows)
                    if (changedDb == 0 && ids.Contains(row.RecordId)
                        || linked && _relLinks!.References(row.RecordId, changedDb, ids, _repo.MountedBaseId))
                        (affected ??= []).Add(row.RecordId);
                if (affected is null) continue;
            }
            if (_lastPage >= 0 && (page < _firstPage - 1 || page > _lastPage + 1))
            {
                EvictPage(page);
                continue;
            }
            RefreshPage(page, rows, affected);
        }
        return true;
    }

    // Окно правки и отложенные сохранения привязаны к объекту строки.
    // Никогда не подменяем его записью с таким же номером по порядку.
    private void RefreshPage(int page, TableRowVm[] rows, IReadOnlySet<int>? changed, int attempt = 0)
    {
        var owners = new Dictionary<int, (TableRowVm Row, long Revision)>();
        foreach (var row in rows)
            if (row.RecordId > 0 && (changed is null || changed.Contains(row.RecordId)))
                owners[row.RecordId] = (row, row.Revision);
        if (owners.Count == 0) { _pending.Remove(page); return; }
        _pending.Add(page);
        RequestRefresh(page, rows[0], owners, attempt);
    }

    // В том числе после временной блокировки читаем те же записи
    // и сверяем правки с первого запроса, включая время паузы.
    private void RequestRefresh(int page, TableRowVm owner,
                                Dictionary<int, (TableRowVm Row, long Revision)> owners, int attempt)
    {
        var ids = owners.Keys.ToArray();
        var fields = _pageFields.GetValueOrDefault(page);
        _ = LoadPageBackgroundAsync(_generation, page, owner, attempt, repo =>
            new ConstructorRepository.RecordPage(repo.GetRecordsByIdsOrdered(ids)
                .Where(r => r.CollectionId == _collectionId).ToList()), fields, RelationFieldsIn(fields), owners);
    }

    private void ApplyRefresh(int page, Dictionary<int, (TableRowVm Row, long Revision)> owners,
                              ConstructorRepository.PageData data)
    {
        if (!_pending.Remove(page) || !_repo.CanReadRelationCollection(_collectionId)) return;
        var ids = new List<int>();
        foreach (var record in data.Page.Records)
        {
            if (record.Id is not int id || !owners.TryGetValue(id, out var prior) || prior.Row.RecordId != id) continue;
            if (prior.Row.Revision != prior.Revision)
            {
                _ = ReadAfterEditAsync(id, prior.Row);
                continue;
            }
            ids.Add(id);
        }
        RememberStyles(ids, data.RowStyles);
        PrimeFromPage(ids, data.Links);
        foreach (var record in data.Page.Records)
        {
            if (record.Id is not int id || !owners.TryGetValue(id, out var prior)
                || prior.Row.RecordId != id || prior.Row.Revision != prior.Revision) continue;
            prior.Row.SetStyle(data.CellStyles.GetValueOrDefault(id), notify: false);
            prior.Row.Fill(_repo, id, data.Values.GetValueOrDefault(id) ?? [], record.Title ?? "",
                record.CreatedAt ?? "", record.UpdatedAt ?? "", record.CreatedBy ?? "", record.UpdatedBy ?? "");
        }
        TopUp(page);
    }

    private async Task ReadAfterEditAsync(int id, TableRowVm row)
    {
        var gen = _generation;
        if (!await SharedCellEdits.ConfirmPendingAsync(_repo) || gen != _generation
            || !ReferenceEquals(row, FindCachedByRecordId(id)) || SharedCellEdits.Busy(_repo)) return;
        await RefreshRecordAsync(id, row);
    }

    /// <summary>Перечитывает ЗАГРУЖЕННЫЕ страницы из БД и обновляет строки НА МЕСТЕ (Fill), без Reset —
    /// для операций, меняющих ПОРЯДОК записей, но не их число (сдвиг вверх/вниз): нет мелькания
    /// «Загрузка…». Новые страницы не грузим; число записей не меняется. Синхронно (страниц в кеше
    /// немного — видимые + соседние), читаем смещением по индексу.</summary>
    public void RefreshLoadedPages()
    {
        if (_repo.NeedsRelationSnapshot) { Reset(); return; }
        // При перестановке запись может остаться на экране на другой странице.
        // Вычищаем только ушедшие номера после обновления всех страниц.
        var previous = new HashSet<int>();
        foreach (var page in _pages.Keys.ToList())
        {
            if (_pending.Contains(page)) continue;                 // еще грузится — придет свежей
            if (!_pages.TryGetValue(page, out var rows)) continue;

            var skip    = page * PageSize;
            var data    = LoadRecordsByOffset(skip, rows.Length);
            var records = data.Records;
            var pageIds = records.Select(r => r.Id!.Value).ToList();
            var valMap  = _repo.GetFieldValuesBatch(pageIds, _pageFields.GetValueOrDefault(page));
            var cellMap = _repo.GetCellStylesBatch(_collectionId, pageIds);
            foreach (var row in rows) previous.Add(row.RecordId);
            RememberStyles(pageIds, _repo.GetRowStyles(_collectionId, pageIds.ToArray()));
            PrimeRelationLinks(pageIds, _pageFields.GetValueOrDefault(page));

            for (var i = 0; i < records.Count && i < rows.Length; i++)
            {
                var rec    = records[i];
                var id     = rec.Id!.Value;
                var values = valMap.TryGetValue(id, out var v) ? v : [];
                rows[i].SetStyle(cellMap.GetValueOrDefault(id), notify: false);
                rows[i].Fill(_repo, id, values, rec.Title ?? "",
                         rec.CreatedAt ?? "", rec.UpdatedAt ?? "", rec.CreatedBy ?? "", rec.UpdatedBy ?? "");
            }
            RememberCursor(page, data);
        }
        foreach (var rows in _pages.Values)
            foreach (var row in rows) previous.Remove(row.RecordId);
        foreach (var id in previous)
        {
            _styles.Remove(id);
            _relLinks?.ForgetRecord(id);
        }
    }

    // Записи страницы строго смещением (без keyset-курсора) на ОБЩЕМ репозитории — для точечного
    // пере-Fill и синхронного чтения диапазона. В сортированном виде смещению нужна длина головы:
    // берем известную, ждем фоновый счет или считаем здесь (общий контекст, UI-поток).
    private ConstructorRepository.RecordPage LoadRecordsByOffset(int skip, int take)
    {
        if (_sorted is not null && _headCount is null)
            _headCount = _headCountTask is { IsCompletedSuccessfully: true } t ? t.Result
                       : _repo.CountNonEmptyValues(_collectionId, _sorted.FieldId, _excludeHidden);
        return RecordsQuery(skip, take, null, null)(_repo);
    }

    /// <summary>Структурное обновление (создание/удаление/дубль записей): ставит число строк и
    /// СИНХРОННО перестраивает уже загруженные страницы реальными данными (+ страницу 0 — после Reset
    /// грид может прокрутиться в начало), затем шлет Reset. Кеш остается ТЕПЛЫМ, поэтому грид
    /// перерисовывается сразу из него, без заглушек «Загрузка…» — это и убирает мелькание. Применяется
    /// только вне режима списка id (там список пересобирает полный ReloadRows).
    /// <paramref name="count"/> — число строк: точное (вызывающий знает, сколько записей добавилось
    /// или ушло) или оценка (<paramref name="estimate"/>), которую уточнит фоновый счет через
    /// <see cref="SetCount"/>. Считать здесь нельзя: COUNT на 10 млн записей — почти секунда UI-потока
    /// после каждой правки.</summary>
    public void RefreshStructural(int count, bool estimate)
    {
        _dataCount       = _recordIds?.Count ?? Math.Max(0, count);
        _countIsEstimate = estimate && _recordIds is null;
        _headCount       = null;   // состав записей сменился — длина головы сортировки тоже
        _headCountTask   = null;

        if (_repo.NeedsRelationSnapshot) { Reset(); return; }

        // Курсоры keyset устарели (набор/порядок записей сдвинулся) — сбрасываем, чтобы незагруженные
        // страницы грузились смещением; перестроенные ниже заново проставят свои (BuildRows).
        _pageEnd.Clear();
        _pageStart.Clear();

        // Сначала убираем все старые данные. Иначе удаление следующей страницы
        // затрет новую подпись и оформление записи, сдвинутой на предыдущую.
        foreach (var page in _pages.Keys.ToList())
            if (page * PageSize >= _dataCount) DropPage(page);
        _styles.Clear();
        _relLinks?.Clear();
        foreach (var page in _pages.Keys.ToList()) RebuildPageSync(page);
        // Прогреваем страницу 0 на случай прокрутки в начало после Reset — чтобы и там были данные.
        if (_dataCount > 0 && !_pages.ContainsKey(0)) RebuildPageSync(0);

        CollectionChanged?.Invoke(this,
            new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    // Перестраивает страницу реальными строками синхронно (смещение по индексу) — для теплого кеша.
    private void RebuildPageSync(int page)
    {
        var skip = page * PageSize;
        var take = Math.Min(PageSize, _dataCount - skip);
        if (take <= 0) { DropPage(page); return; }

        CancelPageWork(page);
        _pages[page]      = BuildRows(skip, LoadRecordsByOffset(skip, take));   // BuildRows ставит и курсор страницы
        _pageFields[page] = _window;
        _pending.Remove(page);
        _topping.Remove(page);
        if (!_lru.Contains(page)) _lru.AddLast(page);
    }

    private void DropPage(int page)
    {
        EvictPage(page);
        _pageEnd.Remove(page);
        _pageStart.Remove(page);
    }

    private void EvictPage(int page)
    {
        CancelPageWork(page);
        if (_pages.Remove(page, out var removed)) ForgetPageData(removed);
        _pageFields.Remove(page);
        _topping.Remove(page);
        _lru.Remove(page);
        _pending.Remove(page);
    }

    /// <summary>Сбрасывает кеш и сигнализирует сетке о полной перестройке.</summary>
    public void Reset()
    {
        StopLoading();          // отбрасываем фоновые загрузки и дочитки, начатые до сброса
        _pages.Clear();
        _styles.Clear();
        _relLinks?.Clear();
        _pageFields.Clear();
        _topping.Clear();
        _lru.Clear();
        _pageEnd.Clear();
        _pageStart.Clear();
        _pending.Clear();
        _headCount     = null;  // правка значения в колонке сортировки меняет длину головы
        _headCountTask = null;
        CollectionChanged?.Invoke(this,
            new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    // ── IList<T> / IList ──────────────────────────────────────────────────────
    public IEnumerator<TableRowVm> GetEnumerator() =>
        Enumerable.Range(0, Count).Select(i => this[i]).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool IsReadOnly    => true;
    public bool IsFixedSize   => false;
    public bool IsSynchronized => false;
    public object SyncRoot    => this;

    public bool Contains(TableRowVm item) => false;
    public int  IndexOf(TableRowVm item)  => -1;
    public void CopyTo(TableRowVm[] array, int idx) => throw new NotSupportedException();
    public void Add(TableRowVm item)           => throw new NotSupportedException();
    public void Clear()                        => throw new NotSupportedException();
    public void Insert(int i, TableRowVm item) => throw new NotSupportedException();
    public void RemoveAt(int i)                => throw new NotSupportedException();
    public bool Remove(TableRowVm item)        => throw new NotSupportedException();

    object? IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
    int  IList.Add(object? v)         => throw new NotSupportedException();
    bool IList.Contains(object? v)    => false;
    int  IList.IndexOf(object? v)     => -1;
    void IList.Insert(int i, object? v) => throw new NotSupportedException();
    void IList.Remove(object? v)       => throw new NotSupportedException();
    void IList.RemoveAt(int i)         => throw new NotSupportedException();
    void IList.Clear()                 => throw new NotSupportedException();
    void ICollection.CopyTo(Array arr, int idx) => throw new NotSupportedException();
}
