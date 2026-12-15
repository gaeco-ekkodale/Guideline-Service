// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Gaeco.Guideline.Api.Services.Publishing;
using Microsoft.AspNetCore.SignalR;

namespace Gaeco.Guideline.Api.Hubs;

/// <summary>
/// Tells the clients how far the service is with publishing the guidelines as events, so that they
/// can show that an upload is still going out.
/// </summary>
/// <remarks>
/// Anonymous for now: it sends only guideline IDs and the counters of a publication, and like
/// <c>/hubs/progress</c> in every gaeco service it accepts connections without a token. Requiring the
/// user's token (the <c>access_token</c> query string, read in <c>JwtBearerEvents.OnMessageReceived</c>)
/// is planned for all services together.
/// </remarks>
public class ProgressHub(GuidelinePublicationProgress progress) : Hub
{
	/// <summary>Client method invoked with the <see cref="DTOs.PublicationProgressDto"/> of every stream.</summary>
	public const string ProgressChangedEvent = "ProgressChanged";

	/// <summary>Sends the current state to a new client, which otherwise waits for the next change.</summary>
	public override async Task OnConnectedAsync()
	{
		await Clients.Caller.SendAsync(ProgressChangedEvent, progress.Snapshot());
		await base.OnConnectedAsync();
	}
}
