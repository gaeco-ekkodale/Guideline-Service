// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FastEndpoints.Testing;
using Gaeco.Guideline.Api.Infrastructure;
using Gaeco.Guideline.Api.Models;
using Guideline.Model.Model;
using GuidelineModelIO;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Endpoints;

/// <summary>
/// Verifies the HTTP contract of the guideline endpoints (routes, verbs, status codes, JSON shape,
/// headers, auth) as the former MVC controller served it.
/// </summary>
public class GuidelineEndpointsTests(GuidelineApiFixture App) : TestBase<GuidelineApiFixture>
{
	private static CancellationToken Ct => TestContext.Current.CancellationToken;

	[Fact]
	public async Task Upload_WithUnknownIdentifier_Returns201WithLocationAndCamelCaseBody()
	{
		var id = Guid.NewGuid();

		using var rsp = await UploadAsync(BuildGuidelineJson(id), "My Guideline.json");

		Assert.Equal(HttpStatusCode.Created, rsp.StatusCode);
		Assert.Equal($"http://localhost/guideline/{id}", rsp.Headers.Location?.ToString());

		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		var root = json.RootElement;
		Assert.Equal(id.ToString(), root.GetProperty("id").GetString());
		Assert.Equal("My Guideline", root.GetProperty("name").GetString());
		Assert.Equal("My Guideline.json", root.GetProperty("fileName").GetString());
		Assert.Equal("application/json", root.GetProperty("contentType").GetString());
		Assert.True(root.GetProperty("size").GetInt64() > 0);
		Assert.False(string.IsNullOrEmpty(root.GetProperty("etag").GetString()));
		Assert.True(root.TryGetProperty("createdAt", out _));
		Assert.True(root.TryGetProperty("updatedAt", out _));
		Assert.Equal(1, root.GetProperty("classificationCount").GetInt32());
		Assert.Equal(1, root.GetProperty("propertyCount").GetInt32());
		Assert.Equal(0, root.GetProperty("propertySetCount").GetInt32());
		Assert.Equal("admin", root.GetProperty("owner").GetString());
		Assert.Equal(JsonValueKind.Null, root.GetProperty("archivedFrom").ValueKind);
		Assert.Equal(JsonValueKind.Null, root.GetProperty("archivedAt").ValueKind);
		Assert.Equal(14, root.EnumerateObject().Count());
	}

	[Fact]
	public async Task Upload_WithKnownIdentifier_Returns200()
	{
		var id = Guid.NewGuid();
		using (var created = await UploadAsync(BuildGuidelineJson(id), "first.json"))
			Assert.Equal(HttpStatusCode.Created, created.StatusCode);

		using var rsp = await UploadAsync(BuildGuidelineJson(id), "second.json");

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.Equal("second", json.RootElement.GetProperty("name").GetString());
	}

	[Fact]
	public async Task Upload_OfAGuidelineOfAnotherOwner_Returns409AndKeepsIt()
	{
		var id = Guid.NewGuid();
		using (var created = await UploadAsync(BuildGuidelineJson(id), "first.json", owner: "pkg-a"))
		{
			Assert.Equal(HttpStatusCode.Created, created.StatusCode);
			using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct));
			Assert.Equal("pkg-a", body.RootElement.GetProperty("owner").GetString());
		}

		foreach (var owner in new[] { "pkg-b", null })
		{
			using var rsp = await UploadAsync(BuildGuidelineJson(id), "second.json", owner);

			Assert.Equal(HttpStatusCode.Conflict, rsp.StatusCode);
			Assert.Equal("application/problem+json", rsp.Content.Headers.ContentType?.MediaType);
			using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
			Assert.Equal("pkg-a", json.RootElement.GetProperty("owner").GetString());
			Assert.Contains("package 'pkg-a'", json.RootElement.GetProperty("detail").GetString());
			Assert.Equal("OwnerConflict", Assert.Single(json.RootElement.GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
		}

		using var get = await App.AuthenticatedClient.GetAsync($"/guideline/{id}", Ct);
		using var stored = JsonDocument.Parse(await get.Content.ReadAsStringAsync(Ct));
		Assert.Equal("first", stored.RootElement.GetProperty("name").GetString());
	}

	[Fact]
	public async Task Archive_HandsTheGuidelineToTheAdminAndItsPackageTakesItBack()
	{
		var id = Guid.NewGuid();
		(await UploadAsync(BuildGuidelineJson(id), "first.json", owner: "pkg-a")).Dispose();

		using (var archived = await App.AuthenticatedClient.PostAsync($"/guideline/{id}/archive", null, Ct))
		{
			Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
			using var json = JsonDocument.Parse(await archived.Content.ReadAsStringAsync(Ct));
			Assert.Equal("admin", json.RootElement.GetProperty("owner").GetString());
			Assert.Equal("pkg-a", json.RootElement.GetProperty("archivedFrom").GetString());
			Assert.NotEqual(JsonValueKind.Null, json.RootElement.GetProperty("archivedAt").ValueKind);
		}

		// Archiving again keeps where it came from.
		using (var again = await App.AuthenticatedClient.PostAsync($"/guideline/{id}/archive", null, Ct))
		{
			using var json = JsonDocument.Parse(await again.Content.ReadAsStringAsync(Ct));
			Assert.Equal("pkg-a", json.RootElement.GetProperty("archivedFrom").GetString());
		}

		using (var other = await UploadAsync(BuildGuidelineJson(id), "other.json", owner: "pkg-b"))
			Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);

		using var back = await UploadAsync(BuildGuidelineJson(id), "second.json", owner: "pkg-a");
		Assert.Equal(HttpStatusCode.OK, back.StatusCode);
		using var taken = JsonDocument.Parse(await back.Content.ReadAsStringAsync(Ct));
		Assert.Equal("pkg-a", taken.RootElement.GetProperty("owner").GetString());
		Assert.Equal(JsonValueKind.Null, taken.RootElement.GetProperty("archivedFrom").ValueKind);
		Assert.Equal(JsonValueKind.Null, taken.RootElement.GetProperty("archivedAt").ValueKind);
	}

	[Fact]
	public async Task Archive_WithNonExistentId_Returns404ProblemDetails()
	{
		using var rsp = await App.AuthenticatedClient.PostAsync($"/guideline/{Guid.NewGuid()}/archive", null, Ct);

		await AssertNotFoundProblemAsync(rsp);
	}

	[Fact]
	public async Task Check_OfAGuidelineOfAnotherOwner_ReportsTheOwnerConflict()
	{
		var id = Guid.NewGuid();
		(await UploadAsync(BuildGuidelineJson(id), "Owned.json", owner: "pkg-a")).Dispose();

		using var own = await PostFileAsync("/guideline/check", BuildGuidelineJson(id), "Owned.json", "pkg-a");
		using (var json = JsonDocument.Parse(await own.Content.ReadAsStringAsync(Ct)))
			Assert.True(json.RootElement.GetProperty("canPublish").GetBoolean());

		using var rsp = await PostFileAsync("/guideline/check", BuildGuidelineJson(id), "Owned.json", "pkg-b");

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var check = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.False(check.RootElement.GetProperty("canPublish").GetBoolean());
		Assert.Equal("OwnerConflict", Assert.Single(check.RootElement.GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
		Assert.Equal("Owned", check.RootElement.GetProperty("updates").GetString());
	}

	[Fact]
	public async Task Upload_WithInvalidFile_Returns400ProblemWithTheIssues()
	{
		using var rsp = await UploadAsync("invalid", "invalid.txt");

		Assert.Equal(HttpStatusCode.BadRequest, rsp.StatusCode);
		Assert.Equal("application/problem+json", rsp.Content.Headers.ContentType?.MediaType);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.Equal("Guideline could not be deserialized.", json.RootElement.GetProperty("detail").GetString());
		var issue = Assert.Single(json.RootElement.GetProperty("issues").EnumerateArray());
		Assert.Equal("Unreadable", issue.GetProperty("code").GetString());
		Assert.Equal("Guideline could not be deserialized.", issue.GetProperty("message").GetString());
	}

	[Fact]
	public async Task Check_WithUnknownIdentifier_TellsWhatWouldBeAddedAndStoresNothing()
	{
		var id = Guid.NewGuid();

		using var rsp = await PostFileAsync("/guideline/check", BuildGuidelineJson(id), "new.guideline");

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		var root = json.RootElement;
		Assert.True(root.GetProperty("canPublish").GetBoolean());
		Assert.Equal(id, root.GetProperty("guidelineId").GetGuid());
		Assert.Equal(JsonValueKind.Null, root.GetProperty("updates").ValueKind);
		Assert.Equal(1, root.GetProperty("classificationCount").GetInt32());
		Assert.Equal(1, root.GetProperty("added").GetProperty("count").GetInt32());
		Assert.Single(root.GetProperty("classificationIdentifiers").EnumerateArray());
		Assert.Empty(root.GetProperty("issues").EnumerateArray());

		using var get = await App.AuthenticatedClient.GetAsync($"/guideline/{id}", Ct);
		Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
		Assert.DoesNotContain(App.StoredObjects.Keys, k => k.StartsWith($"guideline/{id}/", StringComparison.Ordinal));
	}

	[Fact]
	public async Task Check_WithKnownIdentifier_NamesTheGuidelineItUpdates()
	{
		var id = Guid.NewGuid();
		(await UploadAsync(BuildGuidelineJson(id), "Known.json")).Dispose();

		using var rsp = await PostFileAsync("/guideline/check", BuildGuidelineJson(id), "Known.json");

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.Equal("Known", json.RootElement.GetProperty("updates").GetString());
	}

	[Fact]
	public async Task GetClassificationIdentifiers_ReturnsAnArray()
	{
		using var rsp = await App.AuthenticatedClient.GetAsync("/guidelines/classifications", Ct);

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
	}

	[Fact]
	public async Task Check_WithInvalidFile_Returns200WithTheIssues()
	{
		using var rsp = await PostFileAsync("/guideline/check", "invalid", "invalid.txt");

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.False(json.RootElement.GetProperty("canPublish").GetBoolean());
		Assert.Equal("Unreadable", Assert.Single(json.RootElement.GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
	}

	[Fact]
	public async Task Upload_WithoutFile_Returns400ValidationProblem()
	{
		using var form = new MultipartFormDataContent { { new StringContent("x"), "other" } };

		using var rsp = await App.AuthenticatedClient.PostAsync("/guideline", form, Ct);

		Assert.Equal(HttpStatusCode.BadRequest, rsp.StatusCode);
		Assert.Equal("application/problem+json", rsp.Content.Headers.ContentType?.MediaType);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.Equal(400, json.RootElement.GetProperty("status").GetInt32());
		Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("file", out _));
	}

	[Fact]
	public async Task GetGuidelines_ReturnsUploadedGuidelines()
	{
		var first = Guid.NewGuid();
		var second = Guid.NewGuid();
		(await UploadAsync(BuildGuidelineJson(first), "a.json")).Dispose();
		(await UploadAsync(BuildGuidelineJson(second), "b.json")).Dispose();

		using var rsp = await App.AuthenticatedClient.GetAsync("/guidelines", Ct);

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.Equal(JsonValueKind.Array, json.RootElement.ValueKind);
		var ids = json.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ToList();
		Assert.Contains(first, ids);
		Assert.Contains(second, ids);
	}

	[Fact]
	public async Task GetGuideline_WithExistingId_ReturnsGuideline()
	{
		var id = Guid.NewGuid();
		(await UploadAsync(BuildGuidelineJson(id), "name.json")).Dispose();

		using var rsp = await App.AuthenticatedClient.GetAsync($"/guideline/{id}", Ct);

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.Equal(id, json.RootElement.GetProperty("id").GetGuid());
		Assert.Equal("name", json.RootElement.GetProperty("name").GetString());
	}

	[Fact]
	public async Task GetGuideline_WithNonExistentId_Returns404ProblemDetails()
	{
		using var rsp = await App.AuthenticatedClient.GetAsync($"/guideline/{Guid.NewGuid()}", Ct);

		await AssertNotFoundProblemAsync(rsp);
	}

	[Fact]
	public async Task GetGuideline_WithNonGuidId_Returns404()
	{
		using var rsp = await App.AuthenticatedClient.GetAsync("/guideline/not-a-guid", Ct);

		Assert.Equal(HttpStatusCode.NotFound, rsp.StatusCode);
	}

	[Fact]
	public async Task GetGuidelineFile_WithExistingId_StreamsStoredFile()
	{
		var id = Guid.NewGuid();
		var content = BuildGuidelineJson(id);
		(await UploadAsync(content, "download.json")).Dispose();

		using var rsp = await App.AuthenticatedClient.GetAsync($"/guideline/{id}/file", Ct);

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		Assert.Equal("application/json", rsp.Content.Headers.ContentType?.MediaType);
		Assert.Equal("attachment", rsp.Content.Headers.ContentDisposition?.DispositionType);
		Assert.Equal("download.json", rsp.Content.Headers.ContentDisposition?.FileNameStar
			?? rsp.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
		Assert.Equal(Encoding.UTF8.GetByteCount(content), rsp.Content.Headers.ContentLength);
		Assert.Equal(content, await rsp.Content.ReadAsStringAsync(Ct));
	}

	[Fact]
	public async Task GetGuidelineFile_WithNonExistentId_Returns404ProblemDetails()
	{
		using var rsp = await App.AuthenticatedClient.GetAsync($"/guideline/{Guid.NewGuid()}/file", Ct);

		await AssertNotFoundProblemAsync(rsp);
	}

	[Fact]
	public async Task DeleteGuideline_WithExistingId_Returns204AndRemovesIt()
	{
		var id = Guid.NewGuid();
		(await UploadAsync(BuildGuidelineJson(id), "delete.json")).Dispose();

		using var rsp = await App.AuthenticatedClient.DeleteAsync($"/guideline/{id}", Ct);

		Assert.Equal(HttpStatusCode.NoContent, rsp.StatusCode);
		using var get = await App.AuthenticatedClient.GetAsync($"/guideline/{id}", Ct);
		Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
		Assert.DoesNotContain(App.StoredObjects.Keys, k => k.StartsWith($"guideline/{id}/", StringComparison.Ordinal));
	}

	[Fact]
	public async Task DeleteGuideline_WithNonExistentId_Returns404ProblemDetails()
	{
		using var rsp = await App.AuthenticatedClient.DeleteAsync($"/guideline/{Guid.NewGuid()}", Ct);

		await AssertNotFoundProblemAsync(rsp);
	}

	[Theory]
	[InlineData("GET", "/guidelines")]
	[InlineData("GET", "/guideline/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11")]
	[InlineData("GET", "/guideline/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/file")]
	[InlineData("DELETE", "/guideline/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11")]
	[InlineData("POST", "/guideline")]
	[InlineData("POST", "/guideline/check")]
	[InlineData("GET", "/guidelines/classifications")]
	[InlineData("GET", "/guideline/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/removal")]
	[InlineData("POST", "/guideline/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/archive")]
	public async Task Endpoints_WithoutAuthentication_Return401(string method, string route)
	{
		using var request = new HttpRequestMessage(new HttpMethod(method), route);

		using var rsp = await App.Client.SendAsync(request, Ct);

		Assert.Equal(HttpStatusCode.Unauthorized, rsp.StatusCode);
	}

	[Theory]
	[InlineData("POST", "/guideline")]
	[InlineData("POST", "/guideline/check")]
	[InlineData("DELETE", "/guideline/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11")]
	[InlineData("GET", "/guideline/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/removal")]
	[InlineData("POST", "/guideline/6f1b0b8e-8d5e-4a43-9a43-0f2b1c5b9c11/archive")]
	public async Task ChangingTheDataModel_WithoutTheAdminRole_Returns403(string method, string route)
	{
		using var request = new HttpRequestMessage(new HttpMethod(method), route);

		using var rsp = await App.ReaderClient.SendAsync(request, Ct);

		Assert.Equal(HttpStatusCode.Forbidden, rsp.StatusCode);
	}

	[Theory]
	[InlineData("/guidelines")]
	[InlineData("/guidelines/classifications")]
	public async Task Reading_WithoutTheAdminRole_IsAllowed(string route)
	{
		using var rsp = await App.ReaderClient.GetAsync(route, Ct);

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
	}

	[Fact]
	public async Task Removal_CountsWhatLeavesAndListsWhatAnotherGuidelineKeeps()
	{
		var id = Guid.NewGuid();
		var other = Guid.NewGuid();
		(await UploadAsync(BuildGuidelineJson(id), "removal.json")).Dispose();
		await PublishedAsync(
			new ClassificationPublication(id, "https://example.org/Room", "h1", ["p1", "p2"]),
			new ClassificationPublication(id, "https://example.org/Building", "h2", ["p3"]),
			new ClassificationPublication(other, "https://example.org/Building", "h3", ["p3"]));

		using var rsp = await App.AuthenticatedClient.GetAsync($"/guideline/{id}/removal", Ct);

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		var root = json.RootElement;
		Assert.Equal(1, root.GetProperty("classificationCount").GetInt32());
		Assert.Equal("https://example.org/Room", Assert.Single(root.GetProperty("removed").EnumerateArray()).GetString());
		Assert.Equal(2, root.GetProperty("propertyCount").GetInt32());
		Assert.Equal(1, root.GetProperty("keptCount").GetInt32());
		Assert.Equal("https://example.org/Building", Assert.Single(root.GetProperty("kept").EnumerateArray()).GetString());
	}

	[Fact]
	public async Task Removal_WithPropertiesNotRecorded_LeavesTheirCountOpen()
	{
		var id = Guid.NewGuid();
		(await UploadAsync(BuildGuidelineJson(id), "unrecorded.json")).Dispose();
		await PublishedAsync(new ClassificationPublication(id, "https://example.org/Space", "h1"));

		using var rsp = await App.AuthenticatedClient.GetAsync($"/guideline/{id}/removal", Ct);

		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.Equal(1, json.RootElement.GetProperty("classificationCount").GetInt32());
		Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("propertyCount").ValueKind);
	}

	[Fact]
	public async Task Removal_WithNonExistentId_Returns404ProblemDetails()
	{
		using var rsp = await App.AuthenticatedClient.GetAsync($"/guideline/{Guid.NewGuid()}/removal", Ct);

		await AssertNotFoundProblemAsync(rsp);
	}

	[Fact]
	public async Task Health_IsAnonymous()
	{
		using var rsp = await App.Client.GetAsync("/health", Ct);

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
	}

	[Fact]
	public async Task Swagger_ServesDocumentAtPreviousPath()
	{
		using var rsp = await App.Client.GetAsync("/swagger/v1/swagger.json", Ct);

		Assert.Equal(HttpStatusCode.OK, rsp.StatusCode);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		var paths = json.RootElement.GetProperty("paths");
		Assert.True(paths.TryGetProperty("/guideline", out _));
		Assert.True(paths.TryGetProperty("/guidelines", out _));
		Assert.True(paths.TryGetProperty("/guideline/{id}", out _));
		Assert.True(paths.TryGetProperty("/guideline/{id}/file", out _));

		// PlatformConfig's generated client (openapi-typescript-codegen) derives service and method
		// names from tag and operation id: GuidelineService.postGuideline, getGuidelines, ...
		AssertOperation(paths, "/guideline", "post", "PostGuideline");
		AssertOperation(paths, "/guidelines", "get", "GetGuidelines");
		AssertOperation(paths, "/guideline/{id}", "get", "GetGuideline");
		AssertOperation(paths, "/guideline/{id}", "delete", "DeleteGuideline");
		AssertOperation(paths, "/guideline/{id}/file", "get", "GetGuidelineFile");
		AssertOperation(paths, "/guideline/check", "post", "CheckGuideline");
		AssertOperation(paths, "/guidelines/classifications", "get", "GetClassificationIdentifiers");
		AssertOperation(paths, "/guideline/{id}/archive", "post", "ArchiveGuideline");
	}

	private static void AssertOperation(JsonElement paths, string path, string verb, string operationId)
	{
		var operation = paths.GetProperty(path).GetProperty(verb);
		Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
		Assert.Equal("Guideline", Assert.Single(operation.GetProperty("tags").EnumerateArray()).GetString());
	}

	private static async Task AssertNotFoundProblemAsync(HttpResponseMessage rsp)
	{
		Assert.Equal(HttpStatusCode.NotFound, rsp.StatusCode);
		Assert.Equal("application/problem+json", rsp.Content.Headers.ContentType?.MediaType);
		using var json = JsonDocument.Parse(await rsp.Content.ReadAsStringAsync(Ct));
		Assert.Equal(404, json.RootElement.GetProperty("status").GetInt32());
		Assert.Equal("Not Found", json.RootElement.GetProperty("title").GetString());
		Assert.True(json.RootElement.TryGetProperty("traceId", out _));
	}

	private async Task PublishedAsync(params ClassificationPublication[] classifications)
	{
		using var scope = App.Services.CreateScope();
		var context = scope.ServiceProvider.GetRequiredService<GuidelineDbContext>();
		context.ClassificationPublications.AddRange(classifications);
		await context.SaveChangesAsync(Ct);
	}

	private Task<HttpResponseMessage> UploadAsync(string content, string fileName, string? owner = null) =>
		PostFileAsync("/guideline", content, fileName, owner);

	private Task<HttpResponseMessage> PostFileAsync(string route, string content, string fileName, string? owner = null)
	{
		var file = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
		file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
		var form = new MultipartFormDataContent { { file, "file", fileName } };
		if (owner is not null)
			form.Add(new StringContent(owner), "owner");
		return App.AuthenticatedClient.PostAsync(route, form, Ct);
	}

	/// <summary>
	/// Serializes a minimal guideline that passes structural validation, carrying the given identifier.
	/// </summary>
	private static string BuildGuidelineJson(Guid identifier)
	{
		var guideline = new global::Guideline.Model.Model.Guideline { Identifier = identifier.ToString() };
		var domain = new Domain { Name = "TestDomain" };
		guideline.Domain = domain;

		var classification = new Classification { Name = "TestClassification" };
		domain.Classifications.Add(classification);

		var prop = new PropertySimple
		{
			Name = "TestProperty",
			StorageType = global::Guideline.Model.Enums.StorageType.String
		};
		domain.Properties.Add(prop);

		classification.ClassificationProperties.Add(new ClassificationProperty
		{
			PropertyAssignment = new PropertySimpleAssignment { Property = prop }
		});

		return new GuidelineReaderWriter().GetGuidelineAsString(guideline);
	}
}
