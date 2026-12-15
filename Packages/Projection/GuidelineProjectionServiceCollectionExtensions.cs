// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Confluent.Kafka;
using Gaeco.Guideline.Projection.Internal;
using Gaeco.Guideline.Projection.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Gaeco.Guideline.Contracts;

namespace Gaeco.Guideline.Projection;

/// <summary>Registers the guideline projection.</summary>
public static class GuidelineProjectionServiceCollectionExtensions
{
    /// <summary>
    /// Keeps a projection of the gaeco guidelines in <typeparamref name="TDbContext"/>: the reader of
    /// <see cref="GuidelineTopics.Guidelines"/> as a hosted service, <see cref="IGuidelineCatalog"/> and
    /// <see cref="IGuidelineQueries"/> (scoped), and <see cref="IGuidelineProjectionProgress"/> (singleton).
    /// Tests add <see cref="IGuidelineProjector"/> with
    /// <see cref="GuidelineProjectorServiceCollectionExtensions.AddGuidelineProjector{TDbContext}"/>. One
    /// projection per service, and one running reader per database.
    /// </summary>
    /// <typeparam name="TDbContext">The service's DbContext on PostgreSQL; it calls <see cref="GuidelineProjectionModelBuilderExtensions.ApplyGuidelineProjection"/>.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Sets <see cref="GuidelineProjectionOptions.ConsumerGroup"/> and <see cref="GuidelineProjectionOptions.BootstrapServers"/>.</param>
    /// <returns>The service collection, for chaining.</returns>
    /// <exception cref="ArgumentException">A required option is missing.</exception>
    /// <exception cref="InvalidOperationException">The projection is registered already.</exception>
    public static IServiceCollection AddGuidelineProjection<TDbContext>(this IServiceCollection services, Action<GuidelineProjectionOptions> configure)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new GuidelineProjectionOptions();
        configure(options);
        if (string.IsNullOrWhiteSpace(options.ConsumerGroup))
            throw new ArgumentException($"{nameof(GuidelineProjectionOptions.ConsumerGroup)} is required, e.g. \"app-my-service.guideline\".", nameof(configure));
        if (string.IsNullOrWhiteSpace(options.BootstrapServers))
            throw new ArgumentException($"{nameof(GuidelineProjectionOptions.BootstrapServers)} is required: pass the Kafka address from the service's own Kafka settings.", nameof(configure));
        if (services.Any(d => d.ServiceType == typeof(IOptions<GuidelineProjectionOptions>)))
            throw new InvalidOperationException($"{nameof(AddGuidelineProjection)} was already called; a service keeps one guideline projection.");

        services.AddSingleton(Options.Create(options));
        services.AddScoped<GuidelineProjector<TDbContext>>();
        services.AddScoped<IGuidelineCatalog, GuidelineCatalog<TDbContext>>();
        services.AddScoped<IGuidelineQueries, GuidelineQueries<TDbContext>>();
        services.AddSingleton<GuidelineProjectionProgressTracker>();
        services.AddSingleton<IGuidelineProjectionProgress>(provider => provider.GetRequiredService<GuidelineProjectionProgressTracker>());
        services.AddHostedService<GuidelineProjectionConsumer<TDbContext>>();
        return services;
    }

    /// <summary>
    /// Adds a scoped <see cref="IGuidelineProjectionHandler"/>, called with what each batch changed
    /// inside its transaction. Handlers run in registration order.
    /// </summary>
    /// <typeparam name="THandler">The handler.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddGuidelineProjectionHandler<THandler>(this IServiceCollection services)
        where THandler : class, IGuidelineProjectionHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IGuidelineProjectionHandler, THandler>());
        return services;
    }
}

/// <summary>The settings of the guideline projection.</summary>
public sealed class GuidelineProjectionOptions
{
    /// <summary>
    /// The Kafka consumer group and client id, e.g. <c>"app-my-service.guideline"</c>. The reader commits
    /// its position there for monitoring only; the checkpoint stores it as information.
    /// </summary>
    public string? ConsumerGroup { get; set; }

    /// <summary>The Kafka bootstrap servers, from the service's own Kafka settings.</summary>
    public string? BootstrapServers { get; set; }

    /// <summary>
    /// Optional: adds the service's settings to the reader's consumer, e.g. the login. The settings of
    /// the reading rules (bootstrap servers, group and client id, isolation level, offset reset, offset
    /// store, auto commit, partition EOF, fetch wait and backoff) are applied after it, so it cannot
    /// change them.
    /// </summary>
    public Action<ClientConfig>? ConfigureKafka { get; set; }
}
