namespace SmartBase.Tests.Unit;

/// <summary>Приложение не открывает внешние каналы обмена. Сетевые исключения PostgreSQL
/// перечислены поименно, а анализатор проверяет обращения через псевдонимы и var.</summary>
public sealed class OneDoorOutwardTests
{
    /// <summary>Папки с кодом приложения. Tests/ не сканируется.</summary>
    private static readonly string[] SourceDirs =
    [
        "Controls", "Core", "Database", "Extensions", "Logging", "Notifications",
        "Settings", "Setup", "Utils", "ViewModels", "Views",
    ];

    private static readonly string[] OutboundTypes =
    [
        "HttpClient", "HttpRequestMessage", "HttpWebRequest", "WebRequest", "WebClient",
        "SmtpClient", "System.Net.Http", "ClientWebSocket",
    ];

    private static readonly string[] SocketTypes =
    [
        "System.Net.Sockets", "TcpClient", "new Socket",
    ];

    private static readonly string[] ListenerTypes = ["HttpListener", "TcpListener"];

    /// <summary>Подключение к собственной базе и распознавание сетевой ошибки сохраняются.</summary>
    private static readonly string[] SocketsAllowedIn =
    [
        Path.Combine("Utils", "PgServerProbe.cs"),
        Path.Combine("Database", "DbHealthMonitor.cs"),
        Path.Combine("Database", "PgErrors.cs"),
    ];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SmartBase.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static IEnumerable<(string Path, string Text)> Sources(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly))
            yield return (Path.GetRelativePath(root, file), File.ReadAllText(file));

        foreach (var dir in SourceDirs)
        {
            var path = Path.Combine(root, dir);
            if (!Directory.Exists(path)) continue;
            foreach (var file in Directory.EnumerateFiles(path, "*.cs", SearchOption.AllDirectories))
                yield return (Path.GetRelativePath(root, file), File.ReadAllText(file));
        }
    }

    [Fact]
    public void Application_has_no_outbound_exchange_clients()
    {
        var offenders = Sources(RepoRoot())
            .SelectMany(f => OutboundTypes.Where(type => f.Text.Contains(type, StringComparison.Ordinal))
                .Select(type => $"{f.Path}: {type}"))
            .ToList();

        Assert.True(offenders.Count == 0, "Внешний сетевой клиент:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void Application_has_no_incoming_network_listener()
    {
        var offenders = Sources(RepoRoot())
            .SelectMany(f => ListenerTypes.Where(type => f.Text.Contains(type, StringComparison.Ordinal))
                .Select(type => $"{f.Path}: {type}"))
            .ToList();

        Assert.True(offenders.Count == 0, "Сетевой слушатель:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void Raw_sockets_live_only_in_the_postgres_files()
    {
        var offenders = Sources(RepoRoot())
            .Where(f => !SocketsAllowedIn.Contains(f.Path))
            .SelectMany(f => SocketTypes.Where(type => f.Text.Contains(type, StringComparison.Ordinal))
                .Select(type => $"{f.Path}: {type}"))
            .ToList();

        Assert.True(offenders.Count == 0,
            "Сырой сокет вне файлов PostgreSQL:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void Socket_exceptions_point_at_files_that_exist()
    {
        var root = RepoRoot();
        foreach (var relative in SocketsAllowedIn)
            Assert.True(File.Exists(Path.Combine(root, relative)),
                $"В списке исключений указан несуществующий файл: {relative}");
    }

    private const string Suppression = "#pragma warning disable RS0030";

    [Fact]
    public void Banned_api_analyzer_is_wired_into_the_project()
    {
        var root = RepoRoot();
        var project = File.ReadAllText(Path.Combine(root, "SmartBase.csproj"));
        Assert.Contains("Microsoft.CodeAnalysis.BannedApiAnalyzers", project, StringComparison.Ordinal);
        Assert.Contains("<AdditionalFiles Include=\"BannedSymbols.txt\" />", project, StringComparison.Ordinal);
        Assert.Contains("RS0030", project, StringComparison.Ordinal);
        Assert.Contains("<WarningsAsErrors>", project, StringComparison.Ordinal);

        var banned = File.ReadAllText(Path.Combine(root, "BannedSymbols.txt"));
        foreach (var symbol in new[]
        {
            "T:System.Net.Http.HttpClient;", "T:System.Net.Sockets.Socket;",
            "T:System.Net.HttpListener;", "T:System.Net.Dns;",
        })
            Assert.Contains(symbol, banned, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_postgres_probe_suppresses_the_network_analyzer()
    {
        var found = Sources(RepoRoot())
            .Where(f => f.Text.Contains(Suppression, StringComparison.Ordinal))
            .Select(f => f.Path)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        Assert.Equal([Path.Combine("Utils", "PgServerProbe.cs")], found);
    }
}
