namespace SmartBase.Core.Models;

/// <summary>Распознавание сохраненных пользователей удаленного HTTP API.</summary>
public static class LegacyRobotIdentity
{
    /// <summary>Старые роботы сохраняют свою роль и не могут стать администраторами.</summary>
    public static bool IsRobotKey(string? key) =>
        key is not null && key.StartsWith("robot.", StringComparison.OrdinalIgnoreCase);
}
