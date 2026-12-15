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
using Gaeco.Guideline.Api.Options;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Options;

public class KafkaOptionsTests
{
	private static KafkaOptions Kafka() => new() { Address = "broker:29092", TokenEndpoint = "http://keycloak/token" };

	private static KeycloakOptions Client() => new() { ClientId = "core-guideline", ClientSecret = "secret" };

	private static bool IsValid(KafkaOptions options) =>
		Validator.TryValidateObject(options, new ValidationContext(options), [], validateAllProperties: true);

	/// <summary>Address and token endpoint come from configuration (environment <c>Kafka__…</c>).</summary>
	[Fact]
	public void Binding_TakesTheAddressAndTheTokenEndpoint()
	{
		var configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?>
			{
				["Kafka:Address"] = "broker:29092",
				["Kafka:TokenEndpoint"] = "http://keycloak/token",
			})
			.Build();

		var options = configuration.GetSection(KafkaOptions.SectionName).Get<KafkaOptions>()!;

		Assert.Equal(("broker:29092", "http://keycloak/token"), (options.Address, options.TokenEndpoint));
	}

	/// <summary>Address and token endpoint are required: the broker accepts only logged-in apps.</summary>
	[Fact]
	public void Validation_RequiresTheAddressAndTheTokenEndpoint()
	{
		Assert.True(IsValid(Kafka()));

		var withoutAddress = Kafka();
		withoutAddress.Address = "";
		Assert.False(IsValid(withoutAddress));

		var withoutTokenEndpoint = Kafka();
		withoutTokenEndpoint.TokenEndpoint = null;
		Assert.False(IsValid(withoutTokenEndpoint));
	}

	/// <summary>
	/// The broker takes the access token of the service's Keycloak client; the scope "kafka" adds the
	/// audience the broker requires.
	/// </summary>
	[Fact]
	public void ApplyLogin_LogsInWithTheKeycloakClient()
	{
		var config = new ProducerConfig();

		Kafka().ApplyLogin(config, Client());

		Assert.Equal(SecurityProtocol.SaslPlaintext, config.SecurityProtocol);
		Assert.Equal(SaslMechanism.OAuthBearer, config.SaslMechanism);
		Assert.Equal(SaslOauthbearerMethod.Oidc, config.SaslOauthbearerMethod);
		Assert.Equal(("core-guideline", "secret", "http://keycloak/token", "kafka"),
			(config.SaslOauthbearerClientId, config.SaslOauthbearerClientSecret, config.SaslOauthbearerTokenEndpointUrl, config.SaslOauthbearerScope));
	}

	/// <summary>Without a client id (a test broker without login) nothing is added.</summary>
	[Fact]
	public void ApplyLogin_WithoutClientId_AddsNothing()
	{
		var config = new ProducerConfig();

		Kafka().ApplyLogin(config, new KeycloakOptions());

		Assert.Null(config.SecurityProtocol);
	}

	/// <summary>The broker lets an app use only the consumer groups that start with its client id and a dot.</summary>
	[Fact]
	public void ConsumerGroup_StartsWithTheClientId()
	{
		Assert.Equal("core-guideline.topic-reader", KafkaOptions.ConsumerGroup(Client(), "topic-reader"));
	}

	/// <summary>The writer and the fixed transactional id follow the Keycloak client.</summary>
	[Fact]
	public void SourceAndTransactionalId_FollowTheClientId()
	{
		var other = new KeycloakOptions { ClientId = "app-other" };

		Assert.Equal(("app-other", "app-other.guidelines"), (KafkaOptions.Source(other), KafkaOptions.TransactionalId(other)));
		Assert.Equal(("core-guideline", "core-guideline.guidelines"),
			(KafkaOptions.Source(new KeycloakOptions()), KafkaOptions.TransactionalId(new KeycloakOptions())));
	}
}
