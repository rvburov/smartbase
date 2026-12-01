namespace SmartBase.Core.Documents;

/// <summary>
/// Единая очередь вызовов PDFium на весь процесс. DocLib.Instance не потокобезопасен;
/// расширение «Водяной знак» выполняет через очередь открытие, отрисовку страниц и закрытие.
/// Блокировка берется на короткие операции, чтобы независимые документы не удерживали ее
/// на весь прогон. Между вызовами документ может оставаться открытым.
/// </summary>
public static class PdfGate
{
    private static readonly object Lock = new();

    /// <summary>Выполнить работу с PDFium, дождавшись своей очереди.</summary>
    public static T Run<T>(Func<T> work)
    {
        lock (Lock) return work();
    }

    /// <summary>То же для работы без результата.</summary>
    public static void Run(Action work)
    {
        lock (Lock) work();
    }
}
