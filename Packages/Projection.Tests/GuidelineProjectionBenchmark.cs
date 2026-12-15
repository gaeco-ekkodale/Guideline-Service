// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Data.Common;
using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using Gaeco.Guideline.Projection.Entities;
using Gaeco.Guideline.Projection.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Testcontainers.PostgreSql;
using Xunit;
using Gaeco.Guideline.Contracts;

namespace Gaeco.Guideline.Projection.Tests;

/// <summary>
/// Applies an IFC-sized guideline (1,418 classifications, about 246,700 classification properties)
/// through the consumer's message handling against PostgreSQL, without a broker: the upload, the same
/// again, a re-upload that changes every classification and drops half of the properties, and the
/// deletion. Before the re-upload and the deletion the database is vacuumed and restarted, so they
/// read from disk as a service does that stored the guideline a while ago; with little memory (32 MB
/// shared buffers, 256 MB for the container) what a transaction touches again comes from disk as well.
/// Statements over a second are logged with their plan. Runs only with
/// <c>GAECO_PROJECTION_BENCHMARK=1</c> and Docker; the times go to the test output.
/// <c>GAECO_PROJECTION_BENCHMARK_MODE</c> (e.g. <c>batched</c>) runs one mode only;
/// <c>GAECO_PROJECTION_BENCHMARK_DATA</c> names a host directory to keep the database in, a bind
/// mount like the local stack's.
/// </summary>
public sealed class GuidelineProjectionBenchmark : IAsyncLifetime
{
    private const int Classifications = 1_418;
    private const int PropertiesPerClassification = 174;
    private const int DistinctProperties = 3_000;

    // Each revision uses DistinctProperties properties, starting this many later than the one before.
    private const int PropertyShift = DistinctProperties / 2;
    private const int DistinctPropertySets = 600;

    private static readonly Guid Ifc = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    private PostgreSqlContainer? _postgres;
    private string? _dataDirectory;

    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("GAECO_PROJECTION_BENCHMARK") != "1")
            return;
        try
        {
            var builder = new PostgreSqlBuilder("postgres:18")
                .WithCommand("-c", "shared_buffers=32MB",
                    "-c", "shared_preload_libraries=auto_explain", "-c", "auto_explain.log_min_duration=1s",
                    "-c", "auto_explain.log_analyze=on", "-c", "auto_explain.log_buffers=on", "-c", "auto_explain.log_timing=off")
                .WithCreateParameterModifier(p => (p.HostConfig ??= new()).Memory = 256L * 1024 * 1024);
            if (Environment.GetEnvironmentVariable("GAECO_PROJECTION_BENCHMARK_DATA") is { Length: > 0 } data)
            {
                _dataDirectory = Path.Combine(data, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_dataDirectory);
                builder = builder.WithBindMount(_dataDirectory, "/var/lib/postgresql");
            }
            _postgres = builder.Build();
            await _postgres.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (DockerUnavailableException)
        {
            _postgres = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_postgres is not null)
            await _postgres.DisposeAsync();
        if (_dataDirectory is not null)
            Directory.Delete(_dataDirectory, recursive: true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task IfcSizedGuideline(bool batched, bool upsertHook)
    {
        if (_postgres is null)
            Assert.Skip("Set GAECO_PROJECTION_BENCHMARK=1 and start Docker to run the benchmark.");

        var initial = Messages(revision: 0);
        var changed = Messages(revision: 1);
        var mode = (batched ? "batched" : "one by one") + (upsertHook ? " + OnClassificationUpsertedAsync hook" : "");
        if (Environment.GetEnvironmentVariable("GAECO_PROJECTION_BENCHMARK_MODE") is { Length: > 0 } only && only != mode)
            Assert.Skip($"Only {only} runs.");
        var database = $"bench_{batched}_{upsertHook}".ToLowerInvariant();
        var services = BuildServices(database, upsertHook);
        var offset = 0L;
        await StartReadingAsync(services);

        var timer = services.GetRequiredService<CommandTimer>();

        // Vacuumed as autovacuum does after a while, then restarted with an empty cache.
        async Task RestartAsync()
        {
            await using (var scope = services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<SampleDbContext>().Database.ExecuteSqlRawAsync("VACUUM (ANALYZE)", TestContext.Current.CancellationToken);
            await services.DisposeAsync();
            Npgsql.NpgsqlConnection.ClearAllPools();
            await _postgres!.StopAsync(TestContext.Current.CancellationToken);
            await _postgres.StartAsync(TestContext.Current.CancellationToken);
            services = BuildServices(database, upsertHook);
            timer = services.GetRequiredService<CommandTimer>();
        }

        async Task<string> RunAsync(IReadOnlyList<(string Key, string Type, byte[]? Body)> messages)
        {
            timer.Reset();
            var watch = Stopwatch.StartNew();
            foreach (var batch in batched ? Batches(messages) : messages.Select(m => (IReadOnlyList<(string Key, string Type, byte[]? Body)>)[m]))
            {
                await ApplyAsync(services, offset, batch);
                offset += batch.Count;
            }
            return $"{watch.Elapsed.TotalSeconds:F1} s ({timer.Commands} commands, {timer.Elapsed.TotalSeconds:F1} s executing them, longest {timer.Longest.TotalSeconds:F2} s)";
        }

        var first = await RunAsync(initial);
        var again = await RunAsync(initial);
        await RestartAsync();
        var replaced = await RunAsync(changed);

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
            var rows = db.Set<ProjectedClassificationProperty>();
            Assert.Equal(Classifications * PropertiesPerClassification, await rows.CountAsync(TestContext.Current.CancellationToken));
            Assert.Equal(
                await rows.Select(r => r.PropertyIdentifier).Distinct().CountAsync(TestContext.Current.CancellationToken),
                await db.Set<ProjectedProperty>().CountAsync(TestContext.Current.CancellationToken));
            Assert.Equal(
                await rows.Select(r => r.PropertySetIdentifier).Distinct().CountAsync(TestContext.Current.CancellationToken),
                await db.Set<ProjectedPropertySet>().CountAsync(TestContext.Current.CancellationToken));
        }

        await RestartAsync();

        var deleted = await RunAsync([
            .. Enumerable.Range(0, Classifications).Select(c => (GuidelineEventKeys.Classification(Ifc, $"IfcClass{c:D4}"), GuidelineEventTypes.ClassificationDeleted, (byte[]?)null)),
            (GuidelineEventKeys.Guideline(Ifc), GuidelineEventTypes.GuidelineDeleted, null)]);

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
            Assert.Equal(0, await db.Set<ProjectedClassificationProperty>().CountAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, await db.Set<ProjectedProperty>().CountAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, await db.Set<ProjectedPropertySet>().CountAsync(TestContext.Current.CancellationToken));
            Assert.Equal(offset, (await db.Set<GuidelineCheckpoint>().SingleAsync(TestContext.Current.CancellationToken)).NextOffset);
        }
        Report(mode, initial, first, again, replaced, deleted);
        await services.DisposeAsync();
        var (stdout, stderr) = await _postgres!.GetLogsAsync(ct: TestContext.Current.CancellationToken);
        foreach (var line in (stdout + stderr).Split('\n').SkipWhile(l => !l.Contains("duration:")))
            TestContext.Current.TestOutputHelper!.WriteLine(line);
    }

    /// <summary>The batches the consumer forms when everything is already fetched.</summary>
    private static IEnumerable<IReadOnlyList<(string Key, string Type, byte[]? Body)>> Batches(IReadOnlyList<(string Key, string Type, byte[]? Body)> messages)
    {
        var batch = new List<(string Key, string Type, byte[]? Body)>();
        var bytes = 0L;
        foreach (var message in messages)
        {
            batch.Add(message);
            bytes += message.Body?.Length ?? 0;
            if (batch.Count == GuidelineProjectionConsumer<SampleDbContext>.MaxBatchSize || bytes >= GuidelineProjectionConsumer<SampleDbContext>.MaxBatchBytes)
            {
                yield return batch;
                (batch, bytes) = ([], 0);
            }
        }
        if (batch.Count > 0)
            yield return batch;
    }

    /// <summary>A checkpoint at 0 that is not rebuilding, as after a rebuild of an empty topic.</summary>
    private static async Task StartReadingAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var projector = scope.ServiceProvider.GetRequiredService<GuidelineProjector<SampleDbContext>>();
        var generation = await projector.StartRebuildAsync(GuidelineTopics.Guidelines, "bench", 0, null, TestContext.Current.CancellationToken);
        await projector.FinishRebuildAsync(GuidelineTopics.Guidelines, 0, generation, 0, TestContext.Current.CancellationToken);
    }

    /// <summary>Decodes the messages as the reader does and applies them as one batch from <paramref name="from"/>.</summary>
    private static async Task ApplyAsync(IServiceProvider services, long from, IReadOnlyList<(string Key, string Type, byte[]? Body)> batch)
    {
        var messages = batch.Select(m => GuidelineEventJson.Read(m.Key, m.Type, m.Body) is { } e
            ? GuidelineMessage.From(e)
            : null).OfType<GuidelineMessage>().ToList();
        await using var scope = services.CreateAsyncScope();
        var projector = scope.ServiceProvider.GetRequiredService<GuidelineProjector<SampleDbContext>>();
        var checkpoint = (await projector.ReadCheckpointAsync(GuidelineTopics.Guidelines, TestContext.Current.CancellationToken))!;
        await projector.ApplyAsync(
            [new TopicBatch(GuidelineTopics.Guidelines, from, from + batch.Count, checkpoint.Generation, checkpoint.Rebuilding, messages)],
            TestContext.Current.CancellationToken);
    }

    private static void Report(string mode, IReadOnlyList<(string Key, string Type, byte[]? Body)> messages, string first, string again, string replaced, string deleted)
    {
        var megabytes = messages.Sum(m => (long)(m.Body?.Length ?? 0)) / 1024.0 / 1024.0;
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"{mode}: {messages.Count} messages, {megabytes:F0} MB; initial {first}; unchanged again {again}; every classification changed, half of the properties dropped (cold) {replaced}; deleted (cold) {deleted}");
    }

    private ServiceProvider BuildServices(string database, bool upsertHook)
    {
        var connectionString = new Npgsql.NpgsqlConnectionStringBuilder(_postgres!.GetConnectionString()) { Database = database }.ConnectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HandlerLog>();
        services.AddSingleton<CommandTimer>();
        services.AddDbContext<SampleDbContext>((provider, o) => o
            .UseNpgsql(connectionString, n => n.EnableRetryOnFailure())
            .AddInterceptors(provider.GetRequiredService<CommandTimer>()));
        services.AddGuidelineProjection<SampleDbContext>(o =>
        {
            o.ConsumerGroup = "benchmark";
            o.BootstrapServers = "localhost:9092";
        });
        if (upsertHook)
            services.AddGuidelineProjectionHandler<UpsertHook>();
        var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<SampleDbContext>().Database.EnsureCreated();
        return provider;
    }

    /// <summary>
    /// The header and one event per classification, serialized as the GuidelineService sends them. Each
    /// revision changes every classification and uses other properties.
    /// </summary>
    private static List<(string Key, string Type, byte[]? Body)> Messages(int revision)
    {
        var random = new Random(42);
        var properties = Enumerable.Range(0, DistinctProperties + revision * PropertyShift).Select(i => new PropertyContent
        {
            Id = $"p-{i:D4}",
            Identifier = $"Property{i:D4}",
            Name = $"Property {i}",
            Description = Text(random, 250),
            Definition = $"https://identifier.buildingsmart.org/uri/buildingsmart/ifc/4.3/prop/Property{i:D4}",
            Status = "Active",
            Version = "4.3",
            StorageType = i % 3 == 0 ? "Real" : "String",
            UnitType = i % 3 == 0 ? "LENGTHUNIT" : null,
            Code = $"Property{i:D4}",
            Kind = i % 10 == 0 ? PropertyKinds.Enum : PropertyKinds.Simple,
            Enums = i % 10 == 0 ? Enumerable.Range(0, 6).Select(e => new EnumItemContent { Id = $"e-{i}-{e}", Name = $"VALUE_{e}" }).ToList() : null,
        }).ToList();
        var sets = Enumerable.Range(0, DistinctPropertySets).Select(i => new PropertySetContent
        {
            Id = $"ps-{i:D3}", Identifier = $"Pset_{i:D3}", Name = $"Pset {i}", Description = Text(random, 120), Status = "Active",
        }).ToList();

        var messages = new List<(string, string, byte[]?)>
        {
            (GuidelineEventKeys.Guideline(Ifc), GuidelineEventTypes.GuidelineUpserted, GuidelineEventJson.SerializeToUtf8Bytes(TestEvents.Header(Ifc, "IFC 4.3"))),
        };
        for (var c = 0; c < Classifications; c++)
        {
            var classification = new ClassificationContent
            {
                Id = $"c-{c:D4}",
                Identifier = $"IfcClass{c:D4}",
                Name = $"Class {c}",
                Description = Text(random, 400) + (revision == 0 ? "" : $" (revision {revision})"),
                Definition = $"https://identifier.buildingsmart.org/uri/buildingsmart/ifc/4.3/class/IfcClass{c:D4}",
                Status = "Active",
                Version = "4.3",
                Code = $"IfcClass{c:D4}",
                Parent = c == 0 ? null : $"IfcClass{(c - 1) / 4:D4}",
                Children = [$"IfcClass{c * 4 + 1:D4}", $"IfcClass{c * 4 + 2:D4}"],
                Properties = Enumerable.Range(0, PropertiesPerClassification).Select(i =>
                {
                    var property = properties[revision * PropertyShift + random.Next(DistinctProperties)];
                    return new ClassificationPropertyContent
                    {
                        Id = $"cp-{c}-{i}",
                        Identifier = property.Identifier,
                        Definition = Text(random, 600),
                        Status = "Active",
                        Version = "4.3",
                        SortNumber = i,
                        Property = property,
                        PropertySet = sets[random.Next(DistinctPropertySets)],
                        Assignment = new PropertyAssignmentContent { Id = $"a-{c}-{i}", Kind = AssignmentKinds.Simple },
                    };
                }).ToList(),
            };
            messages.Add((GuidelineEventKeys.Classification(Ifc, classification.Identifier), GuidelineEventTypes.ClassificationUpserted,
                GuidelineEventJson.SerializeToUtf8Bytes(new ClassificationUpserted { GuidelineId = Ifc, Classification = classification })));
        }
        return messages;
    }

    private static string Text(Random random, int length)
    {
        const string words = "the wall slab beam column door window space covering roof stair ramp member plate railing ";
        var start = random.Next(words.Length / 2);
        var text = new System.Text.StringBuilder(length);
        while (text.Length < length)
            text.Append(words, start, words.Length - start);
        return text.ToString(0, length);
    }

    /// <summary>Does nothing; with a handler registered, a batch also reads what its changes need (other guidelines, orphaned properties).</summary>
    private sealed class UpsertHook : IGuidelineProjectionHandler
    {
        public Task OnBatchAppliedAsync(GuidelineChanges changes, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Counts the database commands and the time until each returned its first result.</summary>
    private sealed class CommandTimer : DbCommandInterceptor
    {
        private long _ticks;
        private long _longestTicks;
        private int _commands;

        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

        /// <summary>The longest single command, which the command timeout limits.</summary>
        public TimeSpan Longest => TimeSpan.FromTicks(Interlocked.Read(ref _longestTicks));

        public int Commands => _commands;

        public void Reset() => (_ticks, _longestTicks, _commands) = (0, 0, 0);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Count(eventData);
            return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Count(eventData);
            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
        {
            Count(eventData);
            return base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
        }

        private void Count(CommandExecutedEventData eventData)
        {
            Interlocked.Add(ref _ticks, eventData.Duration.Ticks);
            Interlocked.Increment(ref _commands);
            var ticks = eventData.Duration.Ticks;
            for (var longest = Interlocked.Read(ref _longestTicks); ticks > longest; longest = Interlocked.Read(ref _longestTicks))
            {
                if (Interlocked.CompareExchange(ref _longestTicks, ticks, longest) == longest)
                    break;
            }
        }
    }
}
