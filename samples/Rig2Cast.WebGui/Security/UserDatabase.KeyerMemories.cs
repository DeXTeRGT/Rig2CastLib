using Microsoft.Data.Sqlite;
using System.Globalization;

namespace Rig2Cast.WebGui.Security;

public sealed partial class UserDatabase
{
    public async Task<IReadOnlyList<string>> GetKeyerMemoriesAsync(string userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        string[] memories = new string[6];
        Array.Fill(memories, string.Empty);
        await using SqliteConnection connection = OpenConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT slot, content FROM user_keyer_memories WHERE user_id = $userId ORDER BY slot;";
        command.Parameters.AddWithValue("$userId", userId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            memories[reader.GetInt32(0) - 1] = reader.GetString(1);
        return memories;
    }

    public async Task SetKeyerMemoriesAsync(string userId, IReadOnlyList<string?> memories,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(memories);
        if (memories.Count != 6) throw new ArgumentException("Exactly six CW memories are required.", nameof(memories));
        string[] normalized = memories.Select((value, index) =>
        {
            string content = (value ?? string.Empty).Trim();
            if (content.Length > 80)
                throw new ArgumentException($"CW memory M{index + 1} cannot exceed 80 characters.", nameof(memories));
            return content;
        }).ToArray();

        await using SqliteConnection connection = OpenConnection();
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        await using (SqliteCommand delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM user_keyer_memories WHERE user_id = $userId;";
            delete.Parameters.AddWithValue("$userId", userId);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        string now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        for (int index = 0; index < normalized.Length; index++)
        {
            if (normalized[index].Length == 0) continue;
            await using SqliteCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO user_keyer_memories(user_id, slot, content, updated_utc) VALUES ($userId, $slot, $content, $now);";
            insert.Parameters.AddWithValue("$userId", userId);
            insert.Parameters.AddWithValue("$slot", index + 1);
            insert.Parameters.AddWithValue("$content", normalized[index]);
            insert.Parameters.AddWithValue("$now", now);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
