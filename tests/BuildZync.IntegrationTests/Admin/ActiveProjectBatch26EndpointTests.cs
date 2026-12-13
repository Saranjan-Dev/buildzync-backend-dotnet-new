using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BuildZync.Api.Endpoints.ActiveProject;
using BuildZync.Application.TestSupport;
using BuildZync.Contracts.Modules.AdminGovernance;
using BuildZync.Contracts.Modules.Finance;
using BuildZync.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BuildZync.IntegrationTests;

/// <summary>
/// Batch-26 HTTP: admin user/org/audit detail, active announcements, payment-events reads.
/// </summary>
[Trait("Stakeholder", "Admin")]
[Trait("Stakeholder", "Owner")]
[Trait("Stakeholder", "Contractor")]
public class ActiveProjectBatch26EndpointTests
{
    private const string ModelOnlyConnectionString =
        "Host=127.0.0.1;Port=9;Database=buildzync_model_check;Username=model;Password=unused";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public async Task Admin_User_Org_And_Audit_Detail_Gets()
    {
        await using var factory = CreateFixtureHost();
        using var admin = CreateClient(factory);
        AddActor(admin, SyntheticFixtureIds.AdminUserId);

        var user = await admin.GetAsync($"/v1/admin/users/{SyntheticFixtureIds.ContractorPmUserId}");
        var userBody = await user.Content.ReadAsStringAsync();
        Assert.True(user.StatusCode == HttpStatusCode.OK, userBody);
        Assert.Equal(
            SyntheticFixtureIds.ContractorPmUserId,
            JsonSerializer.Deserialize<AdminUserDirectoryItemDto>(userBody, JsonOptions)!.UserId);
        Assert.DoesNotContain("wage", userBody, StringComparison.OrdinalIgnoreCase);

        var org = await admin.GetAsync($"/v1/admin/organisations/{SyntheticFixtureIds.OrganisationId}");
        var orgBody = await org.Content.ReadAsStringAsync();
        Assert.True(org.StatusCode == HttpStatusCode.OK, orgBody);
        Assert.Equal(
            SyntheticFixtureIds.OrganisationId,
            JsonSerializer.Deserialize<AdminOrganisationDirectoryItemDto>(orgBody, JsonOptions)!.OrganisationId);

        var suspend = await admin.PostAsJsonAsync(
            $"/v1/admin/users/{SyntheticFixtureIds.OwnerUserId}/suspend",
            new AdminAccountRestrictionRequest("Batch26 audit seed", 1));
        Assert.True(suspend.StatusCode == HttpStatusCode.OK, await suspend.Content.ReadAsStringAsync());

        var auditList = await admin.GetAsync("/v1/admin/audit");
        var auditListBody = await auditList.Content.ReadAsStringAsync();
        Assert.True(auditList.StatusCode == HttpStatusCode.OK, auditListBody);
        var events = JsonSerializer.Deserialize<List<AdminAnnouncementAuditViewDto>>(auditListBody, JsonOptions);
        Assert.NotNull(events);
        Assert.NotEmpty(events!);
        var eventId = events[0].AuditEventId;

        var auditGet = await admin.GetAsync($"/v1/admin/audit/{eventId}");
        var auditGetBody = await auditGet.Content.ReadAsStringAsync();
        Assert.True(auditGet.StatusCode == HttpStatusCode.OK, auditGetBody);
        Assert.Equal(
            eventId,
            JsonSerializer.Deserialize<AdminAnnouncementAuditViewDto>(auditGetBody, JsonOptions)!.AuditEventId);
    }

    [Fact]
    public async Task Active_Announcements_And_Payment_Events_Reads()
    {
        await using var factory = CreateFixtureHost();
        using var pm = CreateClient(factory);
        AddActor(pm, SyntheticFixtureIds.ContractorPmUserId);

        var active = await pm.GetAsync("/v1/announcements/active");
        var activeBody = await active.Content.ReadAsStringAsync();
        Assert.True(active.StatusCode == HttpStatusCode.OK, activeBody);
        var announcements = JsonSerializer.Deserialize<List<ActiveAnnouncementDto>>(activeBody, JsonOptions);
        Assert.NotNull(announcements);
        Assert.Contains(
            announcements!,
            a => a.AnnouncementId == SyntheticAdminFixture.SeedActiveAnnouncementId);
        Assert.DoesNotContain(
            announcements!,
            a => a.AnnouncementId == SyntheticAdminFixture.SeedAnnouncementId);

        using var owner = CreateClient(factory);
        AddActor(owner, SyntheticFixtureIds.OwnerUserId);
        var submit = await owner.PostAsJsonAsync(
            $"/v1/owner/projects/{SyntheticFixtureIds.ProjectId}/claims/{SyntheticClaimFixture.ApprovedClaimId}/bank-remittance",
            new BankRemittanceRequest(
                "REF-B26-EVENTS",
                "BankTransfer",
                "Commercial Bank",
                1_000_000_00L,
                new DateOnly(2026, 11, 26),
                "org/proj/slips/b26-events.pdf"));
        var submitBody = await submit.Content.ReadAsStringAsync();
        Assert.True(submit.StatusCode == HttpStatusCode.OK, submitBody);
        var proof = JsonSerializer.Deserialize<PaymentProofSummaryDto>(submitBody, JsonOptions)!;

        var ownerEvents = await owner.GetAsync(
            $"/v1/owner/projects/{SyntheticFixtureIds.ProjectId}/payment-events");
        var ownerEventsBody = await ownerEvents.Content.ReadAsStringAsync();
        Assert.True(ownerEvents.StatusCode == HttpStatusCode.OK, ownerEventsBody);
        var ownerProofs = JsonSerializer.Deserialize<List<PaymentProofSummaryDto>>(ownerEventsBody, JsonOptions);
        Assert.NotNull(ownerProofs);
        Assert.Contains(ownerProofs!, p => p.PaymentRecordId == proof.PaymentRecordId);
        Assert.DoesNotContain("objectKey", ownerEventsBody, StringComparison.OrdinalIgnoreCase);

        var verify = await pm.PostAsJsonAsync(
            $"/v1/contractor/projects/{SyntheticFixtureIds.ProjectId}/claims/{SyntheticClaimFixture.ApprovedClaimId}/verify-remittance",
            new VerifyRemittanceRequest(proof.PaymentRecordId, 1_000_000_00L, "Cleared"));
        Assert.True(verify.StatusCode == HttpStatusCode.OK, await verify.Content.ReadAsStringAsync());

        var contractorEvents = await pm.GetAsync(
            $"/v1/contractor/projects/{SyntheticFixtureIds.ProjectId}/payment-events");
        var contractorBody = await contractorEvents.Content.ReadAsStringAsync();
        Assert.True(contractorEvents.StatusCode == HttpStatusCode.OK, contractorBody);
        var composite = JsonSerializer.Deserialize<ProjectPaymentEventsDto>(contractorBody, JsonOptions)!;
        Assert.Contains(composite.Proofs, p => p.PaymentRecordId == proof.PaymentRecordId);
        Assert.NotEmpty(composite.Allocations);
        Assert.NotEmpty(composite.Events);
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
