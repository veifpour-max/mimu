using System.Data.Common;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace LocalMimu.Repositories;

public static class DbInitializer
{
    private static readonly string ConnectionString = DbConfig.ConnectionString;

    public static async Task Initialize()
    {
        using (var connection = new SqliteConnection(ConnectionString))
        {
            await connection.OpenAsync();

            using (var walCommand = new SqliteCommand("PRAGMA journal_mode=WAL;", connection))
            {
                await walCommand.ExecuteNonQueryAsync();
            }

            var createUsersTable = @"
            CREATE TABLE IF NOT EXISTS Users(
                Id Text PRIMARY KEY,
                Username TEXT UNIQUE NOT NULL,
                Name TEXT NOT NULL,
                PasswordHash TEXT NOT NULL,
                Salt TEXT NOT NULL DEFAULT '',
                PublicKey TEXT NOT NULL DEFAULT ''
            );";

            var createMessagesTable = @"
            CREATE TABLE IF NOT EXISTS Messages(
                Id TEXT PRIMARY KEY,
                Text TEXT NOT NULL,
                SenderId TEXT NOT NULL,
                ReceiverId TEXT NOT NULL,
                SentAt TEXT NOT NULL,
                Status INTEGER NOT NULL,
                FOREIGN KEY(SenderId) REFERENCES Users(Id),
                FOREIGN KEY(ReceiverId) REFERENCES Users(Id)
            );";
            var createGroupsTable = @"
            CREATE TABLE IF NOT EXISTS Groups(
            Id TEXT PRIMARY KEY,
            Name TEXT NOT NULL,
            OwnerId TEXT NOT NULL,
            CreatedAt TEXT NOT NULL
            )";
            var createGroupMembersTable = @"
            CREATE TABLE IF NOT EXISTS GroupMembers(
            GroupId TEXT NOT NULL,
            UserId TEXT NOT NULL
            )";
            var createGroupMessagesTable = @"
            CREATE TABLE IF NOT EXISTS GroupMessages(
            Id TEXT PRIMARY KEY,
            GroupId TEXT NOT NULL,
            Text TEXT NOT NULL,
            SenderId TEXT NOT NULL,
            SentAt TEXT NOT NULL,
            Status INTEGER NOT NULL,
            FOREIGN KEY(SenderId) REFERENCES Users(Id),
            FOREIGN KEY(GroupId) REFERENCES Groups(Id)
            )";
            var createPendingGroupKeysTable = @"
            CREATE TABLE IF NOT EXISTS PendingGroupKeys (
            GroupId TEXT NOT NULL,
            SenderId TEXT NOT NULL,
            TargetUserId TEXT NOT NULL,
            EncryptedKey TEXT NOT NULL,
            CreatedAt TEXT NOT NULL,
            PRIMARY KEY (GroupId, SenderId, TargetUserId)
            )";
            var createIndexForPendingKeys = @"CREATE INDEX IF NOT EXISTS idx_pending_keys_target ON PendingGroupKeys(TargetUserId)";
            using (var command = new SqliteCommand(createPendingGroupKeysTable, connection))
            {
                await command.ExecuteNonQueryAsync();
            }
            using(var command = new SqliteCommand(createIndexForPendingKeys, connection))
            {
                await command.ExecuteNonQueryAsync();
            }
            using (var command = new SqliteCommand(createUsersTable, connection))
            {
                await command.ExecuteNonQueryAsync();
            }
            using (var command = new SqliteCommand(createMessagesTable, connection))
            {
                await command.ExecuteNonQueryAsync();
            }
            var createIndex = @"
            CREATE INDEX IF NOT EXISTS idx_messages_conversation ON Messages(SenderId, ReceiverId, SentAt);";
            using (var command = new SqliteCommand(createIndex, connection))
            {
                await command.ExecuteNonQueryAsync();
            }
            using (var command = new SqliteCommand(createGroupsTable, connection))
            {
                await command.ExecuteNonQueryAsync();
            }
            using (var command = new SqliteCommand(createGroupMembersTable, connection))
            {
                await command.ExecuteNonQueryAsync();
            }
            using (var command = new SqliteCommand(createGroupMessagesTable, connection))
            {
                await command.ExecuteNonQueryAsync();
            }



        }
    }
}