using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using MySqlConnector;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The reads of the MySQL job storage, as few batched statements served by the indexes of the tables of
/// Hangfire.MySqlStorage. They only read, with no lock.
/// </summary>
internal sealed class MySqlJobStoreReader(string connectionString, string tablesPrefix) : IJobStoreReader
{
    // Larger than any id column of the tables can hold
    private const int NoLimit = int.MaxValue;

    private readonly string _job = HangfireMySql.Table(tablesPrefix, "Job");
    private readonly string _state = HangfireMySql.Table(tablesPrefix, "State");
    private readonly string _queue = HangfireMySql.Table(tablesPrefix, "JobQueue");
    private readonly string _parameter = HangfireMySql.Table(tablesPrefix, "JobParameter");
    private readonly string _hash = HangfireMySql.Table(tablesPrefix, "Hash");

    // MySQL would compare a text like "12x" with the number 12
    public bool IsJobId(string id) => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    // The queue table has no index on the job id, and it holds only the jobs that wait or run: it leads the join. A job
    // that was deleted while queued keeps its entry until a worker takes it, hence the state of the job
    public IReadOnlyList<QueueFacts> Queues() => Query(
        $"SELECT q.Queue, COUNT(DISTINCT j.Id), MIN(s.CreatedAt) FROM {_queue} q " +
        $"STRAIGHT_JOIN {_job} j ON j.Id = q.JobId AND j.StateName = '{EnqueuedState.StateName}' " +
        $"STRAIGHT_JOIN {_state} s ON s.Id = j.StateId GROUP BY q.Queue",
        null, row => new QueueFacts(row.GetString(0), row.GetInt64(1), Time(row, 2)));

    public IReadOnlyDictionary<string, long> StateCounts(IReadOnlyCollection<string> states)
    {
        var filter = states.Count == 0 ? "StateName IS NOT NULL" : $"StateName IN ({Names(states.Count)})";
        return Query($"SELECT StateName, COUNT(*) FROM {_job} WHERE {filter} GROUP BY StateName",
                command => Bind(command, states), row => (State: row.GetString(0), Count: row.GetInt64(1)))
            .ToDictionary(r => r.State, r => r.Count, StringComparer.Ordinal);
    }

    // The id of the current state grows with every state change, so it orders the jobs by their last one
    public IReadOnlyList<MonitoredJob> InState(string state, int from, int count) => Read(
        $"SELECT Id FROM {_job} WHERE StateName = @state ORDER BY StateId DESC LIMIT @from, @count",
        command =>
        {
            command.Parameters.AddWithValue("@state", state);
            command.Parameters.AddWithValue("@from", from);
            command.Parameters.AddWithValue("@count", count < 0 ? NoLimit : count);
        });

    public IReadOnlyList<MonitoredJob> Jobs(IReadOnlyCollection<string> ids)
    {
        var numbers = ids.Where(IsJobId).ToList();
        return numbers.Count == 0
            ? []
            : Read($"SELECT Id FROM {_job} WHERE Id IN ({Names(numbers.Count)})", command => Bind(command, numbers));
    }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Hashes(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
            return new Dictionary<string, IReadOnlyDictionary<string, string>>();

        return Query($"SELECT `Key`, Field, Value FROM {_hash} WHERE `Key` IN ({Names(keys.Count)})",
                command => Bind(command, keys),
                row => (Key: row.GetString(0), Field: row.GetString(1), Value: Text(row, 2) ?? string.Empty))
            .GroupBy(r => r.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key,
                g => (IReadOnlyDictionary<string, string>)g.ToDictionary(r => r.Field, r => r.Value,
                    StringComparer.Ordinal), StringComparer.Ordinal);
    }

    public IReadOnlyList<TableIdHeadroom> IdHeadroom() => MySqlTables.Read(connectionString, tablesPrefix)
        .Where(table => table is { NextId: not null, MaxId: not null })
        .Select(table => new TableIdHeadroom(table.Name, table.NextId!.Value, table.MaxId!.Value))
        .ToList();

    // One statement for the jobs that <paramref name="ids"/> selects, the last state change first: the job, its current
    // state, its recurring job and the data of its last run and enqueue
    private List<MonitoredJob> Read(string ids, Action<MySqlCommand> bind) => Query(
        "SELECT j.Id, j.InvocationData, j.Arguments, j.StateName, s.CreatedAt, s.Reason, s.Data, " +
        $"(SELECT p.Value FROM {_parameter} p WHERE p.JobId = j.Id AND p.Name = '{StoredStates.RecurringJobIdParameter}'), " +
        $"{LastData(ProcessingState.StateName)}, {LastData(EnqueuedState.StateName)} " +
        $"FROM ({ids}) AS selected JOIN {_job} j ON j.Id = selected.Id LEFT JOIN {_state} s ON s.Id = j.StateId " +
        "ORDER BY j.StateId DESC",
        bind, Stored);

    private string LastData(string state) =>
        $"(SELECT h.Data FROM {_state} h WHERE h.JobId = j.Id AND h.Name = '{state}' ORDER BY h.Id DESC LIMIT 1)";

    private static MonitoredJob Stored(MySqlDataReader row)
    {
        var id = Convert.ToString(row.GetValue(0), CultureInfo.InvariantCulture)!;
        var (job, invocation) = Load(row.GetString(1), Text(row, 2));
        var current = Text(row, 3) is { } state && Time(row, 4) is { } at
            ? new StateRow(state, at, Text(row, 5), Data(Text(row, 6)))
            : null;

        return StoredStates.Read(id, job, invocation, current, Last(ProcessingState.StateName, Text(row, 8)),
            Last(EnqueuedState.StateName, Text(row, 9)), StoredStates.SerializedParameter(Text(row, 7)));
    }

    // The time of these states is in their data
    private static StateRow? Last(string name, string? data) => data == null
        ? null
        : new StateRow(name, default, null, Data(data));

    private static (Job? Job, InvocationData Invocation) Load(string invocationData, string? arguments)
    {
        var invocation = InvocationData.DeserializePayload(invocationData);
        if (!string.IsNullOrEmpty(arguments))
            invocation.Arguments = arguments;

        try
        {
            return (invocation.DeserializeJob(), invocation);
        }
        catch (JobLoadException)
        {
            // A job type of another release: it is listed by its stored names
            return (null, invocation);
        }
    }

    private static Dictionary<string, string>? Data(string? json) => string.IsNullOrEmpty(json)
        ? null
        : new Dictionary<string, string>(SerializationHelper.Deserialize<Dictionary<string, string>>(json),
            StringComparer.OrdinalIgnoreCase);

    private static string? Text(MySqlDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);

    private static DateTime? Time(MySqlDataReader row, int column) =>
        row.IsDBNull(column) ? null : StoredStates.Utc(row.GetDateTime(column));

    private static string Names(int count) => string.Join(", ", Enumerable.Range(0, count).Select(i => "@p" + i));

    private static void Bind(MySqlCommand command, IEnumerable<string> values)
    {
        var i = 0;
        foreach (var value in values)
            command.Parameters.AddWithValue("@p" + i++, value);
    }

    private MySqlConnection Open()
    {
        var connection = new MySqlConnection(connectionString);
        connection.Open();
        return connection;
    }

    private List<T> Query<T>(string sql, Action<MySqlCommand>? bind, Func<MySqlDataReader, T> read)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind?.Invoke(command);

        var rows = new List<T>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(read(reader));
        return rows;
    }
}
