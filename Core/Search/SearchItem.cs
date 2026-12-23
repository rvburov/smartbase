namespace SmartBase.Core.Search;

/// <summary>Что нашел поиск, в порядке разделов панели: от групп дерева к записям.</summary>
public enum SearchKind { Group, Collection, Property, Record }

/// <summary>Раздел панели: название, значок и где ищет поиск (пояснение при пустом запросе).</summary>
public sealed record SearchKindInfo(SearchKind Kind, string Title, string Icon, string Where);

/// <summary>Пример уточнения запроса: что значит и как пишется. Щелчок по строке выполняет пример.</summary>
public sealed record SearchRefinement(string Title, string Example);

/// <summary>
/// Текст, в котором ищет поиск: название, тип свойства или значение свойства записи.
/// <see cref="Text"/> — как его видит человек (дата «05.12.2026», число в формате столбца),
/// <see cref="Alt"/> — как он хранится («2026-12-05», «1500»): запрос находит оба.
/// </summary>
public sealed record SearchField
{
    /// <summary>«title», «type» или номер свойства коллекции.</summary>
    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string Text { get; init; }
    public string? Alt { get; init; }
    /// <summary>Тип свойства: по нему панель рисует значок.</summary>
    public string FieldType { get; init; } = "text";
    /// <summary>Номер свойства коллекции; у названия записи — null.</summary>
    public int? FieldId { get; init; }
    /// <summary>Служебное поле условия места: в пояснении «где совпало» не показывается.</summary>
    public bool Hidden { get; init; }

    public bool Contains(string? term) =>
        SearchText.Contains(Text, term) || Alt is not null && SearchText.Contains(Alt, term);

    public const string TitleKey = "title";
    public const string TypeKey = "type";
}

/// <summary>
/// Найденное: группа, коллекция, свойство или запись одной базы. Путь — база и группы
/// (с вложенными), у свойства и записи еще коллекция. По <see cref="Order"/> найденное идет в
/// порядке дерева, у записей — в порядке таблицы коллекции.
/// </summary>
public sealed record SearchItem
{
    public required SearchKind Kind { get; init; }
    public required int DbId { get; init; }
    /// <summary>Номер группы, коллекции, свойства или записи.</summary>
    public required int Id { get; init; }
    public required string Title { get; init; }
    public required IReadOnlyList<SearchField> Fields { get; init; }
    public string BaseName { get; init; } = "";
    /// <summary>Группы от корня. У группы — она сама последней.</summary>
    public IReadOnlyList<string> Groups { get; init; } = [];
    /// <summary>Коллекция свойства или записи, у коллекции — она сама.</summary>
    public string Collection { get; init; } = "";
    public int CollectionId { get; init; }
    /// <summary>Вторая строка у группы, коллекции и свойства: что это и сколько в нем.</summary>
    public string Info { get; init; } = "";
    /// <summary>Тип свойства (ключ): значок строки свойства.</summary>
    public string FieldType { get; init; } = "";
    public long Order { get; init; }
    /// <summary>Запись — еще и событие «Календаря» (есть дата начала события).</summary>
    public SearchCalendarMark? Calendar { get; init; }
    /// <summary>Запись — еще и задача (есть исполнитель).</summary>
    public SearchTaskMark? Task { get; init; }

    /// <summary>Ключ строки: одна и та же запись, найденная дважды, в списке одна.</summary>
    public string Key => $"{Kind}:{DbId}:{Id}";

    /// <summary>Путь в дереве до найденного, без него самого: база, группы и коллекция.
    /// У группы путь — база и родительские группы.</summary>
    public IReadOnlyList<string> Path(bool withBase)
    {
        var path = new List<string>();
        if (withBase && BaseName.Length > 0) path.Add(BaseName);
        path.AddRange(Kind == SearchKind.Group ? Groups.Take(Groups.Count - 1) : Groups);
        if (Kind is SearchKind.Property or SearchKind.Record && Collection.Length > 0) path.Add(Collection);
        return path;
    }
}

/// <summary>Событие календаря, которым запись видна в «Календаре»: поле начала, дата и время
/// начала, подсказка значка — день события.</summary>
public sealed record SearchCalendarMark(int FieldId, DateTime Start, string Text);

/// <summary>Задача, которой запись видна в «Задачах»: поле-исполнитель (ключ задачи вместе с
/// записью), подсказка значка — «фамилия, стадия».</summary>
public sealed record SearchTaskMark(int ExecFieldId, string Text);

/// <summary>Совпадение: что найдено, в каких полях и по каким словам.</summary>
public sealed record SearchHit(SearchItem Item, IReadOnlyList<SearchField> Evidence, IReadOnlyList<string> Terms, int Score);
