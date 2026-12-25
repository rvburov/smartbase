namespace SmartBase.Views;

/// <summary>
/// Что перечитать на экране после своего коммита в базу (шина <c>ChangeBus</c>). Чистое правило
/// без Avalonia: главное окно снимает состояние частей экрана в <see cref="Screen"/>, получает
/// набор шагов и выполняет их (<c>MainWindow.ApplyLocalChanges</c>). Вынесено из окна ради
/// тестов (<c>RefreshPlanTests</c>): именно здесь сидит риск регрессии — часть, которая сама
/// правила, не должна перечитываться заново; ввод не должен затираться; скрытое не должно
/// трогаться; открытая таблица должна отличать структуру от строк.
///
/// Правило одно: часть экрана перечитывает данные, если читала их РАНЬШЕ коммита
/// (<see cref="IsStale"/>). Отметки ставят сами части — при чтении и после своей правки, уже
/// отраженной на месте, — поэтому автор правки в план не попадает.
/// </summary>
public static class RefreshPlan
{
    /// <summary>Чужая правка в таблице с отбором или сортировкой пересчитывает весь список — не чаще
    /// раза в этот промежуток: коллега, правящий запись за записью, иначе держал бы такой пересчет
    /// на каждом опросе. Свои правки идут без паузы.</summary>
    public const long RemoteFullReloadGapMs = 5000;

    /// <summary>Сколько ждать пересчета всего списка таблицы после чужой правки: 0 — можно сейчас.
    /// <paramref name="lastAt"/> — время прошлого такого пересчета (0 — не было).</summary>
    public static long RemoteFullReloadWait(long lastAt, long now) =>
        lastAt == 0 ? 0 : Math.Max(0, lastAt + RemoteFullReloadGapMs - now);

    /// <summary>Часть экрана читала данные раньше коммита — ей пора перечитать. Равные отметки
    /// и нулевой коммит (коммитов еще не было) — не устарела.</summary>
    public static bool IsStale(long readStamp, long commitStamp) => readStamp < commitStamp;

    [Flags]
    public enum Steps
    {
        None               = 0,
        CalendarSidebar    = 1 << 0,
        TasksSidebar       = 1 << 1,
        ConstructorSidebar = 1 << 2,
        Calendar           = 1 << 3,   // видимый календарь: SetActiveIds → RefreshCurrent
        Tasks              = 1 << 4,   // видимые задачи: SetActiveIds(force) — тихо
        ConstructorRows    = 1 << 5,   // открытая таблица: строки на месте
        ConstructorFull    = 1 << 6,   // открытая таблица: полная пересборка (структура)
        RecordPanel        = 1 << 7,   // открытая панель записи: ReloadFromDb
        Retry              = 1 << 8,   // идет ввод — зайти снова позже с тем же коммитом
        RecordPanelBacklinks = 1 << 11, // блок ссылок открытой панели записи: RefreshBacklinks
    }

    /// <summary>Снимок частей экрана на момент применения коммита ОДНОЙ базы.</summary>
    /// <param name="CommitStamp">Момент коммита (<c>ChangeBus.Now()</c> при его получении).</param>
    /// <param name="Structural">Затронуты группы/коллекции/поля.</param>
    /// <param name="ActiveModule">Показанный раздел: <c>calendar</c>, <c>tasks</c>, <c>constructor</c>, …</param>
    /// <param name="ConstructorShowsDb">Таблица конструктора видна и показывает коллекцию этой базы.</param>
    /// <param name="CellEditing">В таблице открыт редактор ячейки.</param>
    /// <param name="RecordPanelShowsDb">Панель записи открыта и показывает запись этой базы.</param>
    /// <param name="RecordPanelFocused">Фокус ввода в панели записи — человек может печатать.</param>
    /// <param name="RecordPanelBacklinkSource">Коммит этой базы может изменить блок «Ссылаются на эту
    /// запись» открытой панели: это база записи или прочитанная блоком другая база.</param>
    /// <param name="ConstructorLinksDb">Видимая таблица другой базы ссылается на эту свойством «Связь»
    /// (показывает названия ее записей, подстановки, сводки): строки устарели вместе с этой базой.</param>
    public sealed record Screen(
        long   CommitStamp,
        bool   Structural,
        string ActiveModule,
        long   CalendarSidebarStamp,
        long   TasksSidebarStamp,
        long   ConstructorSidebarStamp,
        long   CalendarStamp,
        long   TasksStamp,
        bool   ConstructorShowsDb,
        long   ConstructorStamp,
        bool   CellEditing,
        bool   RecordPanelShowsDb,
        long   RecordPanelStamp,
        bool   RecordPanelFocused,
        bool   RecordPanelBacklinkSource = false,
        long   RecordPanelBacklinksStamp = 0,
        bool   ConstructorLinksDb = false);

    public static Steps After(Screen s)
    {
        var steps = Steps.None;
        var stamp = s.CommitStamp;

        // Группы/коллекции/поля — деревья сайдбаров. Свой раздел их уже перестроил: отметка новее.
        if (s.Structural)
        {
            if (IsStale(s.CalendarSidebarStamp,    stamp)) steps |= Steps.CalendarSidebar;
            if (IsStale(s.TasksSidebarStamp,       stamp)) steps |= Steps.TasksSidebar;
            if (IsStale(s.ConstructorSidebarStamp, stamp)) steps |= Steps.ConstructorSidebar;
        }

        // Видимый агрегатный раздел: календарь и задачи собирают данные всех допущенных баз.
        // Скрытый не трогаем — он перечитает при показе (ShowModule).
        if (s.ActiveModule == "calendar" && IsStale(s.CalendarStamp, stamp)) steps |= Steps.Calendar;
        if (s.ActiveModule == "tasks"    && IsStale(s.TasksStamp,    stamp)) steps |= Steps.Tasks;

        // Открытая таблица этой базы: структура → полная пересборка, записи → строки на месте.
        // Таблица другой базы, которая ссылается на эту, — только строки: ее колонки свои.
        // Открыт редактор ячейки — ввод не затираем, зайдем позже.
        if ((s.ConstructorShowsDb || s.ConstructorLinksDb) && IsStale(s.ConstructorStamp, stamp))
        {
            if (s.CellEditing)                              steps |= Steps.Retry;
            else if (s.Structural && s.ConstructorShowsDb) steps |= Steps.ConstructorFull;
            else                                            steps |= Steps.ConstructorRows;
        }

        // Открытая панель записи этой базы: фокус в ней — человек может печатать, зайдем позже.
        if (s.RecordPanelShowsDb && IsStale(s.RecordPanelStamp, stamp))
        {
            if (s.RecordPanelFocused) steps |= Steps.Retry;
            else                      steps |= Steps.RecordPanel;
        }

        // Ссылки на запись панели: коммит в базе-источнике — своей или другой подключенной.
        // Перечитанная целиком панель читает и их. Пока в панели печатают, коммиты своей базы — это
        // чаще всего сам набор (входящих ссылок он не меняет): ссылки прочитает панель, когда
        // повтор перечитает ее целиком. Ответ из другой базы, пришедший во время ввода, панель
        // применит сама, когда редактор освободится, — повтора ради него нет.
        if (s.RecordPanelBacklinkSource && IsStale(s.RecordPanelBacklinksStamp, stamp) && !steps.Has(Steps.RecordPanel)
            && !(s.RecordPanelShowsDb && s.RecordPanelFocused))
            steps |= Steps.RecordPanelBacklinks;

        return steps;
    }

    public static bool Has(this Steps steps, Steps step) => (steps & step) != 0;

    /// <summary>
    /// Планы одной пачки коммитов по нескольким базам. План считается по каждой базе: боковые
    /// панели перечитывают каждую свою базу. Таблица, панель записи и видимый раздел на экране
    /// одни — их достаточно перечитать один раз на пачку. При чужих правках отметки таблицы и
    /// панели не сравниваются: их двигает и своя запись ячейки (<c>MainWindow.ApplyLocalChanges</c>).
    /// Без пачки правки коллег в N базах, связанных с открытой таблицей, перечитывали бы ее N раз.
    /// </summary>
    public sealed class Round
    {
        private const Steps Sidebars = Steps.CalendarSidebar | Steps.TasksSidebar | Steps.ConstructorSidebar;
        private Steps _steps, _waiting;
        private bool _rowsLocal;

        /// <summary>План одной базы.</summary>
        /// <param name="waiting">План того же экрана без редактора ячейки и фокуса панели:
        /// что отложено до конца ввода. Нужен, только если в плане есть <see cref="Steps.Retry"/>.</param>
        /// <param name="remote">Только чужие правки этой базы.</param>
        public void Add(Steps steps, Steps waiting, bool remote)
        {
            _steps |= steps;
            if (steps.Has(Steps.Retry)) _waiting |= waiting & ~steps;
            if (steps.Has(Steps.ConstructorRows) && !remote) _rowsLocal = true;
        }

        /// <summary>Что выполнить один раз. Полная пересборка таблицы читает и строки, перечитанная
        /// целиком панель — и блок ссылок. Боковые панели сюда не входят.</summary>
        public Steps Run
        {
            get
            {
                var run = _steps & ~Sidebars;
                if (run.Has(Steps.ConstructorFull)) run &= ~Steps.ConstructorRows;
                if (run.Has(Steps.RecordPanel))     run &= ~Steps.RecordPanelBacklinks;
                return run;
            }
        }

        /// <summary>Что ждет конца ввода в таблице или панели записи.</summary>
        public Steps Waiting => _steps.Has(Steps.Retry) ? _waiting : Steps.None;

        /// <summary>Строки таблицы просят только чужие правки: пересчет всего списка — с паузой
        /// <see cref="RemoteFullReloadGapMs"/>. Своя правка в той же пачке перечитывает сразу.</summary>
        public bool RowsRemote => !_rowsLocal;
    }
}
