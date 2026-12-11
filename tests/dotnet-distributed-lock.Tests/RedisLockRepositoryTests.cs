using Xunit;
using Moq;
using System.Threading;
using System.Collections.Generic;
using StackExchange.Redis;
using Newtonsoft.Json;
using System;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SarmKadan.DistributedLock.Backends.Redis;

namespace dotnet_distributed_lock.Tests;

public class RedisLockRepositoryTests
{
    [Fact]
    public async Task Constructor_ConnectionStringWithPassword_DoesNotLogPassword()
    {
        const string secret = "S3cret-Redis-Value";
        // Reserve a loopback port and release it so nothing listens there; abortConnect=false lets the constructor return without a server.
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var logger = new CapturingLogger<RedisLockRepository>();
        var connectionString = $"127.0.0.1:{port},password={secret},abortConnect=false,connectTimeout=100";

        await using (var repository = new RedisLockRepository(connectionString, logger))
        {
            logger.Messages.Should().NotBeEmpty();
            logger.Messages.Should().NotContain(m => m.Contains("password=", StringComparison.OrdinalIgnoreCase));
            logger.Messages.Should().NotContain(m => m.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task TestAcquireAsync()
    {
        // Test implementation
    }

    [Fact]
    public async Task TestGetByKeyAsync()
    {
        // Test implementation
    }

    [Fact]
    public async Task TestGetByKeyAndOwnerAsync()
    {
        // Test implementation
    }

    [Fact]
    public async Task TestUpdateAsync()
    {
        // Test implementation
    }

    [Fact]
    public async Task TestRenewAsync()
    {
        // Test implementation
    }

    [Fact]
    public async Task TestReleaseAsync()
    {
        // Test implementation
    }

    [Fact]
    public async Task TestExistsAsync()
    {
        // Test implementation
    }

    [Fact]
    public async Task TestGetAllActiveLockAsync()
    {
        // Test implementation
    }

    [Fact]
    public async Task TestGetByOwnerAsync()
    {
        // Test implementation
    }

    private const string LockKey = "orders:42";

    [Fact]
    public async Task GetByKeyAsync_WhenStoredLockExpired_ReturnsNullWithoutUnconditionalDelete()
    {
        var expired = new Lock(LockKey, "owner-a", TimeSpan.FromMinutes(1))
        {
            ExpiresAt = DateTime.UtcNow.AddMinutes(-1)
        };
        var redis = new FakeRedis(Serialize(expired));

        var result = await redis.CreateRepository().GetByKeyAsync(LockKey);

        result.Should().BeNull();
        redis.Database.Verify(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()), Times.Never);
    }

    [Fact]
    public async Task ReleaseAsync_WhenValueChangedAfterRead_DoesNotDeleteNewOwnersLock()
    {
        var ownerB = Serialize(new Lock(LockKey, "owner-b", TimeSpan.FromMinutes(1)));
        var redis = new FakeRedis(Serialize(new Lock(LockKey, "owner-a", TimeSpan.FromMinutes(1))))
        {
            // Owner A's lock expires after it was read; owner B acquires the key before the delete is issued.
            OnRead = fake => fake.Value = ownerB
        };

        var released = await redis.CreateRepository().ReleaseAsync(LockKey, "owner-a");

        released.Should().BeFalse();
        redis.Value.Should().Be(ownerB);
        redis.Database.Verify(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()), Times.Never);
    }

    [Fact]
    public async Task ReleaseAsync_WhenValueUnchangedSinceRead_DeletesLock()
    {
        var redis = new FakeRedis(Serialize(new Lock(LockKey, "owner-a", TimeSpan.FromMinutes(1))));

        var released = await redis.CreateRepository().ReleaseAsync(LockKey, "owner-a");

        released.Should().BeTrue();
        redis.Value.Should().BeNull();
    }

    [Fact]
    public async Task ReleaseAsync_WhenOwnedByAnotherOwner_ReturnsFalseWithoutWriting()
    {
        var redis = new FakeRedis(Serialize(new Lock(LockKey, "owner-b", TimeSpan.FromMinutes(1))));

        var released = await redis.CreateRepository().ReleaseAsync(LockKey, "owner-a");

        released.Should().BeFalse();
        redis.Value.Should().NotBeNull();
        redis.Database.Verify(d => d.CreateTransaction(It.IsAny<object>()), Times.Never);
    }

    [Fact]
    public async Task RenewAsync_WhenValueChangedAfterRead_DoesNotOverwriteNewOwnersLock()
    {
        var ownerB = Serialize(new Lock(LockKey, "owner-b", TimeSpan.FromMinutes(1)));
        var redis = new FakeRedis(Serialize(new Lock(LockKey, "owner-a", TimeSpan.FromMinutes(1))))
        {
            OnRead = fake => fake.Value = ownerB
        };

        var renewed = await redis.CreateRepository().RenewAsync(LockKey, "owner-a", TimeSpan.FromMinutes(5));

        renewed.Should().BeFalse();
        redis.Value.Should().Be(ownerB);
    }

    [Fact]
    public async Task RenewAsync_WhenValueUnchangedSinceRead_WritesRenewedLock()
    {
        var original = new Lock(LockKey, "owner-a", TimeSpan.FromMinutes(1));
        var redis = new FakeRedis(Serialize(original));

        var renewed = await redis.CreateRepository().RenewAsync(LockKey, "owner-a", TimeSpan.FromMinutes(5));

        renewed.Should().BeTrue();
        var stored = System.Text.Json.JsonSerializer.Deserialize<Lock>(redis.Value!);
        stored!.OwnerId.Should().Be("owner-a");
        stored.ExpiresAt.Should().BeAfter(original.ExpiresAt);
    }

    [Fact]
    public async Task AcquireAsync_WhenAcquired_IssuesSingleSetNxStoringAcquiredStatus()
    {
        string? stored = null;
        var database = new Mock<IDatabase>();
        database
            .Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>()))
            .Callback<RedisKey, RedisValue, TimeSpan?, When>((_, value, _, _) => stored = value)
            .ReturnsAsync(true);
        var @lock = new Lock(LockKey, "owner-a", TimeSpan.FromMinutes(1));

        var acquired = await CreateRepositoryOver(database).AcquireAsync(@lock);

        acquired.Should().BeTrue();
        database.Verify(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>()), Times.Once);
        database.Verify(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), When.NotExists), Times.Once);
        System.Text.Json.JsonSerializer.Deserialize<Lock>(stored!)!.Status.Should().Be(SarmKadan.DistributedLock.Enums.LockStatus.Acquired);
        @lock.Status.Should().Be(SarmKadan.DistributedLock.Enums.LockStatus.Acquired);
    }

    [Fact]
    public async Task AcquireAsync_WhenNotAcquired_RestoresPreviousStatus()
    {
        var database = new Mock<IDatabase>();
        database
            .Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>()))
            .ReturnsAsync(false);
        var @lock = new Lock(LockKey, "owner-a", TimeSpan.FromMinutes(1))
        {
            Status = SarmKadan.DistributedLock.Enums.LockStatus.Acquiring
        };

        var acquired = await CreateRepositoryOver(database).AcquireAsync(@lock);

        acquired.Should().BeFalse();
        @lock.Status.Should().Be(SarmKadan.DistributedLock.Enums.LockStatus.Acquiring);
    }

    [Fact]
    public async Task AcquireAsync_WhenExpiryNotInFuture_ThrowsWithoutWritingToRedis()
    {
        var database = new Mock<IDatabase>();
        var @lock = new Lock(LockKey, "owner-a", TimeSpan.FromMinutes(1))
        {
            ExpiresAt = DateTime.UtcNow.AddSeconds(-1)
        };

        var act = () => CreateRepositoryOver(database).AcquireAsync(@lock);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        database.Verify(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>()), Times.Never);
    }

    [Fact]
    public async Task GetAllActiveLockAsync_WithTwoPrimariesAndReplica_ReturnsLocksFromBothPrimariesAndSkipsReplica()
    {
        var store = new Dictionary<RedisKey, RedisValue>
        {
            ["primary-a-key"] = Serialize(new Lock("a", "owner-a", TimeSpan.FromMinutes(1))),
            ["primary-b-key"] = Serialize(new Lock("b", "owner-b", TimeSpan.FromMinutes(1))),
            ["replica-key"] = Serialize(new Lock("c", "owner-c", TimeSpan.FromMinutes(1))),
        };
        var primaryA = CreateServer(isReplica: false, isConnected: true, "primary-a-key");
        var replica = CreateServer(isReplica: true, isConnected: true, "replica-key");
        var primaryB = CreateServer(isReplica: false, isConnected: true, "primary-b-key");
        var database = CreateBatchingDatabase(store);
        var repository = CreateRepositoryOver(database, primaryA.Object, replica.Object, primaryB.Object);

        var locks = (await repository.GetAllActiveLockAsync()).ToList();

        locks.Select(l => l.Key).Should().BeEquivalentTo(new[] { "a", "b" });
        replica.Verify(s => s.KeysAsync(It.IsAny<int>(), It.IsAny<RedisValue>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()), Times.Never);
        database.Verify(d => d.StringGetAsync(It.Is<RedisKey[]>(k => k.Contains((RedisKey)"replica-key")), It.IsAny<CommandFlags>()), Times.Never);
        database.Verify(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()), Times.Never);
    }

    [Fact]
    public async Task GetExpiredLocksAsync_WithTwoPrimariesAndDisconnectedNode_ReturnsExpiredLocksFromConnectedPrimariesOnly()
    {
        var store = new Dictionary<RedisKey, RedisValue>
        {
            ["primary-a-key"] = Serialize(new Lock("a", "owner-a", TimeSpan.FromMinutes(1)) { ExpiresAt = DateTime.UtcNow.AddMinutes(-1) }),
            ["primary-b-key"] = Serialize(new Lock("b", "owner-b", TimeSpan.FromMinutes(1)) { ExpiresAt = DateTime.UtcNow.AddMinutes(-1) }),
            ["down-key"] = Serialize(new Lock("c", "owner-c", TimeSpan.FromMinutes(1)) { ExpiresAt = DateTime.UtcNow.AddMinutes(-1) }),
        };
        var primaryA = CreateServer(isReplica: false, isConnected: true, "primary-a-key");
        var primaryB = CreateServer(isReplica: false, isConnected: true, "primary-b-key");
        var down = CreateServer(isReplica: false, isConnected: false, "down-key");
        var database = CreateBatchingDatabase(store);
        var repository = CreateRepositoryOver(database, primaryA.Object, primaryB.Object, down.Object);

        var expired = (await repository.GetExpiredLocksAsync()).ToList();

        expired.Select(l => l.Key).Should().BeEquivalentTo(new[] { "a", "b" });
        down.Verify(s => s.KeysAsync(It.IsAny<int>(), It.IsAny<RedisValue>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()), Times.Never);
    }

    private static RedisLockRepository CreateRepositoryOver(Mock<IDatabase> database, params IServer[] servers)
    {
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(database.Object);
        multiplexer.Setup(m => m.GetServers()).Returns(servers);
        return new RedisLockRepository(multiplexer.Object, NullLogger<RedisLockRepository>.Instance);
    }

    private static Mock<IServer> CreateServer(bool isReplica, bool isConnected, params RedisKey[] keys)
    {
        var server = new Mock<IServer>();
        server.SetupGet(s => s.IsReplica).Returns(isReplica);
        server.SetupGet(s => s.IsConnected).Returns(isConnected);
        server.Setup(s => s.KeysAsync(It.IsAny<int>(), It.IsAny<RedisValue>(), It.IsAny<int>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CommandFlags>()))
            .Returns(() => AsyncKeys(keys));
        return server;
    }

    private static Mock<IDatabase> CreateBatchingDatabase(Dictionary<RedisKey, RedisValue> store)
    {
        var database = new Mock<IDatabase>();
        database.Setup(d => d.StringGetAsync(It.IsAny<RedisKey[]>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey[] keys, CommandFlags _) =>
                keys.Select(k => store.TryGetValue(k, out var value) ? value : RedisValue.Null).ToArray());
        return database;
    }

    private static async IAsyncEnumerable<RedisKey> AsyncKeys(RedisKey[] keys)
    {
        await Task.Yield();
        foreach (var key in keys)
            yield return key;
    }

    private static RedisLockRepository CreateRepositoryOver(Mock<IDatabase> database)
    {
        var multiplexer = new Mock<IConnectionMultiplexer>();
        multiplexer.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(database.Object);
        return new RedisLockRepository(multiplexer.Object, NullLogger<RedisLockRepository>.Instance);
    }

    private static string Serialize(Lock @lock) => System.Text.Json.JsonSerializer.Serialize(@lock);

    /// <summary>
    /// In-memory stand-in for the parts of Redis used by the repository. A transaction's queued writes only
    /// apply if its condition holds at EXEC time against the value currently stored, mirroring WATCH/MULTI/EXEC
    /// semantics. Mocks alone cannot express "the value changed between the read and the write".
    /// </summary>
    private sealed class FakeRedis
    {
        private readonly List<Action> _queuedWrites = new();
        private string? _lastRead;

        public FakeRedis(string? initialValue)
        {
            Value = initialValue;
            Multiplexer = new Mock<IConnectionMultiplexer>();
            Database = new Mock<IDatabase>();
            Transaction = new Mock<ITransaction>();

            Multiplexer.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(Database.Object);
            Database.Setup(d => d.CreateTransaction(It.IsAny<object>())).Returns(Transaction.Object);

            Database
                .Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .ReturnsAsync(() =>
                {
                    _lastRead = Value;
                    var read = (RedisValue)Value;
                    OnRead?.Invoke(this);
                    return read;
                });

            // Direct (non-transactional) writes apply immediately, so code that bypasses the condition is detected.
            Database
                .Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
                .Callback<RedisKey, RedisValue, TimeSpan?, bool, When, CommandFlags>((_, value, _, _, _, _) => Value = value)
                .ReturnsAsync(true);

            Database
                .Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .Callback<RedisKey, CommandFlags>((_, _) => Value = null)
                .ReturnsAsync(true);

            Transaction
                .Setup(t => t.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .Callback<RedisKey, CommandFlags>((_, _) => _queuedWrites.Add(() => Value = null))
                .ReturnsAsync(true);

            Transaction
                .Setup(t => t.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
                .Callback<RedisKey, RedisValue, TimeSpan?, bool, When, CommandFlags>((_, value, _, _, _, _) => _queuedWrites.Add(() => Value = value))
                .ReturnsAsync(true);

            // EXEC: the condition (StringEqual on the value that was read) is checked against the current value.
            Transaction
                .Setup(t => t.ExecuteAsync(It.IsAny<CommandFlags>()))
                .ReturnsAsync(() =>
                {
                    if (Value != _lastRead)
                    {
                        _queuedWrites.Clear();
                        return false;
                    }

                    foreach (var write in _queuedWrites)
                        write();
                    _queuedWrites.Clear();
                    return true;
                });
        }

        public string? Value { get; set; }

        /// <summary>Runs after a read has returned, to simulate another client writing in between.</summary>
        public Action<FakeRedis>? OnRead { get; init; }

        public Mock<IConnectionMultiplexer> Multiplexer { get; }

        public Mock<IDatabase> Database { get; }

        public Mock<ITransaction> Transaction { get; }

        public RedisLockRepository CreateRepository() =>
            new(Multiplexer.Object, NullLogger<RedisLockRepository>.Instance);
    }
}
