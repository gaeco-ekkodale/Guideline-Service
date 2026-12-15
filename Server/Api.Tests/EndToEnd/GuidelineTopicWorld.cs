// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Collections.Concurrent;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using Gaeco.Guideline.Contracts;
using Gaeco.Guideline.Projection;
using Gaeco.Guideline.Projection.Entities;
using Guideline.Model.Enums;
using Guideline.Model.Model;
using GuidelineModelIO;
using Gaeco.Guideline.Api.Infrastructure;
using Gaeco.Guideline.Api.Messaging;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Options;
using Gaeco.Guideline.Api.Repositories;
using Gaeco.Guideline.Api.Repositories.Interfaces;
using Gaeco.Guideline.Api.Services.Publishing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Testcontainers.Kafka;
using Testcontainers.PostgreSql;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.EndToEnd;

/// <summary>A Kafka broker and a PostgreSQL server for all end-to-end tests of a class.</summary>
public sealed class KafkaPostgresFixture : IAsyncLifetime
{
    public KafkaContainer? Kafka { get; private set; }

    public PostgreSqlContainer? Postgres { get; private set; }

    /// <summary>Why the tests are skipped, or null.</summary>
    public string? SkipReason { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            // The platform runs apache/kafka 4.3, whose listeners Testcontainers 4.15 cannot configure;
            // the protocol the tests use is the same.
            Kafka = new KafkaBuilder("apache/kafka:3.7.2").Build();
            Postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await Task.WhenAll(Kafka.StartAsync(), Postgres.StartAsync());
        }
        catch (DockerUnavailableException ex)
        {
            // Only a missing Docker skips; a container that fails to start fails the tests.
            SkipReason = $"Docker is not available: {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Kafka is not null)
            await Kafka.DisposeAsync();
        if (Postgres is not null)
            await Postgres.DisposeAsync();
    }
}

/// <summary>
/// A guideline file: its id, per classification its identifier and description, and whether the
/// file leaves out the element ids, as files not written by Guideline.Model may.
/// </summary>
public sealed record GuidelineFile(Guid Id, IReadOnlyList<(string Identifier, string Description)> Classifications, bool WithoutIds = false)
{
    /// <summary>The file with <paramref name="count"/> classifications <c>C0</c>, <c>C1</c>, ...</summary>
    public static GuidelineFile With(Guid id, int count, string description = "") =>
        new(id, [.. Enumerable.Range(0, count).Select(i => ($"C{i}", description))]);

    public GuidelineFile Without(string identifier) => this with { Classifications = [.. Classifications.Where(c => c.Identifier != identifier)] };

    public GuidelineFile Changed(string identifier, string description) =>
        this with { Classifications = [.. Classifications.Select(c => c.Identifier == identifier ? (c.Identifier, description) : c)] };

    /// <summary>The classification identifier as the events carry it.</summary>
    public static string Urn(string identifier) => $"urn:e2e:class:{identifier}";

    /// <summary>The file as the GuidelineService stores it; the same content gives the same file.</summary>
    public string ToJson()
    {
        // Guideline.Model gives every element a random id; fixed ones keep equal content equal.
        var guideline = new global::Guideline.Model.Model.Guideline { ID = "guideline", Identifier = Id.ToString(), Name = "E2E" };
        guideline.Domain = new Domain { ID = "domain", Identifier = "urn:e2e:domain", Name = "E2E domain", Version = "1.0" };
        if (guideline.ComplexData is not null)
            guideline.ComplexData.ID = "complex-data";
        var height = new PropertySimple { ID = "height", Identifier = "urn:e2e:prop:Height", Name = "Height", Code = "Height", StorageType = StorageType.Real };
        var set = new PropertySet { ID = "pset", Identifier = "urn:e2e:pset:Common", Name = "Pset_Common" };
        guideline.Domain.Properties.Add(height);
        guideline.Domain.PropertySets.Add(set);
        foreach (var (identifier, description) in Classifications)
        {
            var classification = new Classification { ID = $"c-{identifier}", Identifier = Urn(identifier), Name = identifier, Code = identifier, Description = description };
            classification.ClassificationProperties.Add(new ClassificationProperty
            {
                ID = $"cp-{identifier}",
                Identifier = height.Identifier,
                PropertySet = set,
                PropertyAssignment = new PropertySimpleAssignment { ID = $"a-{identifier}", Property = height },
            });
            guideline.Domain.Classifications.Add(classification);
        }
        var json = new GuidelineReaderWriter().GetGuidelineAsString(guideline);
        if (!WithoutIds)
            return json;
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        RemoveIds(node);
        return node.ToJsonString();

        static void RemoveIds(System.Text.Json.Nodes.JsonNode? node)
        {
            if (node is System.Text.Json.Nodes.JsonObject o)
            {
                o.Remove("ID");
                foreach (var (_, value) in o.ToList())
                    RemoveIds(value);
            }
            else if (node is System.Text.Json.Nodes.JsonArray a)
            {
                foreach (var item in a)
                    RemoveIds(item);
            }
        }
    }
}

/// <summary>A guideline as a projection should hold it.</summary>
public sealed record ExpectedGuideline(Guid GuidelineId, string Name, string Classifications)
{
    public override string ToString() => $"{GuidelineId} {Name}: {Classifications}";
}

/// <summary>
/// One test's world: the GuidelineService's publication with its own database, an in-memory object
/// storage and the real producer, the guideline topic (deleted at the start), and any number of
/// consuming services with <c>Gaeco.Guideline.Projection</c>, each with a database of its own.
/// </summary>
public sealed class GuidelineTopicWorld : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private readonly KafkaPostgresFixture _fixture;
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private readonly List<ConsumingService> _consumers = [];
    private readonly ConcurrentDictionary<string, GuidelineFile> _files = new();
    private readonly ConcurrentDictionary<string, string> _paths = new();
    // Every database of the world has a connection pool of its own.
    private readonly ConcurrentDictionary<string, bool> _connectionStrings = new();
    private ServiceProvider? _producer;
    private int _version;

    private GuidelineTopicWorld(KafkaPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>Intercepts the sends of the producer.</summary>
    public InterceptingProducer Producer { get; private set; } = null!;

    private CountingTopicAdmin Topics { get; set; } = null!;

    private CountingTopicReader Reader { get; set; } = null!;

    /// <summary>The times the publication read the topic back.</summary>
    public int ReadBacks => Reader.Calls;

    /// <summary>The calls of the publication to the broker: the producer, the topic admin and the reader.</summary>
    public int BrokerCalls => Producer.Calls + Topics.Calls + Reader.Calls;

    private string BootstrapServers => _fixture.Kafka!.GetBootstrapAddress();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A world with an empty producer database and no guideline topic.</summary>
    public static async Task<GuidelineTopicWorld> CreateAsync(KafkaPostgresFixture fixture)
    {
        var world = new GuidelineTopicWorld(fixture);
        await world.DeleteTopicAsync();
        await using (var db = world.ProducerDb())
            await db.Database.MigrateAsync(Ct);

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(new TestOutputLoggerProvider("producer")));
        services.AddDbContext<GuidelineDbContext>(o => o.UseNpgsql(world.ConnectionString($"producer_{world._suffix}")));
        services.AddScoped<IGuidelineMetadataRepository, GuidelineMetadataRepository>();
        services.AddScoped<IGuidelinePublicationRepository, GuidelinePublicationRepository>();
        services.AddSingleton<IGuidelineStorageRepository>(new FileStorage(world._files, world._paths));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new KafkaOptions { Address = world.BootstrapServers }));
        // No client id: the test broker has no login.
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new KeycloakOptions()));
        services.AddSingleton<KafkaProducer>();
        services.AddSingleton<InterceptingProducer>();
        services.AddSingleton<IKafkaProducer>(p => p.GetRequiredService<InterceptingProducer>());
        services.AddSingleton<KafkaTopicAdmin>();
        services.AddSingleton<CountingTopicAdmin>();
        services.AddSingleton<ITopicAdmin>(p => p.GetRequiredService<CountingTopicAdmin>());
        services.AddSingleton<KafkaTopicReader>();
        services.AddSingleton<CountingTopicReader>();
        services.AddSingleton<ITopicReader>(p => p.GetRequiredService<CountingTopicReader>());
        services.AddSingleton(new GuidelineReaderWriter());
        services.AddSingleton<GuidelineFileReader>();
        services.AddSingleton<GuidelineParseGate>();
        services.AddSingleton<GuidelinePublicationSignal>();
        services.AddSingleton<GuidelinePublicationProgress>();
        services.AddScoped<GuidelinePublisher>();
        services.AddScoped<GuidelineTopicReconciler>();
        services.AddSingleton<GuidelinePublicationHostedService>();
        world._producer = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        world.Producer = world._producer.GetRequiredService<InterceptingProducer>();
        world.Topics = world._producer.GetRequiredService<CountingTopicAdmin>();
        world.Reader = world._producer.GetRequiredService<CountingTopicReader>();
        return world;
    }

    // The producer side.

    /// <summary>Stores a guideline file under a new object key, as an upload does, created or replacing the stored one.</summary>
    public async Task UploadAsync(GuidelineFile file, string name)
    {
        var objectKey = $"guidelines/{file.Id:N}/{Interlocked.Increment(ref _version)}.json";
        _files[objectKey] = file;
        await using var scope = _producer!.CreateAsyncScope();
        var metadata = scope.ServiceProvider.GetRequiredService<IGuidelineMetadataRepository>();
        var now = DateTimeOffset.UtcNow;
        if (await metadata.GetByIdAsync(file.Id, Ct) is { } existing)
            existing.ReplaceFile(name, $"{name}.json", objectKey, "etag", 1, now);
        else
            metadata.Add(new GuidelineMetadata(file.Id, name, $"{name}.json", "application/json", "guideline", objectKey, "etag", 1, now));
        await metadata.SaveChangesAsync(Ct);
    }

    /// <summary>Stores a guideline file from disk under a new object key, as an upload does; it is read from disk when published.</summary>
    public async Task UploadFileAsync(Guid guidelineId, string path, string name)
    {
        var objectKey = $"guidelines/{guidelineId:N}/{Interlocked.Increment(ref _version)}.json";
        _paths[objectKey] = path;
        await using var scope = _producer!.CreateAsyncScope();
        var metadata = scope.ServiceProvider.GetRequiredService<IGuidelineMetadataRepository>();
        metadata.Add(new GuidelineMetadata(guidelineId, name, Path.GetFileName(path), "application/json", "guideline", objectKey, "etag",
            new FileInfo(path).Length, DateTimeOffset.UtcNow));
        await metadata.SaveChangesAsync(Ct);
    }

    public async Task DeleteAsync(Guid guidelineId)
    {
        await using var scope = _producer!.CreateAsyncScope();
        var metadata = scope.ServiceProvider.GetRequiredService<IGuidelineMetadataRepository>();
        metadata.Remove((await metadata.GetByIdAsync(guidelineId, Ct))!);
        await metadata.SaveChangesAsync(Ct);
    }

    /// <summary>Removes every file of the guideline from the object storage.</summary>
    public void LoseFilesOf(Guid guidelineId)
    {
        foreach (var objectKey in _files.Keys.Where(k => k.Contains(guidelineId.ToString("N"), StringComparison.Ordinal)))
            _files.TryRemove(objectKey, out _);
    }

    /// <summary>One publication cycle, as the hosted service runs it; false if another one held the lock.</summary>
    public Task<bool> PublishAsync() => _producer!.GetRequiredService<GuidelinePublicationHostedService>().RunCycleAsync(Ct);

    /// <summary>
    /// A second instance of the service's publication, sharing the database and the topic. It checks
    /// the topic in its first cycle, as an instance that has just started.
    /// </summary>
    public GuidelinePublicationHostedService SecondInstance() =>
        ActivatorUtilities.CreateInstance<GuidelinePublicationHostedService>(_producer!);

    /// <summary>Holds the publishing lock, as another instance that publishes.</summary>
    public async Task<IAsyncDisposable> LockPublishingAsync()
    {
        var scope = _producer!.CreateAsyncScope();
        var publishingLock = await scope.ServiceProvider.GetRequiredService<IGuidelinePublicationRepository>().TryLockPublishingAsync(Ct);
        Assert.NotNull(publishingLock);
        return new Held(publishingLock, scope);
    }

    /// <summary>
    /// A producer with the service's transactional id that sent a message in a transaction and left it
    /// open, as an instance that crashed while publishing.
    /// </summary>
    public async Task<IDisposable> LeaveTransactionOpenAsync()
    {
        var transactionalId = KafkaOptions.TransactionalId(_producer!.GetRequiredService<Microsoft.Extensions.Options.IOptions<KeycloakOptions>>().Value);
        var crashed = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = BootstrapServers, TransactionalId = transactionalId }).Build();
        crashed.InitTransactions(TimeSpan.FromSeconds(30));
        crashed.BeginTransaction();
        await crashed.ProduceAsync(GuidelineTopics.Guidelines, new Message<string, string> { Key = GuidelineEventKeys.Guideline(Guid.Empty), Value = "{}" }, Ct);
        return crashed;
    }

    public async Task<TopicPosition> PositionAsync()
    {
        await using var db = ProducerDb();
        return await db.TopicPositions.AsNoTracking().SingleAsync(Ct);
    }

    /// <summary>The guidelines as a projection should hold them, ordered by id.</summary>
    public async Task<List<ExpectedGuideline>> ExpectedAsync()
    {
        await using var db = ProducerDb();
        return (await db.Guidelines.AsNoTracking().ToListAsync(Ct))
            .Select(g => new ExpectedGuideline(g.Id, g.Name, Describe(_files[g.ObjectKey].Classifications.Select(c => (GuidelineFile.Urn(c.Identifier), c.Description)))))
            .OrderBy(g => g.GuidelineId)
            .ToList();
    }

    internal static string Describe(IEnumerable<(string Identifier, string Description)> classifications) =>
        string.Join(", ", classifications.OrderBy(c => c.Identifier, StringComparer.Ordinal).Select(c => $"{c.Identifier}={c.Description}"));

    /// <summary>Copies the producer's tables, like a database backup.</summary>
    public Task BackUpProducerAsync() => ProducerSqlAsync(t => $"DROP TABLE IF EXISTS backup_{t}; CREATE TABLE backup_{t} AS SELECT * FROM {t};");

    /// <summary>Puts the copied tables back, like restoring the backup.</summary>
    public Task RestoreProducerAsync() => ProducerSqlAsync(t => $"DELETE FROM {t}; INSERT INTO {t} SELECT * FROM backup_{t};");

    private async Task ProducerSqlAsync(Func<string, string> sql)
    {
        await using var db = ProducerDb();
        foreach (var table in new[] { "guideline", "guideline_publication", "classification_publication", "topic_position" })
            await db.Database.ExecuteSqlRawAsync(sql(table), Ct);
    }

    private GuidelineDbContext ProducerDb() =>
        new(new DbContextOptionsBuilder<GuidelineDbContext>().UseNpgsql(ConnectionString($"producer_{_suffix}")).Options);

    // The consumers.

    /// <summary>Starts the consuming service <paramref name="name"/>, with the database it had before if it ran already.</summary>
    public async Task<ConsumingService> StartConsumerAsync(string name)
    {
        var consumer = _consumers.SingleOrDefault(c => c.Name == name);
        if (consumer is null)
        {
            consumer = new ConsumingService(name, ConnectionString($"consumer_{name}_{_suffix}"), $"group_{name}_{_suffix}", BootstrapServers);
            await using (var db = consumer.Db())
                await db.Database.EnsureCreatedAsync(Ct);
            _consumers.Add(consumer);
        }
        await consumer.StartAsync();
        return consumer;
    }

    /// <summary>Waits until the consumer holds exactly the producer's guidelines and is caught up.</summary>
    public async Task WaitUntilConvergedAsync(ConsumingService consumer)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            var expected = await ExpectedAsync();
            var actual = await consumer.GuidelinesAsync();
            if (actual.SequenceEqual(expected) && consumer.Progress.Current.CaughtUp)
                return;
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Consumer {consumer.Name} did not converge: it holds [{string.Join("; ", actual)}] "
                    + $"(caught up: {consumer.Progress.Current.CaughtUp}), expected [{string.Join("; ", expected)}].");
            await Task.Delay(250, Ct);
        }
    }

    /// <summary>Waits until the naive consumer holds exactly the producer's guidelines.</summary>
    public async Task WaitUntilConvergedAsync(NaiveConsumer consumer)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            var expected = await ExpectedAsync();
            if (consumer.Guidelines.SequenceEqual(expected))
                return;
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"The naive consumer did not converge: it holds [{string.Join("; ", consumer.Guidelines)}], expected [{string.Join("; ", expected)}].");
            await Task.Delay(250, Ct);
        }
    }

    /// <summary>A consumer of the topic that knows nothing but the contract's events.</summary>
    public NaiveConsumer StartNaiveConsumer() => new(BootstrapServers);

    /// <summary>A consuming service that starts now with an empty database replays the topic to the current state.</summary>
    public async Task AssertReplayConvergesAsync()
    {
        var replay = await StartConsumerAsync($"replay{_consumers.Count}");
        await WaitUntilConvergedAsync(replay);
        await replay.StopAsync();
    }

    // The topic.

    /// <summary>Every committed message of the topic, from offset 0.</summary>
    public Task<List<TopicRecord>> ReadTopicAsync() => Task.Run(() =>
    {
        using var consumer = new ConsumerBuilder<string?, byte[]?>(new ConsumerConfig
        {
            BootstrapServers = BootstrapServers,
            GroupId = $"reader_{Guid.NewGuid():N}",
            EnableAutoCommit = false,
            IsolationLevel = IsolationLevel.ReadCommitted,
            EnablePartitionEof = true,
        }).Build();
        consumer.Assign(new TopicPartitionOffset(GuidelineTopics.Guidelines, 0, Offset.Beginning));
        var records = new List<TopicRecord>();
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Reading the topic timed out.");
            var result = consumer.Consume(TimeSpan.FromSeconds(1));
            if (result is null)
                continue;
            if (result.IsPartitionEOF)
                return records;
            var headers = result.Message.Headers.ToDictionary(h => h.Key, h => Encoding.UTF8.GetString(h.GetValueBytes()));
            var eventType = headers.GetValueOrDefault(GuidelineEventHeaders.Type)!;
            records.Add(new TopicRecord(
                result.Offset.Value,
                result.Message.Key,
                eventType,
                [.. result.Message.Headers.Select(h => h.Key)],
                headers,
                GuidelineEventJson.Read(result.Message.Key, eventType, result.Message.Value)));
        }
    });

    /// <summary>The offset the next message of the topic gets (high watermark).</summary>
    public async Task<long> EndOffsetAsync()
    {
        using var admin = Admin();
        var listed = await admin.ListOffsetsAsync([new TopicPartitionOffsetSpec
        {
            TopicPartition = new TopicPartition(GuidelineTopics.Guidelines, 0),
            OffsetSpec = OffsetSpec.Latest(),
        }]);
        return listed.ResultInfos.Single().TopicPartitionOffsetError.Offset.Value;
    }

    /// <summary>The id of the topic.</summary>
    public async Task<string> TopicIdAsync()
    {
        using var admin = Admin();
        return (await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([GuidelineTopics.Guidelines]))).TopicDescriptions.Single().TopicId.ToString();
    }

    /// <summary>The settings and the partition count of the topic.</summary>
    public async Task<(int Partitions, Dictionary<string, string> Configs)> DescribeTopicAsync()
    {
        using var admin = Admin();
        var description = (await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([GuidelineTopics.Guidelines]))).TopicDescriptions.Single();
        var configs = (await admin.DescribeConfigsAsync([new ConfigResource { Type = ResourceType.Topic, Name = GuidelineTopics.Guidelines }])).Single();
        return (description.Partitions.Count, configs.Entries.ToDictionary(e => e.Key, e => e.Value.Value));
    }

    public async Task SetTopicConfigAsync(string name, string value)
    {
        using var admin = Admin();
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, List<ConfigEntry>>
        {
            [new ConfigResource { Type = ResourceType.Topic, Name = GuidelineTopics.Guidelines }] =
                [new ConfigEntry { Name = name, Value = value, IncrementalOperation = AlterConfigOpType.Set }],
        });
    }

    /// <summary>Deletes the topic, if it exists, and waits until the broker has removed it.</summary>
    public async Task DeleteTopicAsync()
    {
        using var admin = Admin();
        try
        {
            await admin.DeleteTopicsAsync([GuidelineTopics.Guidelines]);
        }
        catch (DeleteTopicsException ex) when (ex.Results.Single().Error.Code == ErrorCode.UnknownTopicOrPart)
        {
            return;
        }

        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            try
            {
                await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([GuidelineTopics.Guidelines]));
            }
            catch (DescribeTopicsException ex) when (ex.Results.TopicDescriptions.Single().Error.Code == ErrorCode.UnknownTopicOrPart)
            {
                return;
            }
            if (DateTime.UtcNow > deadline)
                Assert.Fail("The topic was not deleted in time.");
            await Task.Delay(250, Ct);
        }
    }

    /// <summary>Deletes the topic and creates it anew, as the producer would, with a new topic id.</summary>
    public async Task RecreateTopicAsync()
    {
        await DeleteTopicAsync();
        await _producer!.GetRequiredService<ITopicAdmin>().EnsureTopicAsync(GuidelineTopics.Guidelines, Ct);
    }

    /// <summary>
    /// Makes the topic hold only its first <paramref name="keep"/> committed messages, with their keys,
    /// headers and values, as a broker restored from an older backup would. The topic gets a new id on
    /// the way.
    /// </summary>
    public async Task TruncateTopicAsync(int keep)
    {
        var kept = (await ReadTopicAsync()).Take(keep).ToList();
        var messages = new List<Message<string?, byte[]?>>();
        using (var consumer = new ConsumerBuilder<string?, byte[]?>(new ConsumerConfig
        {
            BootstrapServers = BootstrapServers,
            GroupId = $"reader_{Guid.NewGuid():N}",
            EnableAutoCommit = false,
        }).Build())
        {
            foreach (var record in kept)
            {
                consumer.Assign(new TopicPartitionOffset(GuidelineTopics.Guidelines, 0, record.Offset));
                if (consumer.Consume(TimeSpan.FromSeconds(10)) is not { Message: { } message })
                    Assert.Fail("Reading the messages to keep timed out.");
                else
                    messages.Add(message);
            }
        }

        await RecreateTopicAsync();
        using var producer = new ProducerBuilder<string?, byte[]?>(new ProducerConfig { BootstrapServers = BootstrapServers, Acks = Acks.All }).Build();
        foreach (var message in messages)
            await producer.ProduceAsync(GuidelineTopics.Guidelines, message, Ct);
    }

    private IAdminClient Admin() => new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();

    private sealed class Held(IAsyncDisposable publishingLock, AsyncServiceScope scope) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await publishingLock.DisposeAsync();
            await scope.DisposeAsync();
        }
    }

    private string ConnectionString(string database)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.Postgres!.GetConnectionString()) { Database = database }.ConnectionString;
        _connectionStrings.TryAdd(connectionString, true);
        return connectionString;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var consumer in _consumers)
            await consumer.StopAsync();
        if (_producer is not null)
            await _producer.DisposeAsync();
        // Idle pooled connections would stay open after the world, and the worlds of a test class
        // share one PostgreSQL server with its connection limit.
        foreach (var connectionString in _connectionStrings.Keys)
        {
            using var connection = new NpgsqlConnection(connectionString);
            NpgsqlConnection.ClearPool(connection);
        }
    }

    /// <summary>The object storage: the files by object key, written once and never removed.</summary>
    private sealed class FileStorage(ConcurrentDictionary<string, GuidelineFile> files, ConcurrentDictionary<string, string> paths) : IGuidelineStorageRepository
    {
        private readonly ConcurrentDictionary<string, byte[]> _stored = new();

        public Task<StoredObject> UploadAsync(string bucketName, string objectKey, Stream fileStream, string contentType, long? objectSize = null) =>
            throw new NotSupportedException();

        public Task RemoveAsync(string bucketName, string objectKey) => Task.CompletedTask;

        public Task<Stream> GetAsync(string bucketName, string objectKey)
        {
            if (paths.TryGetValue(objectKey, out var path))
                return Task.FromResult<Stream>(File.OpenRead(path));
            if (!files.TryGetValue(objectKey, out var file))
                throw new FileNotFoundException("Datei nicht gefunden", objectKey);
            return Task.FromResult<Stream>(new MemoryStream(_stored.GetOrAdd(objectKey, _ => Encoding.UTF8.GetBytes(file.ToJson()))));
        }
    }
}

/// <summary>A message of the guideline topic as read; a tombstone is read as the event its key names.</summary>
public sealed record TopicRecord(
    long Offset, string? Key, string EventType, IReadOnlyList<string> Headers, IReadOnlyDictionary<string, string> HeaderValues, GuidelineEvent? Message);

/// <summary>A consuming service: its database with the projection and, while started, its host.</summary>
public sealed class ConsumingService(string name, string connectionString, string consumerGroup, string bootstrapServers)
{
    private IHost? _host;

    public string Name { get; } = name;

    /// <summary>The hooks raised, across starts.</summary>
    public HookLog Hooks { get; } = new();

    /// <summary>The progress of the running host.</summary>
    public IGuidelineProjectionProgress Progress => _host!.Services.GetRequiredService<IGuidelineProjectionProgress>();

    public async Task StartAsync()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.AddProvider(new TestOutputLoggerProvider(Name));
        builder.Services.AddDbContext<ConsumerDbContext>(o => o.UseNpgsql(connectionString, n => n.EnableRetryOnFailure()));
        builder.Services.AddSingleton(Hooks);
        builder.Services.AddGuidelineProjection<ConsumerDbContext>(o =>
        {
            o.ConsumerGroup = consumerGroup;
            o.BootstrapServers = bootstrapServers;
        });
        builder.Services.AddGuidelineProjectionHandler<HookRecorder>();
        _host = builder.Build();
        await _host.StartAsync(TestContext.Current.CancellationToken);
    }

    public async Task StopAsync()
    {
        if (_host is null)
            return;
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
        _host = null;
    }

    public ConsumerDbContext Db() => new(new DbContextOptionsBuilder<ConsumerDbContext>().UseNpgsql(connectionString).Options);

    /// <summary>The projected guidelines, ordered by id; a classification without its header counts under an empty name.</summary>
    public async Task<List<ExpectedGuideline>> GuidelinesAsync()
    {
        await using var db = Db();
        var ct = TestContext.Current.CancellationToken;
        // One snapshot: a swap commits between two reads otherwise.
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var names = (await db.Set<ProjectedGuideline>().AsNoTracking().ToListAsync(ct)).ToDictionary(g => g.GuidelineId, g => g.Name);
        var classifications = (await db.Set<ProjectedClassification>().AsNoTracking().ToListAsync(ct)).ToLookup(c => c.GuidelineId);
        return names.Keys.Union(classifications.Select(c => c.Key))
            .Select(id => new ExpectedGuideline(id, names.GetValueOrDefault(id, ""),
                GuidelineTopicWorld.Describe(classifications[id].Select(c => (c.Identifier, c.Description ?? "")))))
            .OrderBy(g => g.GuidelineId)
            .ToList();
    }

    public async Task<CheckpointRow?> CheckpointAsync()
    {
        await using var db = Db();
        return await db.Database.SqlQueryRaw<CheckpointRow>(
                "SELECT next_offset AS \"NextOffset\", topic_id AS \"TopicId\" FROM guideline_checkpoint")
            .SingleOrDefaultAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Sets the stored read position and topic id, as if the consumer had read the topic with that id up to there.</summary>
    public async Task SetCheckpointAsync(long nextOffset, string? topicId)
    {
        await using var db = Db();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE guideline_checkpoint SET next_offset = {nextOffset}, topic_id = {topicId}", TestContext.Current.CancellationToken);
    }
}

/// <summary>The hooks a consuming service raised.</summary>
public sealed class HookLog
{
    public ConcurrentQueue<Guid> DeletedGuidelines { get; } = new();

    public ConcurrentQueue<(Guid GuidelineId, string Identifier)> DeletedClassifications { get; } = new();

    public ConcurrentQueue<(Guid GuidelineId, string Identifier, bool IsNew)> UpsertedClassifications { get; } = new();

    public void Clear()
    {
        DeletedGuidelines.Clear();
        DeletedClassifications.Clear();
        UpsertedClassifications.Clear();
    }
}

/// <summary>Records the hooks.</summary>
public sealed class HookRecorder(HookLog log) : IGuidelineProjectionHandler
{
    public Task OnBatchAppliedAsync(GuidelineChanges changes, CancellationToken cancellationToken)
    {
        foreach (var change in changes.DeletedGuidelines)
            log.DeletedGuidelines.Enqueue(change.GuidelineId);
        foreach (var change in changes.DeletedClassifications)
            log.DeletedClassifications.Enqueue((change.GuidelineId, change.ClassificationIdentifier));
        foreach (var change in changes.UpsertedClassifications)
            log.UpsertedClassifications.Enqueue((change.GuidelineId, change.ClassificationIdentifier, change.IsNew));
        return Task.CompletedTask;
    }
}

/// <summary>
/// A consumer that knows nothing but the contract's events: a plain consumer group from the earliest
/// offset that applies every event to dictionaries.
/// </summary>
public sealed class NaiveConsumer : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly ConcurrentDictionary<Guid, (string Name, ConcurrentDictionary<string, string> Classifications)> _guidelines = new();

    public NaiveConsumer(string bootstrapServers)
    {
        _loop = Task.Run(() =>
        {
            using var consumer = new ConsumerBuilder<string?, byte[]?>(new ConsumerConfig
            {
                BootstrapServers = bootstrapServers,
                GroupId = $"naive_{Guid.NewGuid():N}",
                AutoOffsetReset = AutoOffsetReset.Earliest,
            }).Build();
            consumer.Subscribe(GuidelineTopics.Guidelines);
            while (!_stop.IsCancellationRequested)
            {
                ConsumeResult<string?, byte[]?>? result;
                try
                {
                    result = consumer.Consume(TimeSpan.FromMilliseconds(250));
                }
                catch (ConsumeException)
                {
                    continue;
                }
                if (result?.Message is null)
                    continue;
                var type = result.Message.Headers?.TryGetLastBytes(GuidelineEventHeaders.Type, out var bytes) == true ? Encoding.UTF8.GetString(bytes) : null;
                Apply(GuidelineEventJson.Read(result.Message.Key, type, result.Message.Value));
            }
            consumer.Close();
        });
    }

    public List<ExpectedGuideline> Guidelines =>
        _guidelines.Select(g => new ExpectedGuideline(g.Key, g.Value.Name,
                GuidelineTopicWorld.Describe(g.Value.Classifications.Select(c => (c.Key, c.Value)))))
            .OrderBy(g => g.GuidelineId)
            .ToList();

    private void Apply(GuidelineEvent? guidelineEvent)
    {
        if (guidelineEvent is null)
            return;
        var id = guidelineEvent.GuidelineId;
        switch (guidelineEvent)
        {
            case GuidelineUpserted header:
                _guidelines.AddOrUpdate(id, _ => (header.Name, new()), (_, g) => (header.Name, g.Classifications));
                break;
            case ClassificationUpserted { Classification.ReferencedOnly: false } upserted:
                _guidelines.GetOrAdd(id, _ => ("", new())).Classifications[upserted.Classification.Identifier!] = upserted.Classification.Description ?? "";
                break;
            case ClassificationUpserted upserted when _guidelines.TryGetValue(id, out var referenced):
                referenced.Classifications.TryRemove(upserted.Classification.Identifier!, out _);
                break;
            case ClassificationDeleted deleted when _guidelines.TryGetValue(id, out var guideline):
                guideline.Classifications.TryRemove(deleted.ClassificationIdentifier, out _);
                if (guideline.Name.Length == 0 && guideline.Classifications.IsEmpty)
                    _guidelines.TryRemove(id, out _);
                break;
            case GuidelineDeleted when _guidelines.TryGetValue(id, out var header):
                if (header.Classifications.IsEmpty)
                    _guidelines.TryRemove(id, out _);
                else
                    _guidelines[id] = ("", header.Classifications);
                break;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _loop.Wait(TimeSpan.FromSeconds(10));
        _stop.Dispose();
    }
}

/// <summary>The checkpoint of a consuming service.</summary>
public sealed class CheckpointRow
{
    public long NextOffset { get; set; }

    public string? TopicId { get; set; }
}

/// <summary>A consuming service's DbContext with the projection.</summary>
public sealed class ConsumerDbContext(DbContextOptions<ConsumerDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyGuidelineProjection("guideline_");
}

/// <summary>
/// The real producer, with ways to delay a send, to act before one and to fail a commit. Sends are
/// handed to the producer in the order of the calls.
/// </summary>
public sealed class InterceptingProducer(KafkaProducer inner) : IKafkaProducer
{
    private readonly SemaphoreSlim _order = new(1, 1);

    /// <summary>Waits this long before every send.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Runs before a send, with its key and event type.</summary>
    public Func<string, string, Task>? BeforeSend { get; set; }

    /// <summary>The next commit succeeds but is reported as failed, once: a crash between the commit and saving it.</summary>
    public bool CrashAfterCommit { get; set; }

    /// <summary>The next commits, this many, are not made and fail as requiring an abort.</summary>
    public int CommitsRequiringAnAbort { get; set; }

    /// <summary>
    /// The next commit fails with an unknown outcome, once, as after a fatal error: true commits the
    /// transaction, false leaves it open. Either way the client is dropped, as the producer does.
    /// </summary>
    public bool? CommitOfUnknownOutcome { get; set; }

    /// <summary>From the begin to the end of the commit of the last committed transaction, and its messages.</summary>
    public (TimeSpan Duration, int Messages) LastTransaction { get; private set; }

    /// <summary>The transactions committed.</summary>
    public int Commits { get; private set; }

    /// <summary>The calls to the producer.</summary>
    public int Calls => _calls;

    private int _calls;

    private System.Diagnostics.Stopwatch _transaction = new();
    private int _messages;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        return inner.InitializeAsync(cancellationToken);
    }

    public async Task BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        await inner.BeginTransactionAsync(cancellationToken);
        _transaction = System.Diagnostics.Stopwatch.StartNew();
        _messages = 0;
    }

    public async Task<DeliveredPosition> ProduceAsync(
        string topic, string key, byte[]? value, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        var eventType = headers.Single(h => h.Key == GuidelineEventHeaders.Type).Value;
        Task<DeliveredPosition> delivery;
        await _order.WaitAsync(cancellationToken);
        try
        {
            if (Delay > TimeSpan.Zero)
                await Task.Delay(Delay, cancellationToken);
            if (BeforeSend is { } before)
                await before(key, eventType);
            // The inner producer queues the message before it returns.
            delivery = inner.ProduceAsync(topic, key, value, headers, cancellationToken);
            _messages++;
        }
        finally
        {
            _order.Release();
        }
        return await delivery;
    }

    public async Task CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        if (CommitsRequiringAnAbort > 0)
        {
            CommitsRequiringAnAbort--;
            throw new KafkaTxnRequiresAbortException(new Error(ErrorCode.InvalidProducerEpoch, "Simulated commit requiring an abort."));
        }
        if (CommitOfUnknownOutcome is { } committed)
        {
            CommitOfUnknownOutcome = null;
            if (committed)
            {
                await inner.CommitTransactionAsync(cancellationToken);
                Commits++;
            }
            inner.Dispose();
            throw new TransactionOutcomeUnknownException(
                "Simulated fatal error of the commit.", new KafkaException(new Error(ErrorCode.Local_Fatal, "simulated", isFatal: true)));
        }
        await inner.CommitTransactionAsync(cancellationToken);
        LastTransaction = (_transaction.Elapsed, _messages);
        Commits++;
        if (CrashAfterCommit)
        {
            CrashAfterCommit = false;
            throw new InvalidOperationException("Simulated crash after the commit.");
        }
    }

    public Task AbortTransactionAsync()
    {
        Interlocked.Increment(ref _calls);
        return inner.AbortTransactionAsync();
    }
}

/// <summary>The topic admin of the service, counting its calls.</summary>
public sealed class CountingTopicAdmin(KafkaTopicAdmin inner) : ITopicAdmin
{
    private int _calls;

    public int Calls => _calls;

    public Task<TopicState> EnsureTopicAsync(string topic, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _calls);
        return inner.EnsureTopicAsync(topic, ct);
    }
}

/// <summary>The topic reader of the service, counting its read backs.</summary>
public sealed class CountingTopicReader(KafkaTopicReader inner) : ITopicReader
{
    private int _calls;

    public int Calls => _calls;

    public Task<long> ReadAsync(string topic, Action<TopicMessage> onMessage, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _calls);
        return inner.ReadAsync(topic, onMessage, ct);
    }
}

/// <summary>Writes the log to the test output, which shows what happened when a test fails.</summary>
internal sealed class TestOutputLoggerProvider(string source) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new TestOutputLogger(source,
        // The SQL of every command would drown what the producer and the consumer do.
        categoryName.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) ? LogLevel.Warning : LogLevel.Information);

    public void Dispose()
    {
    }

    private sealed class TestOutputLogger(string source, LogLevel minimum) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            try
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"{DateTime.Now:HH:mm:ss.fff} {source} {logLevel}: {formatter(state, exception)}{(exception is null ? "" : " " + exception.Message)}");
            }
            catch (InvalidOperationException)
            {
                // Logged after the test finished.
            }
        }
    }
}
