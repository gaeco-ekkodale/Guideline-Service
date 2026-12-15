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
using Confluent.Kafka;

namespace Gaeco.Guideline.Api.Options;

/// <summary>
/// Options for connecting to Kafka: the broker address (<c>Kafka__Address</c>, from
/// <c>KAFKA_ADDRESS</c>) and the token endpoint; the login is the service's Keycloak client
/// (<see cref="KeycloakOptions"/>). The topic is the service's contract and fixed in code
/// (<see cref="Gaeco.Guideline.Contracts.GuidelineTopics"/>), so are the consumer groups.
/// </summary>
public class KafkaOptions
{
	/// <summary>The name of the configuration section for Kafka settings.</summary>
	public const string SectionName = "Kafka";

	/// <summary>The client id without a login, e.g. against a test broker.</summary>
	public const string DefaultClientId = "core-guideline";

	/// <summary>Gets or sets the Kafka bootstrap server address.</summary>
	[Required(ErrorMessage = "The {0} field is required.")]
	public string Address { get; set; } = string.Empty;

	/// <summary>The Keycloak token endpoint: <c>&lt;keycloak&gt;/realms/&lt;realm&gt;/protocol/openid-connect/token</c>.</summary>
	[Required(ErrorMessage = "The {0} field is required: the broker accepts only logged-in apps.")]
	public string? TokenEndpoint { get; set; }

	/// <summary>The writer in the <c>ce_source</c> header: the Keycloak client id.</summary>
	public static string Source(KeycloakOptions client) =>
		string.IsNullOrEmpty(client.ClientId) ? DefaultClientId : client.ClientId;

	/// <summary>The fixed <c>transactional.id</c> of the guideline topic's writer: <c>core-guideline.guidelines</c>.</summary>
	public static string TransactionalId(KeycloakOptions client) => $"{Source(client)}.guidelines";

	/// <summary>
	/// A consumer group of the service: the Keycloak client id, a dot and the name. The broker lets the
	/// service use only the consumer groups starting with its client id.
	/// </summary>
	public static string ConsumerGroup(KeycloakOptions client, string name) => $"{client.ClientId}.{name}";

	/// <summary>
	/// Adds the login to the broker: an access token of the service's Keycloak client with the scope
	/// "kafka". Without a client id nothing is added (e.g. a test broker without login).
	/// </summary>
	public void ApplyLogin(ClientConfig config, KeycloakOptions client)
	{
		if (string.IsNullOrEmpty(client.ClientId))
			return;

		config.SecurityProtocol = SecurityProtocol.SaslPlaintext;
		config.SaslMechanism = SaslMechanism.OAuthBearer;
		config.SaslOauthbearerMethod = SaslOauthbearerMethod.Oidc;
		config.SaslOauthbearerTokenEndpointUrl = TokenEndpoint;
		config.SaslOauthbearerClientId = client.ClientId;
		config.SaslOauthbearerClientSecret = client.ClientSecret;
		config.SaslOauthbearerScope = "kafka";
	}
}
