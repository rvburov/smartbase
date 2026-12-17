using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace SmartBase.Controls.Components;

// Иконки типов свойств (lucide, сетка 24×24) — единый источник для диалога
// создания/изменения свойства и заголовков колонок таблицы.
// Геометрия берется из общего словаря Assets/Styles/Icons.axaml.
public static class FieldTypeIcons
{
    private static Geometry? Icon(string key) =>
        Application.Current!.TryFindResource(key, out var res) && res is Geometry g ? g : null;

    // Геометрия по коду типа поля (case-sensitive).
    // Неизвестный/системный тип → null (иконку не рисуем).
    public static Geometry? ForType(string? fieldType) => KeyForType(fieldType) is { } key ? Icon(key) : null;

    public static string? KeyForType(string? fieldType) => fieldType switch
    {
        "text"     => "IconFieldText",
        "number"   => "IconFieldNumber",
        "date"     => "IconCalendarDate",
        "select"   => "IconFieldSelect",
        "status"   => "IconFieldStatus",
        "multiselect" => "IconFieldMultiSelect",
        "checkbox" => "IconFieldCheckbox",
        "url"      => "IconFieldUrl",
        "file"     => "IconFieldFile",
        "relation" => "IconFieldRelation",
        "lookup"   => "IconFieldRelation",
        "rollup"   => "IconFieldNumber",
        "user"     => "IconUser",
        // Вычисляемые типы: значение авто из метаданных записи. Иконку переиспользуем
        // (дата — календарь, пользователь — человек), различаются подписью.
        "created_at" or "updated_at" => "IconCalendarDate",
        "date_period" => "IconClock",
        "created_by" or "updated_by" => "IconUser",
        _          => null,
    };

    // Кисть значка в Colors.axaml: по цвету тип виден раньше, чем прочитан заголовок. Статус —
    // зеленый, число и дата — желтый, файл и пользователь — фиолетовый, остальные — голубой.
    public static string BrushKey(string? iconKey) => iconKey switch
    {
        "IconFieldStatus"                                      => "BrushGreen",
        "IconFieldNumber" or "IconCalendarDate" or "IconClock" => "BrushOrange",
        "IconFieldFile" or "IconUser"                          => "BrushViolet",
        _                                                      => "BrushCyan",
    };
}
