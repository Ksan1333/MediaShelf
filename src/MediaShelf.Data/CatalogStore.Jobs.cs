using MediaShelf.Core.Jobs;

namespace MediaShelf.Data;

/// <summary>裏の作業の列の続き（閉じても、次に開いたときに続ける）。</summary>
public sealed partial class CatalogStore : IJobStore
{
    IReadOnlyList<JobRecord> IJobStore.Load()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT id, kind, name, priority, state, mark, reason, created_at, updated_at FROM background_jobs ORDER BY created_at;");
        using var reader = command.ExecuteReader();
        var jobs = new List<JobRecord>();
        while (reader.Read())
        {
            jobs.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), (JobPriority)reader.GetInt32(3),
                Enum.TryParse<JobState>(reader.GetString(4), out var state) ? state : JobState.Waiting,
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                ParseUtc(reader.GetString(7)), ParseUtc(reader.GetString(8))));
        }
        return jobs;
    }

    void IJobStore.Save(JobRecord job)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO background_jobs (id, kind, name, priority, state, mark, reason, created_at, updated_at)
            VALUES ($id, $kind, $name, $priority, $state, $mark, $reason, $created, $updated)
            ON CONFLICT (id) DO UPDATE SET state = excluded.state, mark = excluded.mark, reason = excluded.reason, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$id", job.Id);
        command.Parameters.AddWithValue("$kind", job.Kind);
        command.Parameters.AddWithValue("$name", job.Name);
        command.Parameters.AddWithValue("$priority", (int)job.Priority);
        command.Parameters.AddWithValue("$state", job.State.ToString());
        command.Parameters.AddWithValue("$mark", (object?)job.Mark ?? DBNull.Value);
        command.Parameters.AddWithValue("$reason", (object?)job.Reason ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", Utc(job.CreatedUtc));
        command.Parameters.AddWithValue("$updated", Utc(job.UpdatedUtc));
        command.ExecuteNonQuery();
    }

    void IJobStore.Delete(string id)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM background_jobs WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }
}
