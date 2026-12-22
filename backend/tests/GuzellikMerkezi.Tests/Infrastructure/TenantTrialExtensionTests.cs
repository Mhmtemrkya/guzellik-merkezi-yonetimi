using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Application.Features.Features;
using GuzellikMerkezi.Application.Features.Tenants;
using GuzellikMerkezi.Application.Validation;
using GuzellikMerkezi.Domain.Exceptions;
using GuzellikMerkezi.Domain.Entities;
using GuzellikMerkezi.Domain.Enums;
using GuzellikMerkezi.Infrastructure.Persistence;
using GuzellikMerkezi.Infrastructure.Security;
using GuzellikMerkezi.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace GuzellikMerkezi.Tests.Infrastructure;

/// <summary>
/// DENEME UZATMA (kullanıcı isteği 22 Ara 2026: "deneme süresi bitmiş kurumların deneme süresini artırabilmeliyiz"):
/// bitmiş denemede gün bugüne eklenir ve kurum yeniden açılır; aktif, kapatılmış, elle askıya alınmış ya da silinmeyi
/// bekleyen kurum bu yoldan açılamaz.
/// </summary>
public sealed class TenantTrialExtensionTests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Denemesi <paramref name="endsInDays"/> gün sonra (eksi: önce) biten kurum.</summary>
    private static Tenant OnTrial(int endsInDays, DateTime? now = null)
    {
        var tenant = new Tenant("Deneme Kurumu", $"dnm-{Guid.NewGuid():N}"[..20], "Premium", TenantStatus.Trial);
        tenant.StartTrial((now ?? Now).AddDays(endsInDays - Tenant.DefaultTrialDays));
        return tenant;
    }

    [Fact]
    public void EndedTrial_IsExtendedFromToday_AndReopened()
    {
        var tenant = OnTrial(-30);
        tenant.Suspend();

        tenant.ExtendTrial(14, Now);

        Assert.Equal(TenantStatus.Trial, tenant.Status);
        Assert.Equal(Now.AddDays(14), tenant.TrialEndsAtUtc);
        Assert.False(tenant.IsTrialExpired(Now));
    }

    [Theory]
    [InlineData(-1, 7, 7)]
    [InlineData(0, 7, 7)]
    [InlineData(5, 7, 12)]
    public void RunningTrial_IsExtendedFromItsEnd(int endsInDays, int days, int expected)
    {
        var tenant = OnTrial(endsInDays);
        tenant.ExtendTrial(days, Now);
        Assert.Equal(Now.AddDays(expected), tenant.TrialEndsAtUtc);
        Assert.Equal(DateTimeKind.Utc, tenant.TrialEndsAtUtc!.Value.Kind);
    }

    [Fact]
    public void TenantsThatAreNotOnAnEndedOrRunningTrial_AreRefused()
    {
        var active = OnTrial(-1);
        active.Activate();
        var cancelled = OnTrial(-1);
        cancelled.Cancel();
        var closedByHand = OnTrial(5);
        closedByHand.Suspend();
        var suspendedCustomer = OnTrial(-1);
        suspendedCustomer.Activate();
        suspendedCustomer.Suspend();
        var notStarted = OnTrial(-1);
        notStarted.ResetTrialForNextOwnerLogin();

        foreach (var tenant in new[] { active, cancelled, closedByHand, suspendedCustomer, notStarted })
        {
            var before = (tenant.Status, tenant.TrialEndsAtUtc);
            Assert.NotNull(tenant.TrialExtensionProblem(Now));
            Assert.Throws<DomainException>(() => tenant.ExtendTrial(7, Now));
            Assert.Equal(before, (tenant.Status, tenant.TrialEndsAtUtc));
        }
    }

    [Fact]
    public void DaysAndTotalAreLimited()
    {
        Assert.Throws<DomainException>(() => OnTrial(1).ExtendTrial(0, Now));
        Assert.Throws<DomainException>(() => OnTrial(1).ExtendTrial(Tenant.MaxTrialExtensionDays + 1, Now));

        var tenant = OnTrial(Tenant.MaxTrialAheadDays - 7);
        tenant.ExtendTrial(7, Now);
        Assert.Throws<DomainException>(() => tenant.ExtendTrial(1, Now));

        var validator = new ExtendTenantTrialRequestValidator();
        Assert.True(validator.Validate(new ExtendTenantTrialRequest(1)).IsValid);
        Assert.True(validator.Validate(new ExtendTenantTrialRequest(90)).IsValid);
        Assert.False(validator.Validate(new ExtendTenantTrialRequest(0)).IsValid);
        Assert.False(validator.Validate(new ExtendTenantTrialRequest(91)).IsValid);
    }

    private static DbContextOptions<GuzellikDbContext> NewOptions() =>
        new DbContextOptionsBuilder<GuzellikDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static TenantService Service(GuzellikDbContext db, IAuditLogger? audit = null, IFeatureService? features = null) =>
        new(db, new PasswordHasher(), features ?? new AllowAllFeatureService(), audit ?? new NoopAuditLogger(), TestSearchIndex.Create());

    [Fact]
    public async Task Service_SavesTheNewEnd_AndWritesTheAuditRecord()
    {
        var options = NewOptions();
        var tenant = OnTrial(-30, DateTime.UtcNow);
        tenant.Suspend();
        await using (var db = new GuzellikDbContext(options))
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }

        var audit = Substitute.For<IAuditLogger>();
        var features = Substitute.For<IFeatureService>();
        await using (var db = new GuzellikDbContext(options))
        {
            var result = await Service(db, audit, features).ExtendTrialAsync(tenant.Id, 14);
            Assert.True(result.IsSuccess);
            Assert.Equal("Trial", result.Value!.Status);
            Assert.InRange(result.Value.TrialEndsAtUtc, DateTime.UtcNow.AddDays(14).AddMinutes(-5), DateTime.UtcNow.AddDays(14));
        }

        await using var read = new GuzellikDbContext(options);
        Assert.Equal(TenantStatus.Trial, (await read.Tenants.AsNoTracking().SingleAsync(x => x.Id == tenant.Id)).Status);
        features.Received(1).InvalidateTenant(tenant.Id);
        await audit.Received(1).LogAsync(tenant.Id, null, "ExtendTrial", "Tenant", tenant.Id, Arg.Any<string?>(), Arg.Any<object?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Service_RefusesUnknownActiveAndDeletingTenants()
    {
        var options = NewOptions();
        var active = OnTrial(-1, DateTime.UtcNow);
        active.Activate();
        var tenant = OnTrial(-1, DateTime.UtcNow);
        tenant.Suspend();
        await using (var db = new GuzellikDbContext(options))
        {
            db.Tenants.AddRange(active, tenant);
            tenant.RequestDeletion(DateTime.UtcNow, 30, null, null);
            await db.SaveChangesAsync();
        }

        await using (var db = new GuzellikDbContext(options))
        {
            var service = Service(db);
            Assert.Equal("NotFound", (await service.ExtendTrialAsync(Guid.NewGuid(), 7)).Error?.Code);
            Assert.Equal("Conflict", (await service.ExtendTrialAsync(active.Id, 7)).Error?.Code);
            Assert.Equal("Conflict", (await service.ExtendTrialAsync(tenant.Id, 7)).Error?.Code);
        }

        await using var read = new GuzellikDbContext(options);
        Assert.Equal(TenantStatus.Suspended, (await read.Tenants.AsNoTracking().SingleAsync(x => x.Id == tenant.Id)).Status);
    }

    /// <summary>Gerçek MySQL: iki eşzamanlı uzatma satır kilidinde sıraya girer, ikisi de sayılır.</summary>
    [MySqlFact]
    public async Task MySql_ConcurrentExtensionsAddUp()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var tenant = OnTrial(3, DateTime.UtcNow);
        await using (var db = database.NewContext())
        {
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }

        async Task<bool> Extend()
        {
            await using var db = database.NewContext();
            return (await Service(db).ExtendTrialAsync(tenant.Id, 7)).IsSuccess;
        }

        Assert.All(await Task.WhenAll(Extend(), Extend()), Assert.True);
        await using var read = database.NewContext();
        var saved = await read.Tenants.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == tenant.Id);
        Assert.InRange(saved.TrialEndsAtUtc!.Value, DateTime.UtcNow.AddDays(17).AddMinutes(-5), DateTime.UtcNow.AddDays(17));
    }
}
