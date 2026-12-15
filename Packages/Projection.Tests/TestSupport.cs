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
using DotNet.Testcontainers.Builders;
using Gaeco.Guideline.Projection.Entities;
using Gaeco.Guideline.Projection.Internal;
using Gaeco.Guideline.Projection.Testing;
using Gaeco.Guideline.Projection.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.Kafka;
using Testcontainers.PostgreSql;
using Xunit;
using Gaeco.Guideline.Contracts;

[assembly: AssemblyFixture(typeof(Containers))]

namespace Gaeco.Guideline.Projection.Tests;

/// <summary>One PostgreSQL and one Kafka container for all tests; each test uses a database of its own.</summary>
public sealed class Containers : IAsyncLifetime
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
            // transactions and compaction work the same. Memory is capped: other test runs share the host.
            Kafka = new KafkaBuilder("apache/kafka:3.7.2")
                .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx512m -Xms256m")
                .WithCreateParameterModifier(p => (p.HostConfig ??= new()).Memory = 1024L * 1024 * 1024)
                .Build();
            Postgres = new PostgreSqlBuilder("postgres:18")
                .WithCreateParameterModifier(p => (p.HostConfig ??= new()).Memory = 512L * 1024 * 1024)
                .Build();
            await Task.WhenAll(Kafka.StartAsync(), Postgres.StartAsync());
        }
        catch (DockerUnavailableException ex)
        {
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

    public void SkipWithoutDocker()
    {
        if (SkipReason is not null)
            Assert.Skip(SkipReason);
    }

    /// <summary>The connection string of a new database, created on first use.</summary>
    /// <remarks>
    /// Every database has a pool of its own. Idle connections close after two seconds, so the pools of
    /// finished tests do not use up the connections of the shared server.
    /// </remarks>
    public string NewDatabase() =>
        $"{Postgres!.GetConnectionString()};Database=projection_{Guid.NewGuid():N};Connection Idle Lifetime=2;Connection Pruning Interval=1";
}

/// <summary>A projection on its own PostgreSQL database, without Kafka.</summary>
internal sealed class DbProjection : IAsyncDisposable
{
    public const string ConsumerGroup = "test-group";

    private DbProjection(string connectionString, QueryTrackingBehavior tracking, bool retryOnFailure)
    {
        ConnectionString = connectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Log);
        services.AddDbContext<SampleDbContext>(o => o
            .UseNpgsql(connectionString, n =>
            {
                if (retryOnFailure)
                    n.EnableRetryOnFailure(maxRetryCount: 2, maxRetryDelay: TimeSpan.FromMilliseconds(10), errorCodesToAdd: null);
            })
            .UseQueryTrackingBehavior(tracking));
        services.AddGuidelineProjection<SampleDbContext>(o =>
        {
            o.ConsumerGroup = ConsumerGroup;
            o.BootstrapServers = "localhost:9092";
        });
        services.AddGuidelineProjectionHandler<RecordingHandler>();
        services.AddGuidelineProjector<SampleDbContext>();
        Services = services.BuildServiceProvider(validateScopes: true);
    }

    public string ConnectionString { get; }

    public ServiceProvider Services { get; }

    public HandlerLog Log { get; } = new();

    /// <param name="containers">The containers.</param>
    /// <param name="tracking">The query tracking default of the service's DbContext.</param>
    /// <param name="retryOnFailure">Whether the service's DbContext has <c>EnableRetryOnFailure</c>.</param>
    public static async Task<DbProjection> CreateAsync(
        Containers containers, QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll, bool retryOnFailure = false)
    {
        containers.SkipWithoutDocker();
        var projection = new DbProjection(containers.NewDatabase(), tracking, retryOnFailure);
        await using var scope = projection.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SampleDbContext>().Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        return projection;
    }

    /// <summary>Applies events one by one through the test API, each in its own scope.</summary>
    public async Task ApplyAsync(params GuidelineEvent[] events)
    {
        foreach (var guidelineEvent in events)
        {
            await using var scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<Testing.IGuidelineProjector>().ApplyAsync(guidelineEvent, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Runs <paramref name="work"/> with the internal projector in a scope of its own.</summary>
    public async Task<T> ProjectorAsync<T>(Func<GuidelineProjector<SampleDbContext>, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<GuidelineProjector<SampleDbContext>>());
    }

    public Task ProjectorAsync(Func<GuidelineProjector<SampleDbContext>, Task> work) =>
        ProjectorAsync(async p =>
        {
            await work(p);
            return true;
        });

    public async Task<T> DbAsync<T>(Func<SampleDbContext, Task<T>> query)
    {
        await using var scope = Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<SampleDbContext>());
    }

    public async Task<T> CatalogAsync<T>(Func<IGuidelineCatalog, Task<T>> query)
    {
        await using var scope = Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<IGuidelineCatalog>());
    }

    public Task<List<T>> RowsAsync<T>() where T : class =>
        DbAsync(db => db.Set<T>().AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));

    /// <summary>Every projection row without the timestamps, which a redelivery moves on purpose.</summary>
    public async Task<string> DumpAsync()
    {
        var guidelines = (await RowsAsync<ProjectedGuideline>()).OrderBy(g => g.GuidelineId)
            .Select(g => TestEvents.Json(new
            {
                g.GuidelineId, g.Name, g.SchemaVersion, g.GuidelineIdentifier, g.GuidelineDescription, g.DomainIdentifier, g.ComplexData, g.PublicationVersion,
            }));
        var classifications = (await RowsAsync<ProjectedClassification>()).OrderBy(c => c.GuidelineId).ThenBy(c => c.Identifier, StringComparer.Ordinal)
            .Select(c => TestEvents.Json(new
            {
                c.GuidelineId, c.Identifier, c.Id, c.Name, c.Description, c.Definition, c.Status, c.Version, c.Code, c.Parent, c.Children,
                c.PropertyCount,
            }));
        var cps = (await RowsAsync<ProjectedClassificationProperty>())
            .OrderBy(p => p.GuidelineId).ThenBy(p => p.ClassificationIdentifier, StringComparer.Ordinal).ThenBy(p => p.Position).Select(TestEvents.Json);
        var properties = (await RowsAsync<ProjectedProperty>()).OrderBy(p => p.GuidelineId).ThenBy(p => p.Identifier, StringComparer.Ordinal).Select(TestEvents.Json);
        var sets = (await RowsAsync<ProjectedPropertySet>()).OrderBy(s => s.GuidelineId).ThenBy(s => s.Identifier, StringComparer.Ordinal).Select(TestEvents.Json);
        return string.Join("\n", guidelines.Concat(classifications).Concat(cps).Concat(properties).Concat(sets));
    }

    public ValueTask DisposeAsync() => Services.DisposeAsync();
}

/// <summary>A consuming service's DbContext: its own table plus the projection, as a service would set it up.</summary>
public class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options)
{
    /// <summary>The service's prefix for the projection tables.</summary>
    public const string TablePrefix = "guideline_";

    /// <summary>The service's own data, written by <see cref="RecordingHandler"/> inside the projection transaction.</summary>
    public DbSet<HandledEvent> HandledEvents => Set<HandledEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<HandledEvent>(e =>
        {
            e.ToTable("handled_event");
            e.HasKey(h => h.Id);
        });
        modelBuilder.ApplyGuidelineProjection(TablePrefix);
    }
}

/// <summary>A row a handler writes per change, to see effects commit or roll back with the projection.</summary>
public class HandledEvent
{
    public int Id { get; set; }

    public string Hook { get; set; } = string.Empty;

    public Guid GuidelineId { get; set; }

    public string? ClassificationIdentifier { get; set; }
}

/// <summary>The <see cref="HandledEvent.Hook"/> of each kind of change.</summary>
public static class Hooks
{
    public const string GuidelineUpserted = "GuidelineUpserted";
    public const string GuidelineDeleted = "GuidelineDeleted";
    public const string ClassificationUpserted = "ClassificationUpserted";
    public const string ClassificationDeleted = "ClassificationDeleted";
}

/// <summary>What the handlers saw, across scopes.</summary>
public sealed class HandlerLog
{
    private readonly Lock _lock = new();
    private readonly List<GuidelineChanges> _batches = [];

    /// <summary>How many more handler calls throw, to simulate a failing reaction.</summary>
    public int FailuresLeft { get; set; }

    /// <summary>A handler call with a change for which this returns true throws.</summary>
    public Func<object, bool>? FailWhen { get; set; }

    /// <summary>Runs inside every handler call, in its transaction, with the handler's DbContext.</summary>
    public Func<SampleDbContext, GuidelineChanges, Task>? OnCall { get; set; }

    /// <summary>The handler calls, one per batch that changed something.</summary>
    public List<GuidelineChanges> Batches
    {
        get
        {
            lock (_lock)
                return [.. _batches];
        }
    }

    /// <summary>
    /// The changes of all calls; per call the upserted headers, the upserted classifications, the
    /// deleted classifications, the deleted headers.
    /// </summary>
    public List<object> Calls => Batches.SelectMany(Changes).ToList();

    /// <summary>The topics of the caught-up calls.</summary>
    public ConcurrentQueue<string> CaughtUp { get; } = new();

    public void Add(GuidelineChanges changes)
    {
        lock (_lock)
            _batches.Add(changes);
    }

    public List<T> Of<T>() => Calls.OfType<T>().ToList();

    public void Clear()
    {
        lock (_lock)
            _batches.Clear();
    }

    public static IEnumerable<object> Changes(GuidelineChanges changes) =>
        changes.UpsertedGuidelines.Cast<object>()
            .Concat(changes.UpsertedClassifications)
            .Concat(changes.DeletedClassifications)
            .Concat(changes.DeletedGuidelines);
}

/// <summary>Records every handler call and writes a <see cref="HandledEvent"/> per change through the shared DbContext.</summary>
public sealed class RecordingHandler(SampleDbContext db, HandlerLog log) : IGuidelineProjectionHandler
{
    public async Task OnBatchAppliedAsync(GuidelineChanges changes, CancellationToken cancellationToken)
    {
        foreach (var change in HandlerLog.Changes(changes))
        {
            var (hook, guidelineId, classificationIdentifier) = change switch
            {
                GuidelineUpsertedChange c => (Hooks.GuidelineUpserted, c.GuidelineId, (string?)null),
                GuidelineDeletedChange c => (Hooks.GuidelineDeleted, c.GuidelineId, null),
                ClassificationUpsertedChange c => (Hooks.ClassificationUpserted, c.GuidelineId, c.ClassificationIdentifier),
                ClassificationDeletedChange c => (Hooks.ClassificationDeleted, c.GuidelineId, c.ClassificationIdentifier),
                _ => throw new ArgumentException(change.GetType().Name),
            };
            db.HandledEvents.Add(new HandledEvent { Hook = hook, GuidelineId = guidelineId, ClassificationIdentifier = classificationIdentifier });
        }
        if (log.FailWhen is { } failWhen && HandlerLog.Changes(changes).Any(failWhen))
            throw new InvalidOperationException("Simulated handler failure.");
        if (log.FailuresLeft > 0)
        {
            log.FailuresLeft--;
            throw new InvalidOperationException("Simulated handler failure.");
        }
        if (log.OnCall is { } onCall)
            await onCall(db, changes);
        log.Add(changes);
    }

    public Task OnCaughtUpAsync(string topic, CancellationToken cancellationToken)
    {
        log.CaughtUp.Enqueue(topic);
        return Task.CompletedTask;
    }
}

/// <summary>Keeps every log message of Information and above.</summary>
public sealed class LogCapture : ILoggerProvider
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(LogCapture owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                owner.Messages.Enqueue(formatter(state, exception));
        }
    }
}

/// <summary>Builders for guideline events.</summary>
internal static class TestEvents
{
    public static readonly Guid G1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid G2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid G3 = Guid.Parse("33333333-3333-3333-3333-333333333333");

    /// <summary>A guideline id no test projects.</summary>
    public static readonly Guid Unknown = Guid.Parse("99999999-9999-9999-9999-999999999999");

    public static GuidelineUpserted Header(Guid guidelineId, string name = "Guideline") => new()
    {
        GuidelineId = guidelineId,
        Name = name,
        SchemaVersion = "3.0",
        Guideline = new GuidelineElement
        {
            Id = "g-id", Identifier = "G", Name = "Guideline element", Description = "A long description",
            Definition = "https://example.org/g", Status = "Active", Version = "1.2",
        },
        Domain = new GuidelineElement { Id = "d-id", Identifier = "IFC", Name = "Domain", Status = "Active", Version = "4.3" },
        ComplexData = new GuidelineElement { Id = "cd-id", Name = "Complex data" },
    };

    public static PropertySetContent Set(string identifier) => new()
    {
        Id = "ps-" + identifier, Identifier = identifier, Name = identifier + " name", Status = "Active",
    };

    public static PropertyContent Property(string identifier, string? name = null) => new()
    {
        Id = "p-" + identifier,
        Identifier = identifier,
        Name = name ?? identifier + " name",
        Definition = "https://example.org/" + identifier,
        Status = "Active",
        StorageType = "String",
        Code = identifier,
    };

    public static ClassificationPropertyContent Cp(
        string id, PropertyContent? property, PropertySetContent? set, PropertyAssignmentContent? assignment = null) => new()
    {
        Id = id,
        Identifier = property?.Identifier ?? id,
        Status = "Active",
        Property = property,
        PropertySet = set,
        Assignment = assignment ?? new PropertyAssignmentContent { Id = "a-" + id },
    };

    /// <summary>A classification whose classification properties use the given (property, property set) pairs.</summary>
    public static ClassificationContent Classification(string identifier, params (string Property, string? Set)[] uses) => new()
    {
        Id = "c-" + identifier,
        Identifier = identifier,
        Name = identifier + " name",
        Code = identifier,
        Status = "Active",
        Properties = uses.Length == 0
            ? null
            : uses.Select((u, i) => Cp($"cp{i}", Property(u.Property), u.Set is null ? null : Set(u.Set))).ToList(),
    };

    /// <summary>
    /// A classification with everything the contract can carry: a duplicate property identifier in
    /// two property sets, enum values, a super-enum parent, a missing assignment, both raw
    /// definition forms and a property and property set without identifier.
    /// </summary>
    public static ClassificationContent Rich() => new()
    {
        Id = "c-wall",
        Identifier = "IfcWall",
        Name = "Wall",
        Description = "A vertical construction that bounds or subdivides spaces. " + new string('x', 5000),
        Definition = "https://example.org/IfcWall",
        Status = "Active",
        Version = "4.3",
        Code = "IfcWall",
        Parent = "IfcBuiltElement",
        Children = ["IfcWallStandardCase", null, "IfcWallElementedCase"],
        Properties =
        [
            Cp("cp-height-a", Property("Height"), Set("Pset_A"), new PropertyAssignmentContent
            {
                Id = "a1", Kind = AssignmentKinds.Simple, Min = "0", MinIsInclusive = true, Max = "10",
            }) with { IsRequired = true, SortNumber = 3, DefaultValue = "2.5", Reference = "https://example.org/ref", Version = "1" },
            Cp("cp-color", Property("Color") with
            {
                Kind = PropertyKinds.Enum,
                Enums =
                [
                    new EnumItemContent { Id = "e1", Name = "Red", Values = new Dictionary<string, string> { ["de"] = "Rot", ["en"] = "Red" } },
                    new EnumItemContent { Id = "e2", Name = "Blue" },
                ],
            }, Set("Pset_A"), new PropertyAssignmentContent
            {
                Id = "a2", Kind = AssignmentKinds.Enum, SelectedEnumId = "e1", FreeTextEnabled = true,
            }),
            // The same property again, in another property set, explicitly without a definition.
            Cp("cp-height-b", Property("Height"), Set("Pset_B")) with { Definition = "", IsReadonly = true },
            Cp("cp-level", Property("Level") with
            {
                Kind = PropertyKinds.SuperEnum,
                Item = new ComplexDataItemContent { Id = "item", Identifier = "Tree", Path = "trees/level.csv" },
                Level = 2,
                ReferencedOnly = true,
            }, Set("Pset_C") with { ReferencedOnly = true }, new PropertyAssignmentContent
            {
                Id = "a4",
                Kind = AssignmentKinds.SuperEnum,
                Parent = new ClassificationPropertyReference { ClassificationIdentifier = "IfcWall", ClassificationPropertyId = "cp-color" },
            }),
            Cp("cp-note", Property("Note") with { Kind = PropertyKinds.Simple, Min = "a", Max = "z", MaxIsInclusive = true }, null)
                with { Assignment = null, Definition = "Own definition" },
            Cp("cp-unkeyed", Property("unused") with { Identifier = null, Name = "No identifier" }, Set("x") with { Identifier = null },
                new PropertyAssignmentContent { Id = "a6", Kind = AssignmentKinds.Plain, Parent = new ClassificationPropertyReference() }),
        ],
    };

    public static ClassificationUpserted Upsert(Guid guidelineId, ClassificationContent classification) =>
        new() { GuidelineId = guidelineId, Classification = classification };

    public static ClassificationDeleted Delete(Guid guidelineId, string identifier) =>
        new() { GuidelineId = guidelineId, ClassificationIdentifier = identifier };

    public static GuidelineDeleted DeleteGuideline(Guid guidelineId) => new() { GuidelineId = guidelineId };

    public static string Json<T>(T value) => GuidelineEventJson.Serialize(value);

    /// <summary>The decoded message of an event, as the reader passes it to the projector.</summary>
    public static GuidelineMessage Message(GuidelineEvent guidelineEvent) => GuidelineMessage.From(guidelineEvent);

    /// <summary>Classification identifiers that sort after the ones above.</summary>
    public static List<string> Identifiers(int count, int start = 0) =>
        Enumerable.Range(start, count).Select(i => $"Z{i:D6}").ToList();
}
