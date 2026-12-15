// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text;
using Confluent.Kafka;
using Gaeco.Guideline.Api.Options;
using Microsoft.Extensions.Options;

namespace Gaeco.Guideline.Api.Messaging;

/// <summary>Where the broker stored a produced message.</summary>
/// <param name="Partition">The partition the message was written to.</param>
/// <param name="Offset">The offset of the message in that partition.</param>
public readonly record struct DeliveredPosition(int Partition, long Offset);

/// <summary>
/// The producer failed so that whether its transaction is on the topic is unknown: a fatal error
/// (e.g. fenced), a commit still failing after <see cref="KafkaProducer.MaxCommitAttempts"/>, or an
/// abort that failed. The producer was disposed; the next transaction creates a new one. Nothing of
/// the transaction may be recorded; the topic check tells what is on the topic.
/// </summary>
/// <param name="message">What failed.</param>
/// <param name="innerException">The error of the producer.</param>
public sealed class TransactionOutcomeUnknownException(string message, Exception innerException) : Exception(message, innerException);

/// <summary>
/// The transactional producer of the service: every message goes out in a transaction, which
/// readers with <c>isolation.level=read_committed</c> see whole or not at all.
/// </summary>
public interface IKafkaProducer
{
	/// <summary>
	/// Initializes the producer with its fixed <c>transactional.id</c> unless it is already, which
	/// aborts a transaction an earlier producer with the same id left open and fences that producer.
	/// </summary>
	/// <param name="cancellationToken">A cancellation token to stop waiting.</param>
	Task InitializeAsync(CancellationToken cancellationToken = default);

	/// <summary>
	/// Begins a transaction, initializing the producer first if it is not
	/// (<see cref="InitializeAsync"/>), e.g. after a failure.
	/// </summary>
	/// <param name="cancellationToken">A cancellation token.</param>
	Task BeginTransactionAsync(CancellationToken cancellationToken = default);

	/// <summary>
	/// Sends a message in the open transaction. Messages of a partition are stored in the order of the
	/// calls, also while earlier ones are not acknowledged yet.
	/// </summary>
	/// <param name="topic">The topic.</param>
	/// <param name="key">The message key, which decides the partition.</param>
	/// <param name="value">The message body, or null for a tombstone.</param>
	/// <param name="headers">The message headers, as UTF-8 strings.</param>
	/// <param name="cancellationToken">A token to stop waiting for the acknowledgement.</param>
	/// <returns>Where the broker stored the message, once acknowledged.</returns>
	Task<DeliveredPosition> ProduceAsync(
		string topic, string key, byte[]? value, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken = default);

	/// <summary>
	/// Commits the open transaction once every message of it is acknowledged. A commit that fails with
	/// a retriable error is called again for the same transaction.
	/// </summary>
	/// <param name="cancellationToken">A cancellation token.</param>
	/// <exception cref="KafkaTxnRequiresAbortException">
	/// The transaction is not committed and stays open for <see cref="AbortTransactionAsync"/>; a new
	/// transaction may send all of it again.
	/// </exception>
	/// <exception cref="TransactionOutcomeUnknownException">Whether the transaction is committed is unknown.</exception>
	Task CommitTransactionAsync(CancellationToken cancellationToken = default);

	/// <summary>Aborts the open transaction, if any; readers never see its messages.</summary>
	/// <exception cref="TransactionOutcomeUnknownException">The abort failed.</exception>
	Task AbortTransactionAsync();
}

/// <summary>
/// The Kafka producer of the service: transactional with the fixed id
/// <see cref="KafkaOptions.TransactionalId"/>, acknowledged by all in-sync replicas, zstd compressed.
/// </summary>
/// <remarks>
/// <para>
/// The fixed id makes the topic single-writer: a producer that initializes with it fences every
/// earlier one, also of another instance, and aborts the transaction it left open.
/// </para>
/// <para>
/// A commit that fails with a retriable error (<see cref="KafkaRetriableException"/>, e.g. a
/// timeout) is called again, as it may be under way already, up to <see cref="MaxCommitAttempts"/>
/// times. A commit that requires an abort (<see cref="KafkaTxnRequiresAbortException"/>) leaves the
/// transaction open for the abort. A producer that failed otherwise (a fatal error, e.g. fenced, a
/// commit out of attempts, an abort that failed) is disposed, and
/// <see cref="TransactionOutcomeUnknownException"/> is thrown; the next transaction creates and
/// initializes a new one.
/// </para>
/// </remarks>
public sealed class KafkaProducer : IKafkaProducer, IDisposable
{
	/// <summary>
	/// How long a transaction may stay open before the broker aborts it: Kafka's default
	/// <c>transaction.max.timeout.ms</c>, the longest the broker allows.
	/// </summary>
	public static readonly TimeSpan TransactionTimeout = TimeSpan.FromMinutes(15);

	/// <summary>The most calls of <c>CommitTransaction</c> for one transaction that fails with retriable errors.</summary>
	public const int MaxCommitAttempts = 5;

	private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

	private readonly KafkaOptions _options;
	private readonly KeycloakOptions _client;
	private readonly ILogger<KafkaProducer> _logger;
	private readonly Func<ProducerConfig, IProducer<string, byte[]?>>? _build;

	/// <summary>The connection state of the producers, kept while they are created anew.</summary>
	private readonly KafkaConnectionLog _connection;

	private IProducer<string, byte[]?>? _producer;
	private bool _inTransaction;

	/// <summary>Initializes a new instance of the <see cref="KafkaProducer"/> class.</summary>
	/// <param name="options">The Kafka options.</param>
	/// <param name="client">The service's Keycloak client, its login to the broker.</param>
	/// <param name="logger">The logger.</param>
	public KafkaProducer(IOptions<KafkaOptions> options, IOptions<KeycloakOptions> client, ILogger<KafkaProducer> logger)
		: this(options, client, logger, null)
	{
	}

	/// <summary>Initializes a new instance of the <see cref="KafkaProducer"/> class with the client it builds.</summary>
	/// <param name="options">The Kafka options.</param>
	/// <param name="client">The service's Keycloak client, its login to the broker.</param>
	/// <param name="logger">The logger.</param>
	/// <param name="build">Builds the Kafka client from its configuration; null for a Kafka producer.</param>
	internal KafkaProducer(IOptions<KafkaOptions> options, IOptions<KeycloakOptions> client, ILogger<KafkaProducer> logger, Func<ProducerConfig, IProducer<string, byte[]?>>? build)
	{
		_options = options.Value;
		_client = client.Value;
		_logger = logger;
		_build = build;
		_connection = new KafkaConnectionLog(logger, KafkaOptions.TransactionalId(_client));
	}

	/// <inheritdoc />
	public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.Run(Initialize, cancellationToken);

	/// <inheritdoc />
	public Task BeginTransactionAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
	{
		if (_inTransaction)
			throw new InvalidOperationException("A transaction is already open.");
		Initialize();
		try
		{
			_producer!.BeginTransaction();
			_inTransaction = true;
		}
		catch (KafkaException)
		{
			Replace();
			throw;
		}
	}, cancellationToken);

	/// <inheritdoc />
	public async Task<DeliveredPosition> ProduceAsync(
		string topic, string key, byte[]? value, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken = default)
	{
		if (!_inTransaction || _producer is null)
			throw new InvalidOperationException("No transaction is open.");

		var message = new Message<string, byte[]?> { Key = key, Value = value, Headers = [] };
		foreach (var (name, text) in headers)
			message.Headers.Add(name, Encoding.UTF8.GetBytes(text));

		var delivered = await _producer.ProduceAsync(topic, message, cancellationToken);
		_connection.Reachable();
		// Debug level: one message per classification, thousands for IFC.
		_logger.LogDebug("Produced message to {Topic} partition {Partition} offset {Offset}",
			delivered.Topic, delivered.Partition, delivered.Offset);
		return new DeliveredPosition(delivered.Partition.Value, delivered.Offset.Value);
	}

	/// <inheritdoc />
	public Task CommitTransactionAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
	{
		if (!_inTransaction || _producer is null)
			throw new InvalidOperationException("No transaction is open.");
		for (var attempt = 1; ; attempt++)
		{
			try
			{
				_producer.CommitTransaction(RequestTimeout);
				_inTransaction = false;
				_connection.Reachable();
				return;
			}
			catch (KafkaRetriableException ex) when (attempt < MaxCommitAttempts)
			{
				_logger.LogWarning(ex, "Committing the transaction failed ({Attempt}x); committing again.", attempt);
			}
			catch (KafkaTxnRequiresAbortException)
			{
				throw;
			}
			catch (KafkaException ex)
			{
				Replace();
				throw new TransactionOutcomeUnknownException(
					$"Committing the transaction failed with {ex.Error.Code} (attempt {attempt}{(ex.Error.IsFatal ? ", fatal" : "")}); it may be committed or not.", ex);
			}
		}
	}, cancellationToken);

	/// <inheritdoc />
	public Task AbortTransactionAsync() => Task.Run(() =>
	{
		if (!_inTransaction || _producer is null)
			return;
		_inTransaction = false;
		try
		{
			_producer.AbortTransaction(RequestTimeout);
		}
		catch (KafkaException ex)
		{
			Replace();
			throw new TransactionOutcomeUnknownException($"Aborting the transaction failed with {ex.Error.Code}.", ex);
		}
	});

	private ProducerConfig CreateConfig()
	{
		var config = new ProducerConfig
		{
			BootstrapServers = _options.Address,
			TransactionalId = KafkaOptions.TransactionalId(_client),
			TransactionTimeoutMs = (int)TransactionTimeout.TotalMilliseconds,
			Acks = Acks.All,
			// The topic is created by ITopicAdmin with its settings, never by a send with the broker's defaults.
			AllowAutoCreateTopics = false,
			EnableIdempotence = true,
			MessageMaxBytes = 10485760, // 10 MB
			// Guideline events are large, repetitive JSON; the broker stores the zstd batches as they are.
			CompressionType = CompressionType.Zstd,
			// librdkafka queues up to 1 GB by default. The publisher has at most 16 messages or 8 MB
			// in flight (GuidelinePublisher), and a message is at most 10 MB, so 32 MB always suffice.
			QueueBufferingMaxKbytes = 32 * 1024,
			QueueBufferingMaxMessages = 1000,
		};
		_options.ApplyLogin(config, _client);
		return config;
	}

	/// <summary>Creates and initializes the producer unless there is one; blocks until the broker answers.</summary>
	private void Initialize()
	{
		if (_producer is not null)
			return;
		var config = CreateConfig();
		var producer = _build?.Invoke(config) ?? new ProducerBuilder<string, byte[]?>(config)
			.SetLogHandler(_connection.OnLog)
			.SetErrorHandler(_connection.OnError)
			.Build();
		try
		{
			producer.InitTransactions(RequestTimeout);
			_connection.Reachable();
		}
		catch
		{
			producer.Dispose();
			throw;
		}
		_producer = producer;
	}

	/// <summary>Disposes a producer that failed; the next transaction creates and initializes a new one.</summary>
	private void Replace()
	{
		_inTransaction = false;
		_producer?.Dispose();
		_producer = null;
	}

	/// <summary>Disposes the producer; a transaction still open is aborted by the next producer with the same id.</summary>
	public void Dispose() => Replace();
}
