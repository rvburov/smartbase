namespace SmartBase.Core.Models;

public class CalendarRecord
{
    // Для показа списка копии не нужны. Запоминаем исходные поля при первой
    // правке, в том числе при перетаскивании уже показанного события.
    private bool _loaded;
    private CalendarRecord? _original;
    internal CalendarRecord? Original => _original ?? (_loaded ? this : null);

    internal CalendarRecord TrackEdits(CalendarRecord? source = null)
    {
        _loaded = true;
        _original = (source?.Original ?? source)?.Copy();
        return this;
    }

    internal CalendarRecord Copy()
    {
        var copy = (CalendarRecord)MemberwiseClone();
        copy._loaded = false;
        copy._original = null;
        return copy;
    }

    private void Changing()
    {
        if (_loaded) _original ??= Copy();
    }

    internal void Accept(CalendarRecord saved)
    {
        _loaded = false;
        (Id, CollectionId, FieldId) = (saved.Id, saved.CollectionId, saved.FieldId);
        (Title, Description) = (saved.Title, saved.Description);
        (StartDt, EndDt, AllDay) = (saved.StartDt, saved.EndDt, saved.AllDay);
        TrackEdits();
    }

    public const string UntitledPlaceholder = TitleText.Placeholder;

    public int      DbId           { get; set; }   // владелец-БД (мульти-маунт); 0 = по умолчанию
    public int?     Id             { get; set; }
    // Поле-дата, из которого получено событие. Одна запись может давать несколько событий
    // (по полю на каждую видимую дату), поэтому событие опознается парой (Id, FieldId).
    public int      FieldId        { get; set { Changing(); field = value; } }
    public string   Title          { get; set { Changing(); field = value; } } = "";
    // Для показа — первая непустая строка названия (см. TitleText): плашка события и строка
    // списка рисуют название одним блоком, многострочный текст в них наезжает сам на себя.
    public string   DisplayTitle   => TitleText.FirstLine(Title) is { Length: > 0 } line
                                          ? line : UntitledPlaceholder;
    public DateTime StartDt        { get; set { Changing(); field = value; } }
    public DateTime EndDt          { get; set { Changing(); field = value; } }
    public string   Description    { get; set { Changing(); field = value; } } = "";
    public bool     AllDay         { get; set { Changing(); field = value; } } = false;
    public int?     CollectionId   { get; set { Changing(); field = value; } }
    public string   CollectionName { get; set; } = "";
    public string   Color          { get; set; } = "#007AFF";
}
