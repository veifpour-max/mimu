using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using LocalMimu.Models;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace LocalMimu.Repositories;

public class UsersRepository
{
    private readonly string _sqlPath = DbConfig.ConnectionString;
    public UsersRepository(string sql)
    {
        _sqlPath = sql;
    }

    public async Task<List<User>> SearchUsersAsync(string query)
    {
        var queryToServer = "SELECT Id, Username, Name FROM Users WHERE Username LIKE @query";

        var usersList = new List<User>();

        using (var connection = new SqliteConnection(_sqlPath))
        {
            await connection.OpenAsync();
            using (var command = new SqliteCommand(queryToServer, connection))
            {
                command.Parameters.AddWithValue(@query, $"%{query}%");

                using (var reader = await command.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        var id = Guid.Parse(reader.GetString(0));
                        var uname = reader.GetString(1);
                        var name = reader.GetString(2);

                        var adding = new User(name, uname) { Id = id };

                        usersList.Add(adding);
                    }
                }

            }
        }
        return usersList;

    }

    public async Task AddUser(User user, string passwordHash, string salt, string publicKey)
    {
        using (var connection = new SqliteConnection(_sqlPath))
        {
            await connection.OpenAsync();
            var query = "INSERT INTO Users (Id, Username, Name, PasswordHash, Salt, PublicKey) VALUES (@id, @username, @name, @passwordHash, @salt, @publickey);";
            using (var command = new SqliteCommand(query, connection))
            {
                command.Parameters.AddWithValue("@id", user.Id.ToString());
                command.Parameters.AddWithValue("@username", user.Username);
                command.Parameters.AddWithValue("@name", user.Name);
                command.Parameters.AddWithValue("@passwordHash", passwordHash);
                command.Parameters.AddWithValue("@salt", salt);
                command.Parameters.AddWithValue("@publickey", publicKey);

                await command.ExecuteNonQueryAsync();
            }

        }
    }
    public async Task<string> GetPublicKeyAsync(Guid id)
    {
        var reqKey = "";
        using (var connection = new SqliteConnection(_sqlPath))
        {
            await connection.OpenAsync();
            var query = "SELECT PublicKey FROM Users WHERE Id = @id";
            using (var command = new SqliteCommand(query, connection))
            {
                command.Parameters.AddWithValue("@id", id.ToString());
                using (var reader = await command.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        var key = reader.GetString(0);
                        reqKey = key;
                    }
                }
            }
        }
        return reqKey;
    }

    public async Task UpdatePublicKeyAsync(Guid id, string publicKey)
    {
        const string query = "UPDATE Users SET PublicKey = @publickey WHERE Id = @id;";
        using (var connection = new SqliteConnection(_sqlPath))
        {
            await connection.OpenAsync();
            using (var command = new SqliteCommand(query, connection))
            {
                command.Parameters.AddWithValue("@publickey", publicKey);
                command.Parameters.AddWithValue("@id", id.ToString());
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    public async Task<User?> FindByUsername(string username)
    {
        using (var connection = new SqliteConnection(_sqlPath))
        {
            await connection.OpenAsync();
            var query = "SELECT Id, Username, Name FROM Users WHERE Username = @username LIMIT 1";
            using (var command = new SqliteCommand(query, connection))
            {
                command.Parameters.AddWithValue("@username", username);

                using (var reader = await command.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        var id = Guid.Parse(reader.GetString(0));
                        var uname = reader.GetString(1);
                        var name = reader.GetString(2);

                        return new User(name, uname) { Id = id };
                    }
                }

            }
            return null;
        }
    }

    public async Task<User?> AuthAsync(string username, string clientPassword)
    {

        var query = "SELECT Id, Username, Name, PasswordHash, Salt FROM Users WHERE Username = @username LIMIT 1";

        using (var connection = new SqliteConnection(_sqlPath))
        {
            await connection.OpenAsync();
            using (var command = new SqliteCommand(query, connection))
            {
                command.Parameters.AddWithValue("@username", username);
                using (var reader = await command.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        var id = Guid.Parse(reader.GetString(0));
                        var uname = reader.GetString(1);
                        var name = reader.GetString(2);
                        var passHash = reader.GetString(3);
                        var salt = reader.GetString(4);

                        if (Crypto.VerifyPassword(clientPassword, passHash, salt))
                        {
                            // lazy-перехеш: legacy SHA256-хеш мигрирует в Argon2id при первом успешном логине
                            if (Crypto.IsLegacyHash(passHash))
                            {
                                await UpdatePasswordHashAsync(id, Crypto.Argon2Hash(clientPassword));
                            }

                            var user = new User(name, uname) { Id = id };
                            user.Status = UserStatus.Online;
                            return user;
                        }
                    }
                }
            }
        }
        return null;
    }

    public async Task UpdatePasswordHashAsync(Guid id, string passwordHash)
    {
        const string query = "UPDATE Users SET PasswordHash = @hash WHERE Id = @id;";
        using (var connection = new SqliteConnection(_sqlPath))
        {
            await connection.OpenAsync();
            using (var command = new SqliteCommand(query, connection))
            {
                command.Parameters.AddWithValue("@hash", passwordHash);
                command.Parameters.AddWithValue("@id", id.ToString());
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    public async Task<User?> GetUserById(Guid id)
    {
        var query = "SELECT Id, Username, Name, PublicKey FROM Users WHERE Id = @id LIMIT 1;";
        using (var connection = new SqliteConnection(_sqlPath))
        {
            await connection.OpenAsync();
            using (var command = new SqliteCommand(query, connection))
            {
                command.Parameters.AddWithValue("@id", id.ToString());
                using (var reader = await command.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        var idFromDb = Guid.Parse(reader.GetString(0));
                        var uname = reader.GetString(1);
                        var name = reader.GetString(2);
                        var pubKey = reader.GetString(3);

                        return new User(name, uname) { Id = idFromDb, PublicKey = pubKey};
                    }

                }
            }
        }
        return null;
    }

    public async Task<bool> Register(Guid id, string name, string username, string password, string publicKey)
    {
        var existingUser = await FindByUsername(username);
        var salt = Guid.NewGuid().ToString("N");
        var hash = Crypto.Argon2Hash(password);
        if (existingUser != null)
        {
            return false;
        }
        else
        {
            User regUser = new User(name, username) { Id = id };
            await AddUser(regUser, hash, salt, publicKey);
            return true;
        }
    }



}
