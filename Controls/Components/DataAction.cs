namespace SmartBase.Controls.Components;

/// <summary>Дополнительное действие над записями для общих меню таблицы, сайдбара
/// и страницы записи. Список действий задает вызывающая сторона.</summary>
/// <param name="Title">Как называется в меню.</param>
/// <param name="Run">Что сделать. Список записей — выделенные строки; пустой — вся коллекция.</param>
public sealed record DataAction(string Title, Func<IReadOnlyList<int>, Task> Run);
