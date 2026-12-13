using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BuildZync.Api.Endpoints.ActiveProject;
using BuildZync.Application.TestSupport;
using BuildZync.Contracts.Modules.AdminGovernance;
using BuildZync.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BuildZync.IntegrationTests;

/// <summary>
/// Batch-11 Admin governance HTTP: dashboard/users/registry/announcements/settings/audit
/// with synthetic MFA fixture actors.
/// </summary>
[Trait("Stakeholder", "Admin")]
public class AdminGovernanceEndpointTests
{
    private const string ModelOnlyConnectionString =
        "Host=127.0.0.1;Port=9;Database=buildzync_model_check;Username=model;Password=unused";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public async Task Admin_With_Mfa_Reads_Dashboard_And_Registry_Without_Commercial_Leakage()
    {
        await using var factory = CreateFixtureHost();
        using var client = CreateClient(factory);
        AddActor(client, SyntheticFixtureIds.AdminUserId);

        var dashboard = await client.GetAsync("/v1/admin/dashboard");
        var dashBody = await dashboard.Content.ReadAsStringAsync();
        Assert.True(dashboard.StatusCode == HttpStatusCode.OK, dashBody);
        Assert.DoesNotContain("wage", dashBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vault", dashBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("contract", dashBody, StringComparison.OrdinalIgnoreCase);

        var projects = await client.GetAsync("/v1/admin/projects?district=Colombo");
        var projectsBody = await projects.Content.ReadAsStringAsync();
        Assert.True(projects.StatusCode == HttpStatusCode.OK, projectsBody);
        using var doc = JsonDocument.Parse(projectsBody);
        Assert.True(doc.RootElement.TryGetProperty("items", out var items));
        Assert.True(items.GetArrayLength() >= 1);
        Assert.Contains("Colombo", projectsBody, StringComparison.Ordinal);

        var queue = await client.GetAsync("/v1/admin/verification-queue");
        Assert.Equal(HttpStatusCode.OK, queue.StatusCode);
        Assert.Contains(
            SyntheticAdminFixture.PendingVerificationCases.ToString(),
            await queue.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Owner_Is_Forbidden_From_Admin_Dashboard()
    {
        await using var factory = CreateFixtureHost();
        using var client = CreateClient(factory);
        AddActor(client, SyntheticFixtureIds.OwnerUserId);

        var response = await client.GetAsync("/v1/admin/dashboard");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("RoleDenied", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Suspend_Then_Reactivate_User_Appends_Audit()
    {
        await using var factory = CreateFixtureHost();
        using var client = CreateClient(factory);
        AddActor(client, SyntheticFixtureIds.AdminUserId);

        var suspend = await client.PostAsJsonAsync(
            $"/v1/admin/users/{SyntheticFixtureIds.OwnerUserId}/suspend",
            new AdminAccountRestrictionRequest("Compliance investigation", 1));
        var suspendBody = await suspend.Content.ReadAsStringAsync();
        Assert.True(suspend.StatusCode == HttpStatusCode.OK, suspendBody);
        Assert.Equal(
            "Suspended",
            JsonSerializer.Deserialize<AdminUserDirectoryItemDto>(suspendBody, JsonOptions)!.AccountStatus);

        var reactivate = await client.PostAsJsonAsync(
            $"/v1/admin/users/{SyntheticFixtureIds.OwnerUserId}/reactivate",
            new AdminAccountRestrictionRequest("Investigation cleared", 2));
        var reactivateBody = await reactivate.Content.ReadAsStringAsync();
        Assert.True(reactivate.StatusCode == HttpStatusCode.OK, reactivateBody);
        Assert.Equal(
            "Active",
            JsonSerializer.Deserialize<AdminUserDirectoryItemDto>(reactivateBody, JsonOptions)!.AccountStatus);

        var audit = await client.GetAsync(
            $"/v1/admin/audit?subjectId={SyntheticFixtureIds.OwnerUserId}");
        var auditBody = await audit.Content.ReadAsStringAsync();
        Assert.True(audit.StatusCode == HttpStatusCode.OK, auditBody);
        using var doc = JsonDocument.Parse(auditBody);
        Assert.True(doc.RootElement.GetArrayLength() >= 2);
    }

    [Fact]
    public async Task Admin_Cannot_Suspend_SiteSupervisor()
    {
        await using var factory = CreateFixtureHost();
        using var client = CreateClient(factory);
        AddActor(client, SyntheticFixtureIds.AdminUserId);

        var response = await client.PostAsJsonAsync(
            $"/v1/admin/users/{SyntheticFixtureIds.SupervisorUserId}/suspend",
            new AdminAccountRestrictionRequest("Attempted admin suspend of contractor staff", 1));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(
            "ADM_UNAUTHORIZED_WRITE",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_Cannot_Suspend_Self()
    {
        await using var factory = CreateFixtureHost();
        using var client = CreateClient(factory);
        AddActor(client, SyntheticFixtureIds.AdminUserId);

        var response = await client.PostAsJsonAsync(
            $"/v1/admin/users/{SyntheticFixtureIds.AdminUserId}/suspend",
            new AdminAccountRestrictionRequest("self", 1));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(
            "ADM_SELF_RESTRICTION_DENIED",
            await response.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_And_Publish_Announcement_Freezes_Payload()
    {
        await using var factory = CreateFixtureHost();
        using var client = CreateClient(factory);
        AddActor(client, SyntheticFixtureIds.AdminUserId);

        var create = await client.PostAsJsonAsync(
            "/v1/admin/announcements",
            new AdminAnnouncementCreateRequest(
                "Safety bulletin",
                "Wear PPE on all active sites.",
                "ContractorsOnly"));
        var createBody = await create.Content.ReadAsStringAsync();
        Assert.True(create.StatusCode == HttpStatusCode.OK, createBody);
        var draft = JsonSerializer.Deserialize<AdminAnnouncementSummaryDto>(createBody, JsonOptions)!;
        Assert.Equal("Draft", draft.Status);
        Assert.False(draft.IsPayloadImmutable);

        var publish = await client.PostAsync(
            $"/v1/admin/announcements/{draft.AnnouncementId}/publish",
            null);
        var publishBody = await publish.Content.ReadAsStringAsync();
        Assert.True(publish.StatusCode == HttpStatusCode.OK, publishBody);
        var published = JsonSerializer.Deserialize<AdminAnnouncementSummaryDto>(publishBody, JsonOptions)!;
        Assert.True(published.IsPayloadImmutable);
        Assert.Contains("DeliveryQueued", published.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Settings_Update_Requires_Exact_Row_Version_And_Rejects_Supplier_Portal()
    {
        await using var factory = CreateFixtureHost();
        using var client = CreateClient(factory);
        AddActor(client, SyntheticFixtureIds.AdminUserId);

        var list = await client.GetAsync("/v1/admin/settings");
        var listBody = await list.Content.ReadAsStringAsync();
        Assert.True(list.StatusCode == HttpStatusCode.OK, listBody);

        var update = await client.PostAsJsonAsync(
            "/v1/admin/settings",
            new AdminSettingUpsertRequest(
                "supportContactEmail",
                "OperationalToggle",
                "ops@buildzync.example",
                ExpectedRowVersion: 1));
        var updateBody = await update.Content.ReadAsStringAsync();
        Assert.True(update.StatusCode == HttpStatusCode.OK, updateBody);
        Assert.Equal(
            2,
            JsonSerializer.Deserialize<AdminOperationalSettingDto>(updateBody, JsonOptions)!.RowVersion);

        var gated = await client.PostAsJsonAsync(
            "/v1/admin/settings",
            new AdminSettingUpsertRequest(
                "supplierPortalEnabled",
                "OperationalToggle",
                "true"));
        Assert.Equal(HttpStatusCode.Forbidden, gated.StatusCode);
        Assert.Contains(
            "ADM_FEATURE_GATED",
            await gated.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    private static void AddActor(HttpClient client, Guid userId) =>
        client.DefaultRequestHeaders.Add(
            ActiveProjectReadEndpoints.SyntheticUserIdHeader,
            userId.ToString());

    private static WebApplicationFactory<Program> CreateFixtureHost() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting($"ConnectionStrings:{BuildZyncConnection.Name}", ModelOnlyConnectionString);
            builder.UseSetting(SyntheticFixtureEnvironment.EnableConfigKey, "true");
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
}
