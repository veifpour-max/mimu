using LocalMimu.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MimuServer.Tests;

public class GroupsRepositoryTests
{
    [Fact]
    public async Task GetByMemberAsync_UserHasNoGroups_ReturnsEmptyList()
    {
        await using var db = await TempDatabase.CreateAsync();
        var repository = new GroupsRepository(db.ConnectionString);

        var groups = await repository.GetByMemberAsync(Guid.NewGuid());

        Assert.Empty(groups);
    }

    [Fact]
    public async Task GetByMemberAsync_ReturnsGroupWithAllMembers()
    {
        await using var db = await TempDatabase.CreateAsync();
        var ownerId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var groupId = Guid.NewGuid();

        await db.InsertGroupAsync(groupId, "Test group", ownerId, userId, otherUserId);

        var repository = new GroupsRepository(db.ConnectionString);
        var groups = await repository.GetByMemberAsync(userId);

        var group = Assert.Single(groups);
        Assert.Equal(groupId, group.Id);
        Assert.Equal("Test group", group.Name);
        Assert.Equal(ownerId, group.OwnerId);
        Assert.Equal(new HashSet<Guid> { userId, otherUserId }, group.Members.ToHashSet());
    }

    [Fact]
    public async Task GetByMemberAsync_ReturnsAllGroupsForMember()
    {
        await using var db = await TempDatabase.CreateAsync();
        var userId = Guid.NewGuid();
        var firstGroupId = Guid.NewGuid();
        var secondGroupId = Guid.NewGuid();

        await db.InsertGroupAsync(firstGroupId, "First", Guid.NewGuid(), userId);
        await db.InsertGroupAsync(secondGroupId, "Second", Guid.NewGuid(), userId, Guid.NewGuid());

        var repository = new GroupsRepository(db.ConnectionString);
        var groups = await repository.GetByMemberAsync(userId);

        Assert.Equal(2, groups.Count);
        Assert.Contains(groups, group => group.Id == firstGroupId);
        Assert.Contains(groups, group => group.Id == secondGroupId);
        Assert.All(groups, group => Assert.Contains(userId, group.Members));
    }

    [Fact]
    public async Task GetByMemberAsync_UserIsNotMember_ReturnsEmptyList()
    {
        await using var db = await TempDatabase.CreateAsync();
        var memberId = Guid.NewGuid();
        var strangerId = Guid.NewGuid();

        await db.InsertGroupAsync(Guid.NewGuid(), "Private", Guid.NewGuid(), memberId);

        var repository = new GroupsRepository(db.ConnectionString);
        var groups = await repository.GetByMemberAsync(strangerId);

        Assert.Empty(groups);
    }

    [Fact]
    public async Task GetByMemberAsync_IsRepeatable()
    {
        await using var db = await TempDatabase.CreateAsync();
        var userId = Guid.NewGuid();
        var groupId = Guid.NewGuid();

        await db.InsertGroupAsync(groupId, "Repeatable", Guid.NewGuid(), userId);

        var repository = new GroupsRepository(db.ConnectionString);
        var first = await repository.GetByMemberAsync(userId);
        var second = await repository.GetByMemberAsync(userId);

        Assert.Single(first);
        Assert.Single(second);
        Assert.Equal(first[0].Id, second[0].Id);
        Assert.Equal(first[0].Members, second[0].Members);
    }

    [Fact]
    public async Task GetByMemberAsync_GroupWithoutMembers_IsNotReturned()
    {
        await using var db = await TempDatabase.CreateAsync();
        var groupId = Guid.NewGuid();

        await db.InsertGroupAsync(groupId, "Empty", Guid.NewGuid());

        var repository = new GroupsRepository(db.ConnectionString);
        var groups = await repository.GetByMemberAsync(Guid.NewGuid());

        Assert.Empty(groups);
    }

    private sealed class TempDatabase : IAsyncDisposable
    {
        private TempDatabase(string path)
        {
            Path = path;
        }

        private string Path { get; }

        public string ConnectionString => $"Data Source={Path}";

        public static async Task<TempDatabase> CreateAsync()
        {
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"mimu-groups-{Guid.NewGuid():N}.db");

            var database = new TempDatabase(path);

            await using var connection = new SqliteConnection(database.ConnectionString);
            await connection.OpenAsync();

            await using var command = new SqliteCommand(
                """
                CREATE TABLE Groups (
                    Id TEXT PRIMARY KEY,
                    Name TEXT NOT NULL,
                    OwnerId TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );
                CREATE TABLE GroupMembers (
                    GroupId TEXT NOT NULL,
                    UserId TEXT NOT NULL
                );
                """,
                connection);

            await command.ExecuteNonQueryAsync();
            return database;
        }

        public async Task InsertGroupAsync(Guid id, string name, Guid ownerId, params Guid[] members)
        {
            await using var connection = new SqliteConnection(ConnectionString);
            await connection.OpenAsync();

            await using (var command = new SqliteCommand(
                "INSERT INTO Groups (Id, Name, OwnerId, CreatedAt) VALUES (@id, @name, @ownerId, @createdAt);",
                connection))
            {
                command.Parameters.AddWithValue("@id", id.ToString());
                command.Parameters.AddWithValue("@name", name);
                command.Parameters.AddWithValue("@ownerId", ownerId.ToString());
                command.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }

            foreach (var memberId in members)
            {
                await using var command = new SqliteCommand(
                    "INSERT INTO GroupMembers (GroupId, UserId) VALUES (@groupId, @userId);",
                    connection);
                command.Parameters.AddWithValue("@groupId", id.ToString());
                command.Parameters.AddWithValue("@userId", memberId.ToString());
                await command.ExecuteNonQueryAsync();
            }
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(Path);
            }
            catch
            {
            }

            return ValueTask.CompletedTask;
        }
    }
}
