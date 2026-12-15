// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Gaeco.Guideline.Api.Models;

/// <summary>
/// The service's record of a topic it publishes to: which topic (by id) and where it ends after the
/// service's last committed transaction. One row per topic. A topic that disagrees with it was
/// recreated, lost messages or got messages the service does not know of (e.g. its database was
/// restored); the publication state is then read back from the topic, and every guideline is
/// published again in one transaction.
/// </summary>
[Table("topic_position")]
public class TopicPosition
{
	/// <summary>Gets the name of the topic.</summary>
	[Key]
	[MaxLength(249)]
	[Column("topic")]
	public string Topic { get; private set; } = string.Empty;

	/// <summary>Gets the Kafka topic id, or null if the broker has none.</summary>
	[MaxLength(64)]
	[Column("topic_id")]
	public string? TopicId { get; private set; }

	/// <summary>
	/// Gets the offset the next message gets: after a committed transaction the end of the topic,
	/// within a transaction the offset the next acknowledged message must have.
	/// </summary>
	[Column("next_offset")]
	public long NextOffset { get; private set; }

	/// <summary>
	/// Gets whether the topic was read back and the guidelines are not yet published again: until then
	/// everything that is behind goes out in one transaction (<see cref="Republished"/>).
	/// </summary>
	[Column("republish_due")]
	public bool RepublishDue { get; private set; }

	/// <summary>Initializes a new instance of the <see cref="TopicPosition"/> class.</summary>
	/// <param name="topic">The name of the topic.</param>
	public TopicPosition(string topic)
	{
		Topic = topic;
	}

	/// <summary>Why the topic as the broker has it disagrees with this record, or null if it agrees.</summary>
	/// <param name="topicId">The id of the topic now, or null if the broker has none.</param>
	/// <param name="highWatermark">The offset the next message will get.</param>
	public string? Disagreement(string? topicId, long highWatermark) =>
		topicId != TopicId ? $"the topic was recreated (id {topicId ?? "none"}, recorded {TopicId ?? "none"})"
		: highWatermark < NextOffset ? $"the topic ends at {highWatermark}, before the recorded {NextOffset}: it lost messages"
		: highWatermark > NextOffset ? $"the topic ends at {highWatermark}, after the recorded {NextOffset}: it has messages this record does not know of"
		: null;

	/// <summary>Records the topic as it was read back: its id and its end; a republish is due.</summary>
	/// <param name="topicId">The id of the topic, or null if the broker has none.</param>
	/// <param name="highWatermark">The offset the next message will get.</param>
	public void ReadBack(string? topicId, long highWatermark)
	{
		TopicId = topicId;
		NextOffset = highWatermark;
		RepublishDue = true;
	}

	/// <summary>Records that every guideline was published again after the read back.</summary>
	public void Republished() => RepublishDue = false;

	/// <summary>
	/// Records an acknowledged message; false, with nothing recorded, if its offset is not
	/// <see cref="NextOffset"/>: the topic lost messages or got others meanwhile.
	/// </summary>
	/// <param name="offset">The offset of the message.</param>
	public bool TryAdvance(long offset)
	{
		if (offset != NextOffset)
			return false;
		NextOffset++;
		return true;
	}

	/// <summary>
	/// Records a committed transaction: its commit marker takes the offset after its last message, as
	/// the topic has no other writer.
	/// </summary>
	public void Committed() => NextOffset++;

	/// <remarks>Required by Entity Framework Core for materialization.</remarks>
	private TopicPosition()
	{
	}
}
