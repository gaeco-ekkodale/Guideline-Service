// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Reflection;
using Gaeco.Guideline.Api.Telemetry;
using FastEndpoints;
using FastEndpoints.Swagger;
using GuidelineModelIO;
using Gaeco.Guideline.Api.Authorization;
using Gaeco.Guideline.Api.Extensions.ServiceExtensions;
using Gaeco.Guideline.Api.Hubs;
using Gaeco.Guideline.Api.Infrastructure;
using Gaeco.Guideline.Api.Messaging;
using Gaeco.Guideline.Api.Middleware;
using Gaeco.Guideline.Api.Options;
using Gaeco.Guideline.Api.Repositories;
using Gaeco.Guideline.Api.Repositories.Interfaces;
using Gaeco.Guideline.Api.Services;
using Gaeco.Guideline.Api.Services.Publishing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSwag;
using Amazon.Runtime;
using Amazon.S3;
using Throw;

var builder = WebApplication.CreateBuilder(args);

ConfigurationManager configuration = builder.Configuration;

TelemetryOptions? telOpts = configuration.GetSection("OpenTelemetry").Get<TelemetryOptions>();
telOpts.ThrowIfNull("OpenTelemetry configuration is missing");
builder.AddMonitoring(telOpts, Assembly.GetExecutingAssembly());

builder.Services.AddFastEndpoints()
	.SwaggerDocument(o =>
	{
		// Every operation is tagged explicitly ("Guideline", the former controller name), as before.
		o.AutoTagPathSegmentIndex = 0;
		// Schema names as before (GuidelineDto, ProblemDetails); no schemas for route-only requests.
		o.ShortSchemaNames = true;
		o.RemoveEmptyRequestSchema = true;
		o.DocumentSettings = s =>
		{
			s.DocumentName = "v1";
			s.Version = "v1";
			s.Title = "Guideline API";
			s.Description = "An ASP.NET Core Web API for managing guideline";
		};
	});

// RFC 9110 problem details bodies (incl. traceId) for 404/400 responses, as the former [ApiController] produced them.
builder.Services.AddProblemDetails();

// The service's own client: the audience of its API and its login to Kafka.
builder.Services.AddOptions<KeycloakOptions>()
	.Bind(builder.Configuration.GetSection("Keycloak"))
	.PostConfigure(options => options.FallBackToVariables(configuration))
	.ValidateDataAnnotations()
	// The broker accepts only logged-in apps: a missing client fails the start, not the first send.
	.ValidateOnStart();

// Guideline (de)serialization is handled by GuidelineReaderWriter directly; API responses only carry
// the flat GuidelineDto, which System.Text.Json (web defaults: camelCase) writes as Newtonsoft did.
builder.Services.AddRouting(options => options.LowercaseUrls = true);

//MapperConfiguration mapperConfiguration = new MapperConfiguration((cfg) =>
//{
//	cfg.AddProfile<MapperProfile>(); //Adding the Mappings from the MapperProfile
//});

//builder.Services.AddSingleton(new Mapper(mapperConfiguration));

GuidelineReaderWriter guidelineReaderWriter = new();
builder.Services.AddSingleton(guidelineReaderWriter);

//builder.Services.AddSingleton(new GuidelineManager(guidelineReaderWriter));

//builder.Services.AddSingleton<ClassificationService>();

builder.Services.AddOptions<S3Options>()
	.Bind(configuration.GetSection(S3Options.SectionName))
	.ValidateDataAnnotations()
	.ValidateOnStart();
builder.Services.AddOptions<KafkaOptions>()
	.Bind(configuration.GetSection(KafkaOptions.SectionName))
	.ValidateDataAnnotations()
	.ValidateOnStart();
builder.Services.AddOptions<PostgresOptions>()
    .Bind(configuration.GetSection(PostgresOptions.Postgres))
    .ValidateDataAnnotations();

builder.Services.AddPostgres();

builder.Services.AddSingleton<IAmazonS3>(sp =>
{
	var o = sp.GetRequiredService<IOptions<S3Options>>().Value;
	return new AmazonS3Client(
		new BasicAWSCredentials(o.AccessKey, o.SecretKey),
		new AmazonS3Config
		{
			ServiceURL = o.Address,
			ForcePathStyle = true,
			AuthenticationRegion = "us-east-1",
			// AWS SDK v4 sends CRC checksums by default; S3-compatible servers need this off.
			RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
			ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
		});
});

builder.Services.AddScoped<IGuidelineStorageRepository, GuidelineStorageRepository>();
builder.Services.AddScoped<IGuidelineMetadataRepository, GuidelineMetadataRepository>();
builder.Services.AddSingleton<IKafkaProducer, KafkaProducer>();
builder.Services.AddScoped<GuidelineAppService>();

// Gaeco.Guideline.Contracts events: one classification per event, published one guideline at a time.
builder.Services.AddSingleton<GuidelineFileReader>();
builder.Services.AddSingleton<GuidelineParseGate>();
builder.Services.AddSingleton<GuidelinePublicationSignal>();
builder.Services.AddScoped<IGuidelinePublicationRepository, GuidelinePublicationRepository>();
builder.Services.AddScoped<GuidelinePublisher>();
builder.Services.AddSingleton<ITopicAdmin, KafkaTopicAdmin>();
builder.Services.AddSingleton<ITopicReader, KafkaTopicReader>();
builder.Services.AddScoped<GuidelineTopicReconciler>();
builder.Services.AddHostedService<GuidelinePublicationHostedService>();

#region Publication progress

// Tells the clients how far the publication is, so that they can show that an upload is still
// going out.
builder.Services.AddSignalR();
builder.Services.AddSingleton<GuidelinePublicationProgress>();
builder.Services.AddHostedService<ProgressBroadcastWorker>();

#endregion Publication progress

// Guidelines of up to 1 GB per file; the form around it needs a little more.
builder.WebHost.ConfigureKestrel(options =>
{
	options.Limits.MaxRequestBodySize = 1073741824 + 1048576; // 1GB + 1MB
});

builder.Services.Configure<FormOptions>(options =>
{
	options.MultipartBodyLengthLimit = 1073741824; // 1GB
});

if (builder.Environment.IsDevelopment())
{
	builder.Services.AddCors(options =>
	{
		options.AddPolicy("AllowAllOrigins",
			builder => builder
				.AllowAnyOrigin()  // Allowing any origin
				.AllowAnyMethod()  // Allowing any HTTP method
				.AllowAnyHeader()); // Allowing any header
	});
}
else
{
	var allowedCorsOrigin = builder.Configuration["AllowedCorsOrigins:ServerUrl"];

	builder.Services.AddCors(options =>
	{
		options.AddPolicy("AllowSpecificOrigin",
		builder => builder
			.WithOrigins(allowedCorsOrigin)
			.AllowAnyHeader()
			.AllowAnyMethod());
	});
}

#region Authentication
builder.Services.AddKeycloakAuthentication();
// Was registered implicitly by AddControllers; endpoints require an authenticated user by default.
builder.Services.AddAuthorization();
// Changing the data model needs the admin role of the PlatformConfig client (AdminPolicy).
builder.Services.AddSingleton<IAuthorizationHandler, AdminAuthorizationHandler>();
builder.Services.AddAuthorizationBuilder()
	.AddPolicy(AdminPolicy.Name, policy => policy
		.RequireAuthenticatedUser()
		.AddRequirements(new AdminRequirement()));

#endregion

var app = builder.Build();

var keycloak = app.Services.GetRequiredService<IOptions<KeycloakOptions>>().Value;
app.Logger.LogInformation("Keycloak client {ClientId}; admins: role {AdminRole} of {AdminClientId}.",
	keycloak.ClientId, keycloak.AdminRole, keycloak.AdminClientId);

using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILogger<Program>>();

    try
    {
        var context = services.GetRequiredService<GuidelineDbContext>();
        // A database without migrations (the in-memory one of the tests) is used as it is.
        if (context.Database.IsRelational())
            await context.Database.MigrateAsync();
        logger.LogInformation("Database Creation ensured.");
    }
    catch (Exception e)
    {
        // Not started on an old schema.
        logger.LogCritical(e, "Migrating the database failed; the service does not start.");
        throw;
    }
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
	app.UseCors("AllowSpecificOrigin");
	// The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
	app.UseHsts();
}
else
{
	app.UseCors("AllowAllOrigins");
}

// Respect reverse proxy headers (Traefik) for scheme/host
var fwdOptions = new ForwardedHeadersOptions
{
	ForwardedHeaders = ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedProto
};
fwdOptions.KnownIPNetworks.Clear();
fwdOptions.KnownProxies.Clear();
app.UseForwardedHeaders(fwdOptions);

app.UseHttpsRedirection();

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

app.UseFastEndpoints();

// Swagger UI at /swagger, document at /swagger/v1/swagger.json (as before with Swashbuckle).
app.UseSwaggerGen(c =>
{
	// PlatformConfig generates its API client from this document (openapi-typescript-codegen).
	c.Path = "/swagger/{documentName}/swagger.json";
	c.PostProcess = (document, httpReq) =>
	{
		var scheme = httpReq.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? httpReq.Scheme;
		var host = httpReq.Headers["X-Forwarded-Host"].FirstOrDefault() ?? httpReq.Host.Value;
		var basePath = httpReq.Headers["X-Forwarded-Prefix"].FirstOrDefault() ?? httpReq.PathBase.Value ?? string.Empty;

		document.Servers.Clear();
		document.Servers.Add(new OpenApiServer { Url = $"{scheme}://{host}{basePath}" });
	};
});
app.MapHealthChecks("/health");

// Unauthenticated by design, see ProgressHub.
app.MapHub<ProgressHub>("/hubs/progress");

app.UseMiddleware<ExceptionHandlingMiddleware>();

await app.RunAsync();

/// <summary>
/// The application entry point; public so the endpoint tests can host it (FastEndpoints.Testing).
/// </summary>
public partial class Program;
