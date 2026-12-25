using System.Data;
using System.Data.Common;
using SmartBase.Database;

namespace SmartBase.Tests.Benchmarks;

/// <summary>Отдельная проба доступности не подменяет контроль соединения каждого участника.</summary>
internal sealed class MultiUserConnectionMonitor(string path)
{
    private readonly List<DbHealthMonitor.ProbeOutcome> _probes = [];

    internal IDisposable Watch(DbConnection connection, MultiUserClient client) =>
        new Session(connection, client);

    private sealed class Session : IDisposable
    {
        private readonly DbConnection _connection;
        private readonly MultiUserClient _client;

        internal Session(DbConnection connection, MultiUserClient client)
        {
            _connection = connection;
            _client = client;
            connection.StateChange += OnStateChanged;
        }

        private void OnStateChanged(object? sender, StateChangeEventArgs e)
        {
            if (e.CurrentState is ConnectionState.Closed or ConnectionState.Broken)
                Interlocked.Increment(ref _client.Interruptions);
        }

        public void Dispose()
        {
            // Владелец контекста штатно закрывает соединение после выхода из этого блока.
            _connection.StateChange -= OnStateChanged;
            if (_connection.State != ConnectionState.Open && _client.Interruptions == 0)
                _client.Interruptions++;
        }
    }

    internal void Probe() => _probes.Add(DbHealthMonitor.Probe(path, TimeSpan.FromSeconds(5)));

    internal IEnumerable<MultiUserCheck> Checks(MultiUserClient[] clients)
    {
        var interrupted = clients.Count(c => c.Interruptions > 0);
        var failed = _probes.Count(p => p != DbHealthMonitor.ProbeOutcome.Ok);
        yield return new("Сессии сохранили исходные подключения до конца работы",
            interrupted == 0 && clients.All(c => c.Connected), $"с разрывом {interrupted}, не открыто {clients.Count(c => !c.Connected)}");
        yield return new("Пробы доступности базы во время нагрузки и после нее успешны",
            _probes.Count >= 2 && failed == 0, $"неуспешных проб {failed} из {_probes.Count}");
        Console.WriteLine($"Сессий с разрывом {interrupted}, проб {_probes.Count}, неуспешных {failed}");
    }

    internal object Report(MultiUserClient[] clients) => new
    {
        InterruptedClients = clients.Count(c => c.Interruptions > 0),
        OpenFailures = clients.Count(c => !c.Connected),
        BusyErrors = clients.Count(c => c.Failure?.Kind == "busy"),
        Timeouts = clients.Count(c => c.Failure?.Kind == "timeout"),
        UnavailableErrors = clients.Count(c => c.Failure?.Kind == "unavailable"),
        Probes = _probes.Select(p => p.ToString()).ToArray(),
    };
}
