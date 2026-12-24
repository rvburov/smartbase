using SmartBase.Core.Models;
using SmartBase.Utils;

namespace SmartBase.Core.Search;

/// <summary>Свойство коллекции для поиска: тип, настройка показа и пункты списка. Роли в
/// разделах: дата начала события календаря (<see cref="IsCalStart"/>), исполнитель задачи
/// (<see cref="IsTaskExec"/>) и ее стадия (<see cref="IsTaskStatus"/>) — по ним у записи значки
/// «Календаря» и «Задач».</summary>
public sealed record SearchFieldSource(int Id, string Name, string FieldType, string ConfigJson, bool IsDescription,
                                       IReadOnlyList<string> Options, bool IsCalStart = false, bool IsTaskExec = false,
                                       bool IsTaskStatus = false)
{
    private NumberFormat? _number;
    private string? _separator;

    public NumberFormat Number => _number ??= NumberFormatValue.FromConfig(ConfigJson);
    public string Separator => _separator ??= MultiSelectValue.SeparatorFromConfig(ConfigJson);

    /// <summary>Значение хранится в db_field_values и в нем ищет поиск. Чекбокс, связь и
    /// вычисляемые по связи и датам значения не ищутся: их текста нет в базе.</summary>
    public bool StoresText => FieldType is "text" or "url" or "select" or "status" or "user"
                                        or "number" or "date" or "multiselect" or "file";

    /// <summary>Значение в JSON: мультисписок и несколько файлов. Кириллица в нем закодирована.</summary>
    public bool StoresJson => FieldType is "multiselect" or "file";

    /// <summary>Значение — колонка самой записи (кто и когда создал и изменил).</summary>
    public bool IsAudit => FieldTypeInfo.IsAuditComputed(FieldType);

    public bool Searchable => StoresText || IsAudit;
}

public sealed record SearchGroupSource(int Id, string Name, int? ParentId);

/// <summary>Коллекция базы. <see cref="CanView"/> — право просмотра: без него в поиске есть
/// только ее название, как замок в дереве, а свойств и записей нет.</summary>
public sealed record SearchCollectionSource(int Id, string Name, int? GroupId, bool CanView,
                                            IReadOnlyList<SearchFieldSource> Fields);

/// <summary>Строение одной базы для поиска: группы, коллекции, свойства, люди базы и сколько в ней
/// записей, которые видно (<see cref="Records"/>; считается не дальше
/// <see cref="SearchCatalog.RecordCountLimit"/>).</summary>
public sealed record SearchBaseSource(int DbId, string Name, IReadOnlyList<SearchGroupSource> Groups,
                                      IReadOnlyList<SearchCollectionSource> Collections, IReadOnlyList<string> Users,
                                      int Records = 0);

/// <summary>Запись, прочитанная из базы: колонки и сырые значения свойств.</summary>
public sealed record SearchRecordRow(int Id, int CollectionId, int Position, string Title,
                                     string CreatedAt, string UpdatedAt, string CreatedBy, string UpdatedBy,
                                     IReadOnlyDictionary<int, string> Values);

/// <summary>
/// Что ищет поиск: группы, коллекции и свойства всех подключенных баз (строение читается целиком,
/// оно маленькое) и записи (их ищет база, <see cref="SearchPlanner"/>). Здесь же из строк базы
/// собираются <see cref="SearchItem"/> записей: значения в том виде, в каком их видит человек.
/// </summary>
public sealed class SearchCatalog
{
    public const string TitleName = "Название";

    private readonly Dictionary<(int DbId, int CollectionId), CollectionPlace> _places = new();

    public IReadOnlyList<SearchBaseSource> Bases { get; }
    /// <summary>Группы, коллекции и свойства всех баз в порядке дерева.</summary>
    public IReadOnlyList<SearchItem> StructureItems { get; }
    public SearchVocabulary Vocabulary { get; }
    /// <summary>Подключено больше одной базы: в пути найденного нужна база.</summary>
    public bool ManyBases => Bases.Count > 1;

    public static IReadOnlyList<SearchKindInfo> Kinds { get; } =
    [
        new(SearchKind.Group, "Группы", "IconFolder", "по названию", "по названию"),
        new(SearchKind.Collection, "Коллекции", "IconCollection", "по названию", "по названию"),
        new(SearchKind.Property, "Свойства", "IconSliders", "название и тип",
            "по названию и типу («Дата», «Файл», «Пользователь»\u2026)"),
        new(SearchKind.Record, "Записи", "IconFileText", "все значения",
            "по названию и значениям всех свойств (текст, числа, даты, статусы, люди, файлы и описание)"),
    ];

    public static SearchKindInfo Kind(SearchKind kind) => Kinds[(int)kind];

    /// <summary>До скольких записей база считает их для плитки «Записи» пустой панели. Точный счет
    /// большой базы — секунды (на сетевой папке дольше), а открывается панель часто; больше этого
    /// панель пишет «10 000+».</summary>
    public const int RecordCountLimit = 10_000;

    /// <summary>Сколько записей во всех базах в коллекциях, которые видно. Если в какой-то базе
    /// счет дошел до предела (<see cref="RecordCountCapped"/>), записей столько или больше.</summary>
    public int RecordCount => Bases.Sum(b => b.Records);

    /// <summary>Счет записей хотя бы одной базы остановился на <see cref="RecordCountLimit"/>.</summary>
    public bool RecordCountCapped => Bases.Any(b => b.Records >= RecordCountLimit);

    private sealed record CollectionPlace(SearchBaseSource Base, SearchCollectionSource Collection,
                                          IReadOnlyList<string> Groups, int Order);

    public SearchCatalog(IReadOnlyList<SearchBaseSource> bases)
    {
        Bases = bases;
        var items = new List<SearchItem>();
        var order = 0;
        foreach (var source in bases)
        {
            var groupsById = source.Groups.ToDictionary(g => g.Id);
            var children = source.Groups.ToLookup(g => g.ParentId);
            var collections = source.Collections.ToLookup(c => c.GroupId);

            void AddCollection(SearchCollectionSource collection, IReadOnlyList<string> groups)
            {
                var place = new CollectionPlace(source, collection, groups, order);
                _places[(source.DbId, collection.Id)] = place;
                var fields = collection.Fields;
                items.Add(new SearchItem
                {
                    Kind = SearchKind.Collection, DbId = source.DbId, Id = collection.Id, Title = collection.Name,
                    Fields = [new SearchField { Key = SearchField.TitleKey, Name = TitleName, Text = SearchText.Collapse(collection.Name) }],
                    BaseName = source.Name, Groups = groups, Collection = collection.Name, CollectionId = collection.Id,
                    Info = collection.CanView ? Plural.Count(fields.Count + 1, "свойство", "свойства", "свойств") : "нет доступа",
                    Order = order++,
                });
                if (!collection.CanView) return;
                foreach (var field in fields)
                {
                    var type = FieldTypeInfo.Label(field.FieldType);
                    items.Add(new SearchItem
                    {
                        Kind = SearchKind.Property, DbId = source.DbId, Id = field.Id, Title = field.Name,
                        Fields =
                        [
                            new SearchField { Key = SearchField.TitleKey, Name = TitleName, Text = SearchText.Collapse(field.Name) },
                            new SearchField { Key = SearchField.TypeKey, Name = "Тип", Text = type },
                        ],
                        BaseName = source.Name, Groups = groups, Collection = collection.Name, CollectionId = collection.Id,
                        Info = type, FieldType = field.FieldType, Order = order++,
                    });
                }
            }

            void AddGroup(SearchGroupSource group, IReadOnlyList<string> parents)
            {
                var chain = parents.Append(group.Name).ToList();
                items.Add(new SearchItem
                {
                    Kind = SearchKind.Group, DbId = source.DbId, Id = group.Id, Title = group.Name,
                    Fields = [new SearchField { Key = SearchField.TitleKey, Name = TitleName, Text = SearchText.Collapse(group.Name) }],
                    BaseName = source.Name, Groups = chain,
                    Info = Plural.Count(CountCollections(group.Id), "коллекция", "коллекции", "коллекций"),
                    Order = order++,
                });
                foreach (var child in children[group.Id]) AddGroup(child, chain);
                foreach (var collection in collections[group.Id]) AddCollection(collection, chain);
            }

            int CountCollections(int groupId) =>
                collections[groupId].Count() + children[groupId].Sum(child => CountCollections(child.Id));

            // Группа с потерянным родителем стоит в корне, как ее показывает дерево.
            foreach (var group in source.Groups.Where(g => g.ParentId is null || !groupsById.ContainsKey(g.ParentId.Value)))
                AddGroup(group, []);
            foreach (var collection in source.Collections.Where(c => c.GroupId is null || !groupsById.ContainsKey(c.GroupId.Value)))
                AddCollection(collection, []);
        }
        StructureItems = items;
        Vocabulary = SearchVocabulary.Build(bases, items);
    }

    /// <summary>Группы коллекции от корня (пусто — коллекция в корне базы).</summary>
    public IReadOnlyList<string> GroupsOf(int dbId, int collectionId) =>
        _places.TryGetValue((dbId, collectionId), out var place) ? place.Groups : [];

    public SearchCollectionSource? Collection(int dbId, int collectionId) =>
        _places.TryGetValue((dbId, collectionId), out var place) ? place.Collection : null;

    /// <summary>Запись в виде, в каком ее ищет и показывает поиск. null — коллекции нет в строении
    /// (удалили, пока шел поиск) или нет права ее просмотра.</summary>
    public SearchItem? Record(int dbId, SearchRecordRow row)
    {
        if (!_places.TryGetValue((dbId, row.CollectionId), out var place) || !place.Collection.CanView) return null;
        var fields = new List<SearchField>
        {
            new() { Key = SearchField.TitleKey, Name = TitleName, Text = SearchText.Collapse(row.Title) },
        };
        foreach (var field in place.Collection.Fields)
        {
            if (RecordField(field, row) is { } value) fields.Add(value);
        }
        return new SearchItem
        {
            Kind = SearchKind.Record, DbId = dbId, Id = row.Id, Title = fields[0].Text, Fields = fields,
            BaseName = place.Base.Name, Groups = place.Groups, Collection = place.Collection.Name,
            CollectionId = row.CollectionId,
            Order = ((long)place.Order << 32) + Math.Max(0, row.Position),
            Calendar = CalendarMark(place.Collection, row),
            Task = TaskMark(place.Collection, row),
        };
    }

    // Событие календаря — запись с датой в поле начала события; день и время — первой такой даты
    // по порядку свойств, как ее показывает календарь.
    private static SearchCalendarMark? CalendarMark(SearchCollectionSource collection, SearchRecordRow row)
    {
        foreach (var field in collection.Fields)
        {
            if (!field.IsCalStart || !row.Values.TryGetValue(field.Id, out var value)) continue;
            if (DateValue.TryParse(value, out var date))
                return new SearchCalendarMark(field.Id, date.Start, date.Start.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture));
        }
        return null;
    }

    // Задача — запись с исполнителем; в подсказке фамилия первого исполнителя и стадия задачи.
    private static SearchTaskMark? TaskMark(SearchCollectionSource collection, SearchRecordRow row)
    {
        foreach (var field in collection.Fields)
        {
            if (!field.IsTaskExec || !row.Values.TryGetValue(field.Id, out var value) || string.IsNullOrWhiteSpace(value)) continue;
            var surname = value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
            var stage = collection.Fields.FirstOrDefault(f => f.IsTaskStatus) is { } status
                        && row.Values.TryGetValue(status.Id, out var shown) && !string.IsNullOrWhiteSpace(shown) ? shown.Trim() : null;
            return new SearchTaskMark(field.Id, stage is null ? surname : surname + ", " + stage);
        }
        return null;
    }

    // Значение свойства записи, как его видит человек: дата «05.12.2026 11:00», число в формате
    // столбца, мультисписок через свой разделитель, файл — именем, описание — без разметки.
    // Хранимый вид остается в Alt: «2026-12-05» и «1500» тоже находят запись.
    private static SearchField? RecordField(SearchFieldSource field, SearchRecordRow row)
    {
        var key = field.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (field.IsAudit)
        {
            var raw = field.FieldType switch
            {
                "created_at" => row.CreatedAt,
                "updated_at" => row.UpdatedAt,
                "created_by" => row.CreatedBy,
                _            => row.UpdatedBy,
            };
            if (string.IsNullOrEmpty(raw)) return null;
            var shown = FieldTypeInfo.FormatComputedDisplay(raw, field.FieldType);
            return new SearchField
            {
                Key = key, Name = field.Name, FieldType = field.FieldType, FieldId = field.Id, Text = SearchText.Collapse(shown),
                Alt = shown == raw ? null : raw,
            };
        }
        if (!field.StoresText || !row.Values.TryGetValue(field.Id, out var value) || string.IsNullOrEmpty(value)) return null;
        string text;
        string? alt = null;
        switch (field.FieldType)
        {
            case "date":
                text = CellDisplayText.Of("date", value, NumberFormat.Default, "");
                alt = value;
                break;
            case "number":
                text = NumberFormatValue.Format(value, field.Number);
                alt = value;
                break;
            case "multiselect":
                text = MultiSelectValue.Display(value, field.Separator);
                break;
            case "file":
                text = FileValue.DisplayName(value);
                break;
            default:
                text = field.IsDescription ? MarkdownUtils.StripMarkdown(value) : value;
                break;
        }
        text = SearchText.Collapse(text);
        if (text.Length == 0) return null;
        return new SearchField
        {
            Key = key, Name = field.Name, FieldType = field.FieldType, FieldId = field.Id, Text = text,
            Alt = alt is null || alt == text ? null : alt,
        };
    }

    /// <summary>Поля записи для узнавания, когда совпало только название: статус (или список) и дата.</summary>
    public static IReadOnlyList<SearchField> Recognition(SearchItem record)
    {
        var status = record.Fields.FirstOrDefault(f => f.FieldType == "status")
                     ?? record.Fields.FirstOrDefault(f => f.FieldType == "select");
        var date = record.Fields.FirstOrDefault(f => f.FieldType == "date");
        return new[] { status, date }.OfType<SearchField>().ToList();
    }
}
