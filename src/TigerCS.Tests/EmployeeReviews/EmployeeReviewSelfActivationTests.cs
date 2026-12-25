using Microsoft.EntityFrameworkCore;
using TigerCS.Application.Modules.EmployeeReviews;
using TigerCS.Application.Modules.EmployeeReviews.Dto;
using TigerCS.Application.Modules.EmployeeReviews.Services;

namespace TigerCS.Tests.EmployeeReviews;

/// <summary>A Customer Service department employee generating the code for a tablet assigned to them, over the real schema and repository.</summary>
public sealed class EmployeeReviewSelfActivationTests : IDisposable
{
    private readonly EmployeeReviewFixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private async Task<SelfActivationResult<MyActivationCodeDto>> GenerateAsync(Guid employee, Guid? deviceId = null, bool confirm = false)
    {
        using var context = _fx.CreateContext();
        return await _fx.CreateSelfActivationService(context).GenerateAsync(employee, new(deviceId, confirm));
    }

    [Fact]
    public async Task WithNoAssignedDevice_NothingIsCreated()
    {
        var result = await GenerateAsync(_fx.Amal);

        Assert.Equal(SelfActivationOutcome.NotFound, result.Outcome);
        Assert.Equal("No rating device assigned. Please contact your administrator.", result.Error);
        using var context = _fx.CreateContext();
        Assert.Empty(context.EmployeeReviewDevices.ToList());
        Assert.Empty(context.AuditEntries.ToList());
    }

    [Fact]
    public async Task ACode_IsStoredOnlyAsASaltedHash_AndAuditedUnderTheEmployee()
    {
        var (deviceId, _) = await _fx.RegisterPendingAsync("Desk 1", _fx.Amal);

        var result = await GenerateAsync(_fx.Amal);

        Assert.Equal(SelfActivationOutcome.Success, result.Outcome);
        using var context = _fx.CreateContext();
        var device = Assert.Single(context.EmployeeReviewDevices.ToList());
        Assert.Equal(deviceId, device.Id);
        Assert.Equal(_fx.Amal, device.EmployeeId);
        Assert.Null(device.TokenHash);
        Assert.Equal(ActivationCode.Hash(result.Value!.ActivationCode, device.ActivationCodeSalt!), device.ActivationCodeHash);
        Assert.Equal(EmployeeReviewFixture.Now.AddHours(24), device.ActivationCodeExpiresAtUtc);
        var audit = context.AuditEntries.Single(a => a.Action == "SelfServiceIssueReviewDeviceActivationCode");
        Assert.Equal(_fx.Amal, audit.ActorEmployeeId);
        Assert.DoesNotContain(result.Value.ActivationCode, audit.AfterValue);
    }

    [Fact]
    public async Task ANewCode_ReplacesTheOldOne_IsSingleUse_AndExpiresAfter24Hours()
    {
        await _fx.RegisterPendingAsync("Desk 1", _fx.Amal);
        var first = (await GenerateAsync(_fx.Amal)).Value!;
        var second = (await GenerateAsync(_fx.Amal)).Value!;

        Assert.Equal(ActivateTabletOutcome.InvalidCode, (await _fx.ActivateAsync(first.ActivationCode)).Outcome);
        Assert.Equal(ActivateTabletOutcome.Activated, (await _fx.ActivateAsync(second.ActivationCode)).Outcome);
        Assert.Equal(ActivateTabletOutcome.InvalidCode, (await _fx.ActivateAsync(second.ActivationCode)).Outcome);

        var third = (await GenerateAsync(_fx.Amal, confirm: true)).Value!;
        _fx.Time.UtcNow = EmployeeReviewFixture.Now.AddHours(24);
        Assert.Equal(ActivateTabletOutcome.InvalidCode, (await _fx.ActivateAsync(third.ActivationCode)).Outcome);
    }

    [Fact]
    public async Task ReplacingAnActivatedTablet_NeedsConfirmation_AndKeepsItsRatings()
    {
        var (deviceId, token) = await _fx.RegisterAsync("Desk 1", _fx.Amal);
        await _fx.SubmitAsync(token, 5, "Great", EmployeeReviewFixture.Now);

        var refused = await GenerateAsync(_fx.Amal);
        Assert.Equal(SelfActivationOutcome.ConfirmationRequired, refused.Outcome);
        using (var context = _fx.CreateContext())
        {
            Assert.NotNull(context.EmployeeReviewDevices.Single().TokenHash);
        }

        var confirmed = await GenerateAsync(_fx.Amal, confirm: true);

        Assert.Equal(deviceId, confirmed.Value!.DeviceId);
        using var after = _fx.CreateContext();
        Assert.Null(after.EmployeeReviewDevices.Single().TokenHash);
        Assert.Equal(_fx.Amal, after.EmployeeReviews.Single().EmployeeId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATabletTheAdministratorSwitchedOff_CannotBeBroughtBack(bool revoke)
    {
        var (deviceId, _) = await _fx.RegisterAsync("Desk 1", _fx.Amal);
        using (var context = _fx.CreateContext())
        {
            var admin = _fx.CreateAdminService(context);
            Assert.True(revoke ? (await admin.RevokeAsync(_fx.Admin, deviceId)).IsSuccess : (await admin.SetActiveAsync(_fx.Admin, deviceId, false)).IsSuccess);
        }

        Assert.Equal(SelfActivationOutcome.Conflict, (await GenerateAsync(_fx.Amal, confirm: true)).Outcome);
        Assert.Equal(SelfActivationOutcome.Conflict, (await GenerateAsync(_fx.Amal, deviceId, confirm: true)).Outcome);
        using var after = _fx.CreateContext();
        Assert.False(Assert.Single(after.EmployeeReviewDevices.ToList()).IsActive);
    }

    [Fact]
    public async Task AnotherEmployeesTablet_IsNotFound_AndUntouched()
    {
        var (deviceId, _) = await _fx.RegisterPendingAsync("Desk B", _fx.Bilal);

        var result = await GenerateAsync(_fx.Amal, deviceId, confirm: true);

        Assert.Equal(SelfActivationOutcome.NotFound, result.Outcome);
        using var context = _fx.CreateContext();
        Assert.Equal(_fx.Bilal, Assert.Single(context.EmployeeReviewDevices.ToList()).EmployeeId);
    }

    [Fact]
    public async Task OnlyActiveMembersOfTheCustomerServiceDepartment_MayGenerate_EvenWithAnAssignedTablet()
    {
        foreach (var employee in new[] { _fx.Hadi, _fx.Admin })
        {
            await _fx.RegisterPendingAsync($"Desk {employee:N}", employee);
            Assert.Equal(SelfActivationOutcome.NotCustomerService, (await GenerateAsync(employee)).Outcome);
        }

        Assert.Equal(SelfActivationOutcome.NotCustomerService, (await GenerateAsync(_fx.Departed)).Outcome);
        Assert.Equal(SelfActivationOutcome.NotCustomerService, (await GenerateAsync(Guid.NewGuid())).Outcome);

        // Membership of the department is what counts, whatever the role.
        foreach (var employee in new[] { _fx.Manager, _fx.Supervisor })
        {
            await _fx.RegisterPendingAsync($"Desk {employee:N}", employee);
            Assert.Equal(SelfActivationOutcome.Success, (await GenerateAsync(employee)).Outcome);
        }
    }

    [Fact]
    public async Task WithSeveralTablets_TheEmployeeMustChooseOne()
    {
        var (first, _) = await _fx.RegisterPendingAsync("Desk 1", _fx.Amal);
        var (second, _) = await _fx.RegisterPendingAsync("Desk 2", _fx.Amal);

        Assert.Equal(SelfActivationOutcome.Conflict, (await GenerateAsync(_fx.Amal)).Outcome);
        Assert.Equal(second, (await GenerateAsync(_fx.Amal, second)).Value!.DeviceId);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task Generation_IsRateLimited_PerEmployee()
    {
        await _fx.RegisterPendingAsync("Desk A", _fx.Amal);
        await _fx.RegisterPendingAsync("Desk B", _fx.Bilal);
        for (var i = 0; i < EmployeeReviewSelfActivationService.MaxCodesPerWindow; i++)
        {
            Assert.Equal(SelfActivationOutcome.Success, (await GenerateAsync(_fx.Amal)).Outcome);
        }

        Assert.Equal(SelfActivationOutcome.TooManyRequests, (await GenerateAsync(_fx.Amal)).Outcome);
        Assert.Equal(SelfActivationOutcome.Success, (await GenerateAsync(_fx.Bilal)).Outcome);
    }

    [Fact]
    public async Task ReassigningATablet_KillsThePreviousEmployeesPendingCode_AndTheirAccessToIt()
    {
        var (deviceId, _) = await _fx.RegisterPendingAsync("Desk 1", _fx.Amal);
        var issued = (await GenerateAsync(_fx.Amal)).Value!;
        using (var context = _fx.CreateContext())
        {
            Assert.True((await _fx.CreateAdminService(context).UpdateAsync(_fx.Admin, deviceId, new("Desk 1", _fx.Bilal))).IsSuccess);
        }

        Assert.Equal(ActivateTabletOutcome.InvalidCode, (await _fx.ActivateAsync(issued.ActivationCode)).Outcome);
        Assert.Equal(SelfActivationOutcome.NotFound, (await GenerateAsync(_fx.Amal, deviceId)).Outcome);
        Assert.Equal(SelfActivationOutcome.Success, (await GenerateAsync(_fx.Bilal)).Outcome);
    }
}
