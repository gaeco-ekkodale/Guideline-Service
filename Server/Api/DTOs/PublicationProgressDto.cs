// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

namespace Gaeco.Guideline.Api.DTOs;

/// <summary>
/// How far the service is with publishing one stream of events, as sent over the progress hub.
/// The same message as the consumers of the platform send, so that clients handle both alike.
/// </summary>
/// <param name="Source">The stream: <c>guidelines</c>.</param>
/// <param name="Pending">
/// Events not sent yet; 0 when everything is published. While <paramref name="Rereading"/>, the
/// messages of the topic not read back yet.
/// </param>
/// <param name="Applied">
/// Events sent and acknowledged since everything was last published, the size of the last batch
/// once it is. While <paramref name="Rereading"/>, the messages read back so far.
/// </param>
/// <param name="SubjectId">The guideline being published or published last, or <c>null</c>.</param>
/// <param name="Retrying">True while a guideline keeps failing and is retried.</param>
/// <param name="Rereading">
/// True while the service reads its topic back, because the topic disagrees with what the service
/// recorded of it or nothing is recorded yet.
/// </param>
/// <param name="BatchOpen">
/// True while the events of a publication go out as one Kafka transaction: readers see none of it
/// before it is committed, and a failed one is aborted and sent again as a whole.
/// </param>
/// <param name="BatchEvents">The events of the open batch acknowledged so far; 0 while none is open.</param>
public sealed record PublicationProgressDto(
	string Source, long Pending, long Applied, string? SubjectId, bool Retrying,
	bool Rereading = false, bool BatchOpen = false, long BatchEvents = 0);
