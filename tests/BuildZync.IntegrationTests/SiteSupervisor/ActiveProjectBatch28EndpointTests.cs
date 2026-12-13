using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BuildZync.Api.Endpoints.ActiveProject;
using BuildZync.Application.TestSupport;
using BuildZync.Contracts.Modules.AdminGovernance;
using BuildZync.Contracts.Modules.FieldOperations;
using BuildZync.Contracts.Modules.Finance;
using BuildZync.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace BuildZync.IntegrationTests;

/// <summary>
/// Batch-28 HTTP: register synonym paths for machinery, dispute, daily-reports, audit list, restrict.
/// </summary>
[Trait("Stakeholder", "SiteSupervisor")]
[Trait("Stakeholder", "Contractor")]
[Trait("Stakeholder", "Owner")]
[Trait("Stakeholder", "Admin")]
public class ActiveProjectBatch28EndpointTests
{
    private const string ModelOnlyConnectionString =
        "Host=127.0.0.1;Port=9;Database=buildzync_model_check;Username=model;Password=unused";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public async Task Machinery_And_Daily_Report_Synonym_Paths()
    {
        await using var factory = CreateFixtureHost();
        using var pm = CreateClient(factory);
        AddActor(pm, SyntheticFixtureIds.ContractorPmUserId);

        var register = await pm.PostAsJsonAsync(
            $"/v1/contractor/projects/{SyntheticFixtureIds.ProjectId}/machinery",
            new MachineryRentalRegisterRequest(
                "Backhoe",
                SyntheticProcurementFixture.VendorId,
                new DateOnly(2026, 11, 26),
                DailyRateMinorUnits: 40_000_00L,
                OperatorIncluded: true));
        var registerBody = await register.Content.ReadAsStringAsync();
        Assert.True(register.StatusCode == HttpStatusCode.OK, registerBody);

        var list = await pm.GetAsync(
            $"/v1/contractor/projects/{SyntheticFixtureIds.ProjectId}/machinery");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);

        using var supervisor = CreateClient(factory);
        AddActor(supervisor, SyntheticFixtureIds.SupervisorUserId);
        var draft = await supervisor.PostAsJsonAsync(
            $"/v1/supervisor/projects/{SyntheticFixtureIds.ProjectId}/daily-reports",
            new DailyReportDraftRequest(
                new DateOnly(2026, 11, 27),
                "SunnyClear"));
        Assert.True(draft.StatusCode == HttpStatusCode.OK, await draft.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Dispute_Restrict_And_Audit_Log_Synonyms()
    {
        await using var factory = CreateFixtureHost();
        using var owner = CreateClient(factory);
        AddActor(owner, SyntheticFixtureIds.OwnerUserId);
        var submit = await owner.PostAsJsonAsync(
            $"/v1/owner/projects/{SyntheticFixtureIds.ProjectId}/claims/{SyntheticClaimFixture.ApprovedClaimId}/bank-remittance",
            new BankRemittanceRequest(
                "REF-B28-DISPUTE",
                "BankTransfer",
                "Commercial Bank",
                1_000_000_00L,
                new DateOnly(2026, 11, 26),
                "org/proj/slips/b28.pdf"));
        var proof = JsonSerializer.Deserialize<PaymentProofSummaryDto>(
            await submit.Content.ReadAsStringAsync(), JsonOptions)!;

        using var pm = CreateClient(factory);
        AddActor(pm, SyntheticFixtureIds.ContractorPmUserId);
        var dispute = await pm.PostAsJsonAsync(
            $"/v1/contractor/projects/{SyntheticFixtureIds.ProjectId}/claims/{SyntheticClaimFixture.ApprovedClaimId}/dispute",
            new DisputeRemittanceRequest(proof.PaymentRecordId, "Short deposit"));
        Assert.True(dispute.StatusCode == HttpStatusCode.OK, await dispute.Content.ReadAsStringAsync());

        using var admin = CreateClient(factory);
        AddActor(admin, SyntheticFixtureIds.AdminUserId);

        // Option A: Admin cannot restrict contractor-managed SiteSupervisors directly
        var supervisorRestrict = await admin.PostAsJsonAsync(
            $"/v1/admin/users/{SyntheticFixtureIds.SupervisorUserId}/restrict",
            new AdminAccountRestrictionRequest("Batch28 supervisor denied", 1));
        Assert.Equal(HttpStatusCode.Forbidden, supervisorRestrict.StatusCode);

        // Admin can restrict Admin-governed accounts (ProjectOwner / ContractorPM)
        var restrict = await admin.PostAsJsonAsync(
            $"/v1/admin/users/{SyntheticFixtureIds.OwnerUserId}/restrict",
            new AdminAccountRestrictionRequest("Batch28 synonym restrict", 1));
        Assert.True(restrict.StatusCode == HttpStatusCode.OK, await restrict.Content.ReadAsStringAsync());

        var logs = await admin.GetAsync("/v1/admin/audit");
        Assert.Equal(HttpStatusCode.OK, logs.StatusCode);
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
