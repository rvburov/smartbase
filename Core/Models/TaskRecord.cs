namespace SmartBase.Core.Models;

public class TaskRecord
{
    // Для показа списка копии не нужны. Запоминаем исходные поля при первой
    // правке загруженной задачи.
    private bool _loaded;
    private TaskRecord? _original;
    internal TaskRecord? Original => _original ?? (_loaded ? this : null);

    internal TaskRecord TrackEdits(TaskRecord? source = null)
    {
        _loaded = true;
        _original = (source?.Original ?? source)?.Copy();
        return this;
    }

    internal TaskRecord Copy()
    {
        var copy = (TaskRecord)MemberwiseClone();
        copy._loaded = false;
        copy._original = null;
        return copy;
    }

    private void Changing()
    {
        if (_loaded) _original ??= Copy();
    }

    internal void Accept(TaskRecord saved)
    {
        _loaded = false;
        (Id, CollectionId, ExecFieldId) = (saved.Id, saved.CollectionId, saved.ExecFieldId);
        (Title, Description) = (saved.Title, saved.Description);
        (Executor, Assigner, Status) = (saved.Executor, saved.Assigner, saved.Status);
        (DueFieldId, DueStart, DueEnd, AllDay) = (saved.DueFieldId, saved.DueStart, saved.DueEnd, saved.AllDay);
        TrackEdits();
    }

    public int       DbId           { get; set; }   // владелец-БД (мульти-маунт); 0 = по умолчанию
    public int?      Id             { get; set; }
    // User-поле (IsTaskExec), из которого получена задача. Одна запись может давать несколько
    // задач (по включенному полю-исполнителю), поэтому задача опознается парой (Id, ExecFieldId).
    public int       ExecFieldId    { get; set { Changing(); field = value; } }
    public string    Title          { get; set { Changing(); field = value; } } = "";
    // Для показа — первая непустая строка названия (см. TitleText): карточка задачи
    // рисует название одним блоком.
    public string    DisplayTitle   => TitleText.FirstLine(Title) is { Length: > 0 } line
                                           ? line : CalendarRecord.UntitledPlaceholder;
    public string    Description    { get; set { Changing(); field = value; } } = "";
    public string    Executor       { get; set { Changing(); field = value; } } = "";
    public string    Assigner       { get; set { Changing(); field = value; } } = "";
    public string    Status         { get; set { Changing(); field = value; } } = "";
    // Срок — первая (по началу) календарная дата записи (поле-дата с IsCalStart); null = «без даты».
    public DateTime? DueStart       { get; set { Changing(); field = value; } }
    public DateTime? DueEnd         { get; set { Changing(); field = value; } }
    public bool      AllDay         { get; set { Changing(); field = value; } } = false;
    public int?      DueFieldId     { get; set { Changing(); field = value; } }
    public int?      CollectionId   { get; set { Changing(); field = value; } }
    public string    CollectionName { get; set; } = "";
    public string    Color          { get; set; } = "#007AFF";
}
