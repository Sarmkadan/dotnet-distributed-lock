#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using SarmKadan.DistributedLock.Models;
using SarmKadan.DistributedLock.Repository;
using System.Text.Json;

namespace SarmKadan.DistributedLock.Backends.SQLite;

/// <summary>
/// SQLite-based implementation of the lock repository for lightweight, file-based locking.
/// </summary>
public sealed class SqliteLockRepository : ILockRepository, IAsyncDisposable
{
    private const string TableName = "distributed_locks";
    private const string OwnerIdIndexName = "idx_owner_id";
    private const string ExpiresAtIndexName = "idx_expires_at";
    private const string DateTimeFormat = "O";
    private const int InitialRenewalCount = 0;
    private const int SemaphoreInitialCount = 1;
    private const int SemaphoreMaxCount = 1;

    private readonly string _connectionString;
    private readonly ILogger<SqliteLockRepository> _logger;
    private readonly SemaphoreSlim _initSemaphore = new(SemaphoreInitialCount, SemaphoreMaxCount);
    private bool _initialized = false;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteLockRepository"/> class.
    /// The database schema is created lazily on first use.
    /// </summary>
    /// <param name="connectionString">The SQLite connection string pointing to the lock database.</param>
    /// <param name="logger">The logger used to report repository operations and errors.</param>
    /// <exception cref="ArgumentNullException"><paramref name="logger"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is null, empty, or whitespace.</exception>
    public SqliteLockRepository(string connectionString, ILogger<SqliteLockRepository> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string cannot be null or empty.", nameof(connectionString));

        _connectionString = connectionString;
        _logger.LogInformation("SQLite lock repository initialized with connection string: {ConnectionString}", connectionString);
    }

    private async Task EnsureInitializedAsync()
    {
        if (_initialized) return;

        await _initSemaphore.WaitAsync();
        try
        {
            if (!_initialized)
            {
                await InitializeSchemaAsync();
                _initialized = true;
            }
        }
        finally
        {
            _initSemaphore.Release();
        }
    }

    private async Task InitializeSchemaAsync()
    {
        using (var connection = new SqliteConnection(_connectionString))
        {
            await connection.OpenAsync();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $@"
                    CREATE TABLE IF NOT EXISTS {TableName} (
                        lock_key TEXT PRIMARY KEY,
                        owner_id TEXT NOT NULL,
                        status INTEGER NOT NULL,
                        acquired_at TEXT NOT NULL,
                        expires_at TEXT NOT NULL,
                        renewed_at TEXT,
                        renewal_count INTEGER NOT NULL DEFAULT 0,
                        duration_seconds INTEGER NOT NULL,
                        metadata TEXT,
                        lock_data TEXT NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS {OwnerIdIndexName} ON {TableName}(owner_id);
                    CREATE INDEX IF NOT EXISTS {ExpiresAtIndexName} ON {TableName}(expires_at);
                ";
                await command.ExecuteNonQueryAsync();
            }
        }

        _logger.LogInformation("SQLite schema initialized");
    }

    /// <summary>
    /// Acquires a lock by inserting it into the database.
    /// An existing row with the same key is overwritten only if it has expired (<c>expires_at</c> at or before the current UTC time).
    /// </summary>
    /// <param name="lock">The lock to acquire. Its status is set to <see cref="Enums.LockStatus.Acquired"/> only when the method returns <see langword="true"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if a row was inserted or an expired row was replaced; otherwise, false (an unexpired lock with the same key exists).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="lock"/> is <see langword="null"/>.</exception>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<bool> AcquireAsync(Lock @lock, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync();

            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $@"
                        INSERT INTO {TableName}
                        (lock_key, owner_id, status, acquired_at, expires_at, renewal_count, duration_seconds, lock_data)
                        VALUES (@key, @owner, @status, @acquired, @expires, {InitialRenewalCount}, @duration, @data)
                        ON CONFLICT (lock_key) DO UPDATE SET
                            owner_id = excluded.owner_id,
                            status = excluded.status,
                            acquired_at = excluded.acquired_at,
                            expires_at = excluded.expires_at,
                            renewed_at = NULL,
                            renewal_count = excluded.renewal_count,
                            duration_seconds = excluded.duration_seconds,
                            metadata = NULL,
                            lock_data = excluded.lock_data
                        WHERE {TableName}.expires_at <= @now
                    ";

                    command.Parameters.AddWithValue("@key", @lock.Key);
                    command.Parameters.AddWithValue("@owner", @lock.OwnerId);
                    command.Parameters.AddWithValue("@status", (int)@lock.Status);
                    command.Parameters.AddWithValue("@acquired", @lock.AcquiredAt.ToString(DateTimeFormat));
                    command.Parameters.AddWithValue("@expires", @lock.ExpiresAt.ToString(DateTimeFormat));
                    command.Parameters.AddWithValue("@duration", (int)@lock.Duration.TotalSeconds);
                    command.Parameters.AddWithValue("@data", JsonSerializer.Serialize(@lock));
                    command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString(DateTimeFormat));

                    var result = await command.ExecuteNonQueryAsync(cancellationToken);
                    if (result > 0)
                        @lock.Status = Enums.LockStatus.Acquired;

                    return result > 0;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error acquiring lock in SQLite: {LockKey}", @lock.Key);
            throw;
        }
    }

    /// <summary>
    /// Retrieves a lock by its key, regardless of owner or expiration state.
    /// </summary>
    /// <param name="key">The lock key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lock if found; otherwise, null.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<Lock?> GetByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync();

            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"SELECT lock_data FROM {TableName} WHERE lock_key = @key";
                    command.Parameters.AddWithValue("@key", key);

                    using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                    {
                        if (await reader.ReadAsync(cancellationToken))
                        {
                            var json = reader.GetString(0);
                            var @lock = JsonSerializer.Deserialize<Lock>(json);
                            return @lock;
                        }
                    }
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving lock from SQLite: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Retrieves a lock by key only if it is owned by the specified owner and has not expired.
    /// </summary>
    /// <param name="key">The lock key.</param>
    /// <param name="ownerId">The lock owner identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lock if found, owned by <paramref name="ownerId"/>, and not expired; otherwise, null.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<Lock?> GetByKeyAndOwnerAsync(string key, string ownerId, CancellationToken cancellationToken = default)
    {
        try
        {
            var @lock = await GetByKeyAsync(key, cancellationToken);
            if (@lock is not null && @lock.OwnerId == ownerId && !@lock.IsExpired)
                return @lock;

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving lock by key and owner: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Persists the status, expiration, renewal data, and serialized state of an existing lock.
    /// </summary>
    /// <param name="lock">The lock to update.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if a row with the lock's key was updated; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="lock"/> is <see langword="null"/>.</exception>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<bool> UpdateAsync(Lock @lock, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync();

            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $@"
                        UPDATE {TableName}
                        SET status = @status, expires_at = @expires, renewed_at = @renewed,
                            renewal_count = @renewal_count, lock_data = @data
                        WHERE lock_key = @key
                    ";

                    command.Parameters.AddWithValue("@key", @lock.Key);
                    command.Parameters.AddWithValue("@status", (int)@lock.Status);
                    command.Parameters.AddWithValue("@expires", @lock.ExpiresAt.ToString(DateTimeFormat));
                    command.Parameters.AddWithValue("@renewed", @lock.RenewedAt?.ToString(DateTimeFormat) ?? (object)DBNull.Value);
                    command.Parameters.AddWithValue("@renewal_count", @lock.RenewalCount);
                    command.Parameters.AddWithValue("@data", JsonSerializer.Serialize(@lock));

                    var result = await command.ExecuteNonQueryAsync(cancellationToken);
                    return result > 0;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating lock in SQLite: {LockKey}", @lock.Key);
            throw;
        }
    }

    /// <summary>
    /// Renews a lock owned by the specified owner, extending its expiration by <paramref name="newDuration"/>.
    /// </summary>
    /// <param name="key">The lock key.</param>
    /// <param name="ownerId">The lock owner identifier.</param>
    /// <param name="newDuration">The new duration for the lock.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if the lock was found, owned by <paramref name="ownerId"/>, not expired, and renewed; otherwise, false.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<bool> RenewAsync(string key, string ownerId, TimeSpan newDuration, CancellationToken cancellationToken = default)
    {
        try
        {
            var @lock = await GetByKeyAndOwnerAsync(key, ownerId, cancellationToken);
            if (@lock is null)
                return false;

            @lock.Renew(newDuration);
            return await UpdateAsync(@lock, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error renewing lock in SQLite: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Releases a lock by deleting it, provided it is owned by the specified owner.
    /// </summary>
    /// <param name="key">The lock key.</param>
    /// <param name="ownerId">The lock owner identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if a matching lock was deleted; otherwise, false.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<bool> ReleaseAsync(string key, string ownerId, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync();

            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"DELETE FROM {TableName} WHERE lock_key = @key AND owner_id = @owner";
                    command.Parameters.AddWithValue("@key", key);
                    command.Parameters.AddWithValue("@owner", ownerId);

                    var result = await command.ExecuteNonQueryAsync(cancellationToken);
                    return result > 0;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error releasing lock in SQLite: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Checks whether a lock with the specified key exists and has not expired.
    /// </summary>
    /// <param name="key">The lock key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if a non-expired lock with the key exists; otherwise, false.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        var @lock = await GetByKeyAsync(key, cancellationToken);
        return @lock is not null && !@lock.IsExpired;
    }

    /// <summary>
    /// Retrieves all locks whose expiration time is later than the current UTC time.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A list of active locks; empty if none exist.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<IEnumerable<Lock>> GetAllActiveLockAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync();
            var locks = new List<Lock>();

            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"SELECT lock_data FROM {TableName} WHERE expires_at > @now";
                    command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString(DateTimeFormat));

                    using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            var json = reader.GetString(0);
                            if (JsonSerializer.Deserialize<Lock>(json) is Lock @lock)
                                locks.Add(@lock);
                        }
                    }
                }
            }

            return locks;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving all active locks from SQLite");
            throw;
        }
    }

    /// <summary>
    /// Retrieves all active (non-expired) locks owned by the specified owner.
    /// </summary>
    /// <param name="ownerId">The lock owner identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of active locks owned by <paramref name="ownerId"/>; empty if none exist.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<IEnumerable<Lock>> GetByOwnerAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        try
        {
            var allLocks = await GetAllActiveLockAsync(cancellationToken);
            return allLocks.Where(l => l.OwnerId == ownerId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving locks by owner from SQLite: {OwnerId}", ownerId);
            throw;
        }
    }

    /// <summary>
    /// Deletes all locks whose expiration time is at or before the current UTC time.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of deleted locks.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<int> DeleteExpiredLockAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync();

            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"DELETE FROM {TableName} WHERE expires_at <= @now";
                    command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString(DateTimeFormat));

                    return await command.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting expired locks from SQLite");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<Lock>> GetExpiredLocksAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync();
            var locks = new List<Lock>();

            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"SELECT lock_data FROM {TableName} WHERE expires_at <= @now";
                    command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString(DateTimeFormat));

                    using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            var json = reader.GetString(0);
                            if (JsonSerializer.Deserialize<Lock>(json) is Lock @lock)
                                locks.Add(@lock);
                        }
                    }
                }
            }

            return locks;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving expired locks from SQLite");
            throw;
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentException"><paramref name="key"/> is null or empty.</exception>
    public async Task<bool> DeleteLockIfExpirationMatchesAsync(string key, DateTime expectedExpiresAt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        try
        {
            await EnsureInitializedAsync();

            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"DELETE FROM {TableName} WHERE lock_key = @key AND expires_at = @expected";
                    command.Parameters.AddWithValue("@key", key);
                    command.Parameters.AddWithValue("@expected", expectedExpiresAt.ToString(DateTimeFormat));

                    var result = await command.ExecuteNonQueryAsync(cancellationToken);
                    return result > 0;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting lock with compare-and-delete guard from SQLite: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Deletes all locks from the repository, including active ones.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The number of deleted locks.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<int> ClearAllAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureInitializedAsync();

            using (var connection = new SqliteConnection(_connectionString))
            {
                await connection.OpenAsync(cancellationToken);
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = $"DELETE FROM {TableName}";
                    return await command.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error clearing locks from SQLite");
            throw;
        }
    }

    /// <summary>
    /// Checks whether the given fencing token matches the current sequence number of a non-expired lock.
    /// </summary>
    /// <param name="key">The lock key.</param>
    /// <param name="fencingToken">The fencing token sequence number to validate.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if a non-expired lock with the key has a matching fencing token; otherwise, false.</returns>
    /// <exception cref="Microsoft.Data.Sqlite.SqliteException">A database error occurred.</exception>
    public async Task<bool> ValidateFencingTokenAsync(string key, ulong fencingToken, CancellationToken cancellationToken = default)
    {
        try
        {
            var @lock = await GetByKeyAsync(key, cancellationToken);
            return @lock is not null && !@lock.IsExpired && @lock.FencingToken?.SequenceNumber == (long)fencingToken;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validating fencing token for lock: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Releases resources used by the repository.
    /// Currently performs no cleanup, since each operation opens and disposes its own connection.
    /// </summary>
    /// <returns>A task that represents the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
        await Task.CompletedTask;
    }
}
