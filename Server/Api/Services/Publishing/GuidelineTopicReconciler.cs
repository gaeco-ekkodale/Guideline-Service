// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Text.Json;
using Gaeco.Guideline.Contracts;
using Gaeco.Guideline.Api.Messaging;
using Gaeco.Guideline.Api.Models;
using Gaeco.Guideline.Api.Repositories.Interfaces;

namespace Gaeco.Guideline.Api.Services.Publishing;

/// <summary>
/// Reads the Gaeco.Guideline.Contracts topic and makes the publication state what it holds: per key the hash
/// of its last value, nothing for a key whose last message is a tombstone.
/// </summary>
/// <remarks>
/// <para>
/// The state read back has no published file version and marks a republish as due, so the cycle
/// publishes every stored guideline again, all of them in one transaction
/// (<see cref="GuidelinePublisher.RepublishAsync"/>): it builds the messages from the file and sends
/// an upsert for every key the topic lacks or has with another hash, and a tombstone for every
/// classification the file no longer has. Every guideline on the topic that is no longer stored gets
/// tombstones for its header and its classifications.
/// </para>
/// <para>
/// Only keys and hashes are kept while reading, one message at a time: a classification body is read
/// for its identifiers only, and every property identifier is kept once.
/// </para>
/// </remarks>
public class GuidelineTopicReconciler
{
	private readonly IGuidelinePublicationRepository _publications;
	private readonly ITopicReader _reader;
	private readonly GuidelinePublicationProgress _progress;
	private readonly ILogger<GuidelineTopicReconciler> _logger;

	/// <summary>Initializes a new instance of the <see cref="GuidelineTopicReconciler"/> class.</summary>
	/// <param name="publications">The repository for the publication state.</param>
	/// <param name="reader">Reads the topic back.</param>
	/// <param name="progress">Counts the messages read back, for the progress hub.</param>
	/// <param name="logger">The logger.</param>
	public GuidelineTopicReconciler(
		IGuidelinePublicationRepository publications, ITopicReader reader, GuidelinePublicationProgress progress, ILogger<GuidelineTopicReconciler> logger)
	{
		_publications = publications;
		_reader = reader;
		_progress = progress;
		_logger = logger;
	}

	/// <summary>
	/// Reads the committed messages of the topic and replaces the publication state and the topic
	/// position with what it holds, in one database transaction.
	/// </summary>
	/// <param name="topic">The topic as the broker has it now.</param>
	/// <param name="reason">Why, for the log.</param>
	/// <param name="expected">True when nothing was recorded yet, which is no warning.</param>
	/// <param name="ct">A cancellation token to cancel the operation.</param>
	public async Task ReconcileAsync(TopicState topic, string reason, bool expected, CancellationToken ct = default)
	{
		if (expected)
			_logger.LogInformation("Reading {Topic} back: {Reason}.", GuidelineTopics.Guidelines, reason);
		else
			_logger.LogWarning("Reading {Topic} back, as {Reason}.", GuidelineTopics.Guidelines, reason);

		var fold = new GuidelineTopicFold(_logger);
		long end;
		_progress.ReadingBack(topic.HighWatermark);
		try
		{
			end = await _reader.ReadAsync(GuidelineTopics.Guidelines, message =>
			{
				fold.Add(message);
				_progress.Read(message.Offset);
			}, ct);
		}
		finally
		{
			_progress.ReadBackEnded();
		}
		var (guidelines, classifications) = fold.ToState();
		await _publications.ReadBackAsync(guidelines, classifications, GuidelineTopics.Guidelines, topic.TopicId, end, ct);

		_logger.LogInformation("{Topic} has {Guidelines} guidelines with {Classifications} classifications up to offset {End}; publishing every guideline again in one transaction.",
			GuidelineTopics.Guidelines, guidelines.Count, classifications.Count, end);
	}
}

/// <summary>The state of the guideline topic: per key the hash of its last value, folded from its messages in order.</summary>
internal sealed class GuidelineTopicFold(ILogger logger)
{
	private readonly Dictionary<Guid, Guideline> _guidelines = [];

	// The property identifiers of all classifications, each string once.
	private readonly HashSet<string> _propertyIdentifiers = new(StringComparer.Ordinal);

	/// <summary>Applies one message to its key: the hash of its value, or the key removed for a tombstone.</summary>
	public void Add(TopicMessage message)
	{
		if (ParseKey(message.Key) is not { } key)
		{
			logger.LogWarning("Skipping the message at offset {Offset} of {Topic}: its key '{Key}' is no key of the guideline contract.",
				message.Offset, GuidelineTopics.Guidelines, message.Key);
			return;
		}
		var guidelineId = key.GuidelineId;

		if (message.Value is not { } value)
		{
			if (!_guidelines.TryGetValue(guidelineId, out var deleted))
				return;
			if (key.ClassificationIdentifier is { } identifier)
				deleted.Classifications.Remove(identifier);
			else
				deleted.Header = null;
			if (deleted.Header is null && deleted.Classifications.Count == 0)
				_guidelines.Remove(guidelineId);
			return;
		}

		// A value that cannot be read still holds its key: its hash matches nothing, so the key is
		// upserted again, or tombstoned if the guideline is gone.
		var hash = GuidelineEventMapper.Hash(value.Span);
		if (key.ClassificationIdentifier is { } classification)
			Of(guidelineId).Classifications[classification] = (hash, PropertyIdentifiers(value.Span));
		else
			Of(guidelineId).Header = (hash, Version(value.Span));
	}

	/// <summary>The publication state the topic gives.</summary>
	public (List<GuidelinePublication> Guidelines, List<ClassificationPublication> Classifications) ToState()
	{
		var guidelines = new List<GuidelinePublication>();
		var classifications = new List<ClassificationPublication>();
		foreach (var (guidelineId, state) in _guidelines)
		{
			var publication = new GuidelinePublication(guidelineId);
			if (state.Header is { } header)
				publication.HeaderPublished(header.Hash, header.Version);
			guidelines.Add(publication);
			classifications.AddRange(state.Classifications.Select(c => new ClassificationPublication(guidelineId, c.Key, c.Value.Hash, c.Value.Properties)));
		}
		return (guidelines, classifications);
	}

	/// <summary>The identifiers of the classification properties, distinct and sorted; null if the body cannot be read.</summary>
	private List<string>? PropertyIdentifiers(ReadOnlySpan<byte> value)
	{
		try
		{
			// The identifiers only; the body of a classification is up to 1 MB.
			return GuidelineEventJson.Deserialize<ClassificationKey>(value)?.Classification?.Properties?
				.Select(p => p.Identifier).OfType<string>().Where(p => p.Length > 0)
				.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(Shared).ToList() ?? [];
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static long Version(ReadOnlySpan<byte> value)
	{
		try
		{
			return GuidelineEventJson.Deserialize<HeaderVersion>(value)?.Version ?? 0;
		}
		catch (JsonException)
		{
			return 0;
		}
	}

	/// <summary>The key, or null if it is no key of the guideline contract.</summary>
	private static TopicKey? ParseKey(string? key) =>
		GuidelineEventKeys.TryParseClassification(key, out var guidelineId, out var identifier) ? new TopicKey(guidelineId, identifier)
		: GuidelineEventKeys.TryParseGuideline(key, out guidelineId) ? new TopicKey(guidelineId, null)
		: null;

	/// <summary>A key of the topic: a guideline header, or a classification with its identifier.</summary>
	private readonly record struct TopicKey(Guid GuidelineId, string? ClassificationIdentifier);

	private Guideline Of(Guid guidelineId)
	{
		if (!_guidelines.TryGetValue(guidelineId, out var guideline))
			_guidelines.Add(guidelineId, guideline = new Guideline());
		return guideline;
	}

	private string Shared(string identifier)
	{
		if (_propertyIdentifiers.TryGetValue(identifier, out var shared))
			return shared;
		_propertyIdentifiers.Add(identifier);
		return identifier;
	}

	private sealed class Guideline
	{
		public (string Hash, long Version)? Header { get; set; }

		public Dictionary<string, (string Hash, List<string>? Properties)> Classifications { get; } = new(StringComparer.Ordinal);
	}

	/// <summary>What the fold reads of a <see cref="GuidelineUpserted"/>.</summary>
	internal sealed class HeaderVersion
	{
		public long Version { get; set; }
	}

	/// <summary>What the fold reads of a <see cref="ClassificationUpserted"/>.</summary>
	internal sealed class ClassificationKey
	{
		public ClassificationIdentifiers? Classification { get; set; }
	}

	/// <summary>The identifiers of the classification properties, nothing else.</summary>
	internal sealed class ClassificationIdentifiers
	{
		public List<IdentifierOnly>? Properties { get; set; }
	}

	/// <summary>The identifier of an element, nothing else.</summary>
	internal sealed class IdentifierOnly
	{
		public string? Identifier { get; set; }
	}
}
