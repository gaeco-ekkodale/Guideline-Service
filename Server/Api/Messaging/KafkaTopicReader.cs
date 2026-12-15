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

/// <summary>A message of a topic as read back.</summary>
/// <param name="Offset">Its offset.</param>
/// <param name="Key">Its key, or null.</param>
/// <param name="Headers">Its headers, as UTF-8 strings; the last value of each.</param>
/// <param name="Value">Its body, or null for a tombstone; valid only until the callback that receives the message returns.</param>
public sealed record TopicMessage(long Offset, string? Key, IReadOnlyDictionary<string, string> Headers, ReadOnlyMemory<byte>? Value);

/// <summary>Reads back what a topic holds.</summary>
public interface ITopicReader
{
	/// <summary>
	/// Passes every committed message of the one partition of <paramref name="topic"/> to
	/// <paramref name="onMessage"/>, in order, from its first offset up to the end of the committed
	/// data (<c>read_committed</c>). Only one message is held at a time, in a buffer that the next
	/// message reuses.
	/// </summary>
	/// <param name="topic">The topic.</param>
	/// <param name="onMessage">Called for every message.</param>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	/// <returns>The offset the read ended at: the end of the committed data.</returns>
	Task<long> ReadAsync(string topic, Action<TopicMessage> onMessage, CancellationToken ct = default);
}

/// <summary>Reads a topic with a consumer of its own.</summary>
/// <remarks>
/// The partition is assigned, not subscribed: the reader joins no group, commits nothing and leaves no
/// trace on the broker. The client still needs a group id, which is never used.
/// </remarks>
public sealed class KafkaTopicReader : ITopicReader
{
	/// <summary>The longest wait for the next message before the read fails.</summary>
	private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

	private readonly KafkaOptions _options;
	private readonly KeycloakOptions _client;

	/// <summary>The connection state of the consumers of all reads.</summary>
	private readonly KafkaConnectionLog _connection;

	/// <summary>Initializes a new instance of the <see cref="KafkaTopicReader"/> class.</summary>
	/// <param name="options">The Kafka options.</param>
	/// <param name="client">The service's Keycloak client, its login to the broker.</param>
	/// <param name="logger">The logger.</param>
	public KafkaTopicReader(IOptions<KafkaOptions> options, IOptions<KeycloakOptions> client, ILogger<KafkaTopicReader> logger)
	{
		_options = options.Value;
		_client = client.Value;
		_connection = new KafkaConnectionLog(logger, $"{KafkaOptions.Source(_client)} topic reader");
	}

	/// <inheritdoc />
	public Task<long> ReadAsync(string topic, Action<TopicMessage> onMessage, CancellationToken ct = default) => Task.Run(() =>
	{
		var config = new ConsumerConfig
		{
			BootstrapServers = _options.Address,
			GroupId = KafkaOptions.ConsumerGroup(_client, "topic-reader"),
			EnableAutoCommit = false,
			EnableAutoOffsetStore = false,
			// A topic that changes while it is read fails the read rather than skipping.
			AutoOffsetReset = AutoOffsetReset.Error,
			IsolationLevel = IsolationLevel.ReadCommitted,
			// The end of the partition, also behind offsets without a message (commit markers).
			EnablePartitionEof = true,
			// Guideline events are up to 1 MB; a small fetch keeps the memory low.
			MaxPartitionFetchBytes = 2 * 1024 * 1024,
			FetchMaxBytes = 4 * 1024 * 1024,
			QueuedMaxMessagesKbytes = 8 * 1024,
		};
		_options.ApplyLogin(config, _client);
		// One buffer for every body, instead of a new array per message (IFC: 1,400 of up to 1 MB).
		using var consumer = new ConsumerBuilder<string?, ReadOnlyMemory<byte>?>(config)
			.SetValueDeserializer(new ReusedBuffer())
			.SetLogHandler(_connection.OnLog)
			.SetErrorHandler(_connection.OnError)
			.Build();
		consumer.Assign(new TopicPartitionOffset(topic, 0, Offset.Beginning));
		try
		{
			var lastProgress = DateTime.UtcNow;
			while (true)
			{
				ct.ThrowIfCancellationRequested();
				var result = consumer.Consume(TimeSpan.FromSeconds(1));
				if (result is not null)
					_connection.Reachable();
				if (result is { IsPartitionEOF: true })
					return result.Offset.Value;
				if (result?.Message is null)
				{
					if (DateTime.UtcNow - lastProgress > StallTimeout)
						throw new InvalidOperationException($"Reading {topic} stalled.");
					continue;
				}
				onMessage(new TopicMessage(
					result.Offset.Value,
					result.Message.Key,
					(result.Message.Headers ?? []).GroupBy(h => h.Key).ToDictionary(g => g.Key, g => Encoding.UTF8.GetString(g.Last().GetValueBytes())),
					result.Message.Value));
				lastProgress = DateTime.UtcNow;
			}
		}
		finally
		{
			consumer.Close();
		}
	}, ct);

	/// <summary>Copies each body into the same buffer, grown to the largest body read.</summary>
	private sealed class ReusedBuffer : IDeserializer<ReadOnlyMemory<byte>?>
	{
		private byte[] _buffer = new byte[64 * 1024];

		public ReadOnlyMemory<byte>? Deserialize(ReadOnlySpan<byte> data, bool isNull, SerializationContext context)
		{
			if (isNull)
				return null;
			if (_buffer.Length < data.Length)
				_buffer = new byte[Math.Max(data.Length, _buffer.Length * 2)];
			data.CopyTo(_buffer);
			return _buffer.AsMemory(0, data.Length);
		}
	}
}
