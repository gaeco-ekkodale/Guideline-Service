// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Security.Claims;
using Gaeco.Guideline.Api.Authorization;
using Gaeco.Guideline.Api.Extensions.ServiceExtensions;
using Gaeco.Guideline.Api.Options;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Extensions;

/// <summary>
/// The service accepts only tokens of the realm that name its own client in <c>aud</c>: the plugin tokens the
/// PluginHost exchanges carry it, a token issued for another client does not. An admin is who the
/// validated token gives the admin role of the admin client.
/// </summary>
public class KeycloakAuthenticationTests
{
	private const string Issuer = "http://keycloak.test/realms/gaeco";
	private const string Client = "core-guideline";
	private static readonly SymmetricSecurityKey Key = new(new byte[32]);

	private static JwtBearerOptions Scheme(Dictionary<string, string?>? settings = null)
	{
		var services = new ServiceCollection();
		services.AddLogging();
		services.AddSingleton(Microsoft.Extensions.Options.Options.Create(Keycloak(settings)));
		services.AddKeycloakAuthentication();
		return services.BuildServiceProvider()
			.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);
	}

	private static KeycloakOptions Keycloak(Dictionary<string, string?>? settings = null)
	{
		var configuration = new ConfigurationBuilder()
			.AddInMemoryCollection(new Dictionary<string, string?>
			{
				["KEYCLOAK_CLIENT_ID"] = Client,
				["KEYCLOAK_CLIENT_SECRET"] = "secret",
				["Keycloak:ServerUrl"] = "http://keycloak.test",
				["Keycloak:Realm"] = "gaeco",
				// The client whose roles make an admin, not the audience.
				["Keycloak:AdminClientId"] = "core-platform-config",
				["Keycloak:AdminRole"] = "admin",
			}.Concat(settings ?? []))
			.Build();
		var keycloak = configuration.GetSection("Keycloak").Get<KeycloakOptions>()!;
		keycloak.FallBackToVariables(configuration);
		return keycloak;
	}

	private static string Token(params string[] audiences) => Token([], audiences);

	private static string Token(Dictionary<string, object> extraClaims, params string[] audiences)
	{
		var claims = new Dictionary<string, object>(extraClaims) { ["azp"] = "core-plugin-host-server" };
		if (audiences.Length > 0)
			claims["aud"] = audiences;
		return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
		{
			Issuer = Issuer,
			Expires = DateTime.UtcNow.AddMinutes(5),
			Claims = claims,
			SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
		});
	}

	/// <summary>Validates as the scheme does, with the test key in place of the realm's keys.</summary>
	private static async Task<bool> IsValidAsync(string token, JwtBearerOptions? scheme = null)
	{
		var parameters = (scheme ?? Scheme()).TokenValidationParameters.Clone();
		parameters.IssuerSigningKey = Key;
		return (await new JsonWebTokenHandler().ValidateTokenAsync(token, parameters)).IsValid;
	}

	[Fact]
	public void TheSchemeChecksIssuerAudienceAndLifetime()
	{
		var parameters = Scheme().TokenValidationParameters;

		Assert.True(parameters.ValidateIssuer && parameters.ValidateAudience && parameters.ValidateLifetime);
		Assert.Equal(Issuer, parameters.ValidIssuer);
		Assert.Equal(Client, parameters.ValidAudience);
	}

	[Fact]
	public async Task ATokenForTheOwnClient_IsAccepted() => Assert.True(await IsValidAsync(Token(Client)));

	/// <summary>A plugin token names the plugin's client, account and every app server.</summary>
	[Fact]
	public async Task APluginTokenWithTheOwnClientAmongItsAudiences_IsAccepted() =>
		Assert.True(await IsValidAsync(Token("core-platform-config", "account", "core-instance", Client)));

	/// <summary>The client whose roles make an admin is no audience of this service.</summary>
	[Fact]
	public async Task ATokenForAnotherClient_IsRejected() =>
		Assert.False(await IsValidAsync(Token("core-platform-config", "account")));

	[Fact]
	public async Task ATokenWithoutAudience_IsRejected() => Assert.False(await IsValidAsync(Token()));

	/// <summary>
	/// Validates a token for the service as the scheme does and decides the admin policy on the
	/// principal it gives.
	/// </summary>
	private static async Task<bool> IsAdminAsync(Dictionary<string, object> claims)
	{
		var scheme = Scheme();
		var parameters = scheme.TokenValidationParameters.Clone();
		parameters.IssuerSigningKey = Key;
		var result = await scheme.TokenHandlers.Single().ValidateTokenAsync(Token(claims, Client), parameters);
		Assert.True(result.IsValid);

		var context = new AuthorizationHandlerContext([new AdminRequirement()], new ClaimsPrincipal(result.ClaimsIdentity), null);
		await new AdminAuthorizationHandler(Microsoft.Extensions.Options.Options.Create(Keycloak())).HandleAsync(context);
		return context.HasSucceeded;
	}

	private static Dictionary<string, object> Roles(string client, params string[] roles) =>
		new() { [client] = new Dictionary<string, object> { ["roles"] = roles } };

	/// <summary>The role <c>admin</c> of <c>Keycloak:AdminClientId</c> in <c>resource_access</c> makes an admin.</summary>
	[Fact]
	public async Task TheAdminRoleOfTheAdminClient_MakesAnAdmin() =>
		Assert.True(await IsAdminAsync(new() { ["resource_access"] = Roles("core-platform-config", "user", "admin") }));

	/// <summary>A realm role of the same name counts for nothing.</summary>
	[Fact]
	public async Task ARealmRoleAdmin_MakesNoAdmin() =>
		Assert.False(await IsAdminAsync(new()
		{
			["realm_access"] = new Dictionary<string, object> { ["roles"] = new[] { "admin" } },
			["resource_access"] = Roles("core-platform-config", "user"),
		}));

	/// <summary>The role <c>admin</c> of another client counts for nothing.</summary>
	[Fact]
	public async Task TheAdminRoleOfAnotherClient_MakesNoAdmin() =>
		Assert.False(await IsAdminAsync(new() { ["resource_access"] = Roles(Client, "admin") }));

	/// <summary><c>Keycloak:ClientId</c> replaces the AppOrchestrator's client as audience.</summary>
	[Fact]
	public async Task TheConfiguredClient_IsTheAudience()
	{
		var scheme = Scheme(new() { ["Keycloak:ClientId"] = "app-other" });

		Assert.True(await IsValidAsync(Token("app-other"), scheme));
		Assert.False(await IsValidAsync(Token(Client), scheme));
	}
}
