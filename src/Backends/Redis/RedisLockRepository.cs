#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using Microsoft.Extensions.Logging;
using SarmKadan.DistributedLock.Models;
using SarmKadan.DistributedLock.Repository;
using StackExchange.Redis;
using System.Text.Json;

namespace SarmKadan.DistributedLock.Backends.Redis;

/// <summary>
/// Redis-based implementation of the lock repository with high-performance distributed locking.
/// </summary>
public sealed class RedisLockRepository : ILockRepository, IAsyncDisposable
{
    private const string AllKeysWildcard = "*";
    private const string ConnectionStringRequiredMessage = "Connection string cannot be null or empty.";
    private const int KeyScanPageSize = 250;
    private const int ValueBatchSize = 250;

    private readonly IConnectionMultiplexer _redis;
    private readonly IDatabase _database;
    private readonly ILogger<RedisLockRepository> _logger;
    private readonly string _keyPrefix;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisLockRepository"/> class and opens a connection to Redis.
    /// </summary>
    /// <param name="connectionString">The StackExchange.Redis connection string used to connect to the server.</param>
    /// <param name="logger">The logger used to record repository activity and errors.</param>
    /// <exception cref="ArgumentNullException"><paramref name="logger"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is null, empty, or consists only of white-space characters.</exception>
    public RedisLockRepository(string connectionString, ILogger<RedisLockRepository> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException(ConnectionStringRequiredMessage, nameof(connectionString));

        _redis = ConnectionMultiplexer.Connect(connectionString);
        _database = _redis.GetDatabase();
        _keyPrefix = Constants.LockConstants.LockKeyPrefix;

        _logger.LogInformation("Redis lock repository initialized");
    }

    /// <summary>
    /// Initializes a repository over an existing multiplexer. Used by unit tests to supply a mocked <see cref="IConnectionMultiplexer"/>.
    /// </summary>
    internal RedisLockRepository(IConnectionMultiplexer redis, ILogger<RedisLockRepository> logger)
    {
        _redis = redis;
        _logger = logger;
        _database = _redis.GetDatabase();
        _keyPrefix = Constants.LockConstants.LockKeyPrefix;
    }

    /// <summary>
    /// Attempts to acquire the specified lock in Redis using an atomic SET NX operation.
    /// </summary>
    /// <param name="lock">The lock to acquire. Its <see cref="Lock.Status"/> is set to Acquired on success and restored to its previous value on failure.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns>
    /// <c>true</c> if the lock was stored in Redis; <c>false</c> if a lock with the same key already exists.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="Lock.ExpiresAt"/> is not later than the current UTC time. Nothing is written to Redis.</exception>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<bool> AcquireAsync(Lock @lock, CancellationToken cancellationToken = default)
    {
        // Validated before the try block: an invalid argument is not a Redis failure and should not be logged as one.
        var expiry = @lock.ExpiresAt - DateTime.UtcNow;
        if (expiry <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(@lock), "Lock expiry must be in the future to acquire it.");

        try
        {
            var key = GetRedisKey(@lock.Key);

            // Store the final status in the single SET NX so no second write can overwrite another owner's entry.
            var previousStatus = @lock.Status;
            @lock.Status = Enums.LockStatus.Acquired;
            var success = false;
            try
            {
                success = await _database.StringSetAsync(key, SerializeLock(@lock), expiry, When.NotExists);
            }
            finally
            {
                if (!success)
                    @lock.Status = previousStatus;
            }

            if (success)
                _logger.LogDebug("Lock acquired in Redis: {LockKey}", @lock.Key);
            else
                _logger.LogDebug("Failed to acquire lock in Redis (already exists): {LockKey}", @lock.Key);

            return success;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error acquiring lock in Redis: {LockKey}", @lock.Key);
            throw;
        }
    }

    /// <summary>
    /// Retrieves the active lock stored under the specified key.
    /// Expired or undeserializable values are reported as absent and left in place; Redis TTL removes them.
    /// </summary>
    /// <param name="key">The logical lock key (without the Redis key prefix).</param>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns>The lock if it exists and has not expired; otherwise <c>null</c>.</returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<Lock?> GetByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var redisKey = GetRedisKey(key);
            var value = await _database.StringGetAsync(redisKey);

            if (!value.IsNull)
            {
                var @lock = DeserializeLock(value.ToString());
                if (@lock is not null && !@lock.IsExpired)
                    return @lock;
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving lock from Redis: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Retrieves the active lock stored under the specified key, but only if it is owned by the specified owner.
    /// </summary>
    /// <param name="key">The logical lock key (without the Redis key prefix).</param>
    /// <param name="ownerId">The identifier of the expected lock owner.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns>The lock if it exists, is owned by <paramref name="ownerId"/>, and has not expired; otherwise <c>null</c>.</returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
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
            _logger.LogError(ex, "Error retrieving lock by key and owner: {LockKey}, {OwnerId}", key, ownerId);
            throw;
        }
    }

    /// <summary>
    /// Overwrites the stored Redis entry for the specified lock and sets its expiry to <see cref="Lock.ExpiresAt"/>.
    /// This method does not check ownership or existence; it always writes the value.
    /// </summary>
    /// <param name="lock">The lock state to persist.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns><c>true</c> when the write completes.</returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<bool> UpdateAsync(Lock @lock, CancellationToken cancellationToken = default)
    {
        try
        {
            var key = GetRedisKey(@lock.Key);
            var value = SerializeLock(@lock);
            var expiry = @lock.ExpiresAt - DateTime.UtcNow;

            await _database.StringSetAsync(key, value, expiry);
            _logger.LogDebug("Lock updated in Redis: {LockKey}", @lock.Key);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating lock in Redis: {LockKey}", @lock.Key);
            throw;
        }
    }

    /// <summary>
    /// Extends the duration of an active lock held by the specified owner.
    /// </summary>
    /// <param name="key">The logical lock key (without the Redis key prefix).</param>
    /// <param name="ownerId">The identifier of the lock owner requesting the renewal.</param>
    /// <param name="newDuration">The new lock duration, measured from the current time.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns>
    /// <c>true</c> if the lock was renewed; <c>false</c> if no active lock is owned by <paramref name="ownerId"/>,
    /// or if the stored value changed between the read and the write (the write is then skipped).
    /// </returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<bool> RenewAsync(string key, string ownerId, TimeSpan newDuration, CancellationToken cancellationToken = default)
    {
        try
        {
            var redisKey = GetRedisKey(key);
            var storedValue = await _database.StringGetAsync(redisKey);
            if (storedValue.IsNull)
                return false;

            var @lock = DeserializeLock(storedValue.ToString());
            if (@lock is null || @lock.IsExpired || @lock.OwnerId != ownerId)
                return false;

            @lock.Renew(newDuration);
            var expiry = @lock.ExpiresAt - DateTime.UtcNow;

            // Compare-and-set: the overwrite is committed only if the value is still the one we read.
            // Otherwise another owner may have taken the lock after it expired, and must not be overwritten.
            var transaction = _database.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(redisKey, storedValue));
            _ = transaction.StringSetAsync(redisKey, SerializeLock(@lock), expiry);
            return await transaction.ExecuteAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error renewing lock in Redis: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Releases the lock stored under the specified key if it is owned by the specified owner.
    /// </summary>
    /// <param name="key">The logical lock key (without the Redis key prefix).</param>
    /// <param name="ownerId">The identifier of the lock owner requesting the release.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns>
    /// <c>true</c> if the lock was deleted; <c>false</c> if no lock exists, it is owned by a different owner,
    /// or the stored value changed between the read and the delete (nothing is deleted then).
    /// </returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<bool> ReleaseAsync(string key, string ownerId, CancellationToken cancellationToken = default)
    {
        try
        {
            var redisKey = GetRedisKey(key);
            var storedValue = await _database.StringGetAsync(redisKey);
            if (storedValue.IsNull)
                return false;

            var @lock = DeserializeLock(storedValue.ToString());
            if (@lock is null || @lock.IsExpired || @lock.OwnerId != ownerId)
                return false;

            // Compare-and-delete: the delete is committed only if the value is still the one we read,
            // so a lock re-acquired by another owner after expiry is never removed.
            var transaction = _database.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(redisKey, storedValue));
            _ = transaction.KeyDeleteAsync(redisKey);
            var deleted = await transaction.ExecuteAsync();
            _logger.LogDebug("Lock release attempted in Redis: {LockKey}, deleted: {Deleted}", key, deleted);
            return deleted;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error releasing lock in Redis: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Determines whether an active (non-expired) lock exists for the specified key.
    /// </summary>
    /// <param name="key">The logical lock key (without the Redis key prefix).</param>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns><c>true</c> if an active lock exists; otherwise <c>false</c>.</returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var @lock = await GetByKeyAsync(key, cancellationToken);
            return @lock is not null && !@lock.IsExpired;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking lock existence in Redis: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Scans Redis for all lock keys with the configured prefix and returns the non-expired locks.
    /// </summary>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns>A list of active locks. The list is empty if none exist.</returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<IEnumerable<Lock>> GetAllActiveLockAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var locks = new List<Lock>();

            foreach (var (_, @lock) in await GetLockEntriesAsync())
            {
                if (!@lock.IsExpired)
                    locks.Add(@lock);
            }

            return locks;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving all active locks from Redis");
            throw;
        }
    }

    /// <summary>
    /// Retrieves all active locks owned by the specified owner.
    /// </summary>
    /// <param name="ownerId">The identifier of the lock owner.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns>The active locks owned by <paramref name="ownerId"/>. The sequence is empty if none exist.</returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<IEnumerable<Lock>> GetByOwnerAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        try
        {
            var allLocks = await GetAllActiveLockAsync(cancellationToken);
            return allLocks.Where(l => l.OwnerId == ownerId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving locks by owner from Redis: {OwnerId}", ownerId);
            throw;
        }
    }

    /// <summary>
    /// Scans Redis for lock keys with the configured prefix and deletes those that have expired.
    /// </summary>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns>The number of expired locks that were deleted.</returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<int> DeleteExpiredLockAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            int deletedCount = 0;

            foreach (var (key, @lock) in await GetLockEntriesAsync())
            {
                if (@lock.IsExpired)
                {
                    await _database.KeyDeleteAsync(key);
                    deletedCount++;
                }
            }

            _logger.LogInformation("Deleted {DeletedCount} expired locks from Redis", deletedCount);
            return deletedCount;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting expired locks from Redis");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<Lock>> GetExpiredLocksAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var expiredLocks = new List<Lock>();

            foreach (var (_, @lock) in await GetLockEntriesAsync())
            {
                if (@lock.IsExpired)
                    expiredLocks.Add(@lock);
            }

            return expiredLocks;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving expired locks from Redis");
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
            var redisKey = GetRedisKey(key);
            var value = await _database.StringGetAsync(redisKey);
            if (value.IsNull)
                return false;

            var current = DeserializeLock(value.ToString());
            if (current is null || current.ExpiresAt != expectedExpiresAt)
                return false;

            // Compare-and-delete: only commit the delete if the value in Redis is still
            // exactly what we just read. If the holder renewed the lock in between
            // (changing its serialized value), the condition fails and nothing is deleted.
            var transaction = _database.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(redisKey, value));
            _ = transaction.KeyDeleteAsync(redisKey);
            return await transaction.ExecuteAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting lock with compare-and-delete guard from Redis: {LockKey}", key);
            throw;
        }
    }

    /// <summary>
    /// Deletes all lock keys with the configured prefix from Redis, including non-expired locks.
    /// </summary>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns>The number of keys that were deleted.</returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
    public async Task<int> ClearAllAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var keys = await GetLockKeysAsync();
            int count = 0;

            foreach (var key in keys)
            {
                await _database.KeyDeleteAsync(key);
                count++;
            }

            _logger.LogInformation("Cleared {Count} locks from Redis", count);
            return count;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error clearing locks from Redis");
            throw;
        }
    }

    /// <summary>
    /// Checks whether the supplied fencing token matches the current fencing token of an active lock.
    /// </summary>
    /// <param name="key">The logical lock key (without the Redis key prefix).</param>
    /// <param name="fencingToken">The fencing token to validate.</param>
    /// <param name="cancellationToken">A token to observe while waiting for the operation (currently not used by the Redis client calls).</param>
    /// <returns><c>true</c> if an active lock exists and its fencing sequence number equals <paramref name="fencingToken"/>; otherwise <c>false</c>.</returns>
    /// <exception cref="Exception">Rethrown when the Redis operation fails.</exception>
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

    private string GetRedisKey(string lockKey) => $"{_keyPrefix}{lockKey}";

    /// <summary>
    /// Collects every lock key from all connected primary nodes. Replicas are skipped because they mirror
    /// primaries, and disconnected nodes are skipped because they cannot answer a key scan. In a cluster each
    /// primary owns a slot range, so the union of the scans covers all keys.
    /// </summary>
    private async Task<List<RedisKey>> GetLockKeysAsync()
    {
        var pattern = $"{_keyPrefix}{AllKeysWildcard}";
        var keys = new List<RedisKey>();

        foreach (var server in _redis.GetServers())
        {
            if (server.IsReplica || !server.IsConnected)
                continue;

            await foreach (var key in server.KeysAsync(pattern: pattern, pageSize: KeyScanPageSize))
                keys.Add(key);
        }

        return keys;
    }

    /// <summary>
    /// Reads the lock stored under each key from all primaries, fetching values in batches of
    /// <see cref="ValueBatchSize"/>. Keys that disappear before their value is read, and values that
    /// cannot be deserialized, are omitted. Expired locks are included; callers filter them.
    /// </summary>
    private async Task<List<(RedisKey Key, Lock Lock)>> GetLockEntriesAsync()
    {
        var keys = await GetLockKeysAsync();
        var entries = new List<(RedisKey Key, Lock Lock)>(keys.Count);

        for (var offset = 0; offset < keys.Count; offset += ValueBatchSize)
        {
            var batch = keys.GetRange(offset, Math.Min(ValueBatchSize, keys.Count - offset)).ToArray();
            var values = await _database.StringGetAsync(batch);

            for (var i = 0; i < batch.Length; i++)
            {
                if (values[i].IsNull)
                    continue;

                var @lock = DeserializeLock(values[i].ToString());
                if (@lock is not null)
                    entries.Add((batch[i], @lock));
            }
        }

        return entries;
    }

    private string SerializeLock(Lock @lock)
    {
        return JsonSerializer.Serialize(@lock);
    }

    private Lock? DeserializeLock(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Lock>(json);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Error deserializing lock from JSON");
            return null;
        }
    }

    /// <summary>
    /// Closes the Redis connection and releases the underlying <see cref="IConnectionMultiplexer"/>.
    /// </summary>
    /// <returns>A task that completes when the connection has been closed and disposed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            await _redis.CloseAsync();
            _redis.Dispose();
        }
    }
}
