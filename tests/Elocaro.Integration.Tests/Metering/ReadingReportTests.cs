using System.Security.Claims;
using Elocaro.Application.Accounts;
using Elocaro.Application.Common;
using Elocaro.Application.Deadlines;
using Elocaro.Application.Files;
using Elocaro.Application.Leases;
using Elocaro.Application.Metering;
using Elocaro.Application.People;
using Elocaro.Application.Portal;
using Elocaro.Application.Properties;
using Elocaro.Domain.Communication;
using Elocaro.Domain.Metering;
using Elocaro.Domain.People;
using Elocaro.Infrastructure.Accounts;
using Elocaro.Infrastructure.Deadlines;
using Elocaro.Infrastructure.Metering;
using Elocaro.Infrastructure.Persistence;
using Elocaro.Integration.Tests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Integration.Tests.Metering;

public class ReadingReportTests(PostgresFixture postgres) : IAsyncLifetime
{
    private InfrastructureEnvironment environment = null!;
    private Guid property;
    private Guid meter;
    private ClaimsPrincipal tenant = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        environment = await InfrastructureEnvironment.CreateAsync(postgres);
        environment.Clock.SetUtcNow(new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero));
        await using var scope = environment.Services.CreateAsyncScope();
        var properties = scope.ServiceProvider.GetRequiredService<IPropertyService>();
        property = Validate(await properties.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct));
        var unit = Validate(await properties.CreateUnitAsync(property, new UnitInput { Name = "Wohnung 1" }, Ct));
        var person = Validate(await scope.ServiceProvider.GetRequiredService<IPersonService>().CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Test", Email = "anna@example.de" }, null, Ct));
        Validate(await scope.ServiceProvider.GetRequiredService<ILeaseService>().CreateAsync(new LeaseCreation { RentalUnitId = unit, Start = new DateOnly(2024, 1, 1), TenantIds = [person], BaseRent = 500m, People = 1 }, Ct));
        meter = Validate(await scope.ServiceProvider.GetRequiredService<IMeterService>().CreateAsync(property, new MeterCreation
        {
            Data = new MeterInput { Type = MeterType.ColdWater, Name = "Kaltwasser", Number = "KW-1", AssignmentId = unit },
            InstalledOn = new DateOnly(2026, 1, 1),
            InitialReading = 100m,
        }, Ct));
        tenant = await LinkedAccountAsync(person);
    }

    public async ValueTask DisposeAsync() => await environment.DisposeAsync();

    private static PortalReadingInput Input(decimal value, DateOnly? date = null, Guid? photo = null) => new() { Date = date ?? new DateOnly(2026, 12, 16), Value = value, PhotoFileId = photo };

    [Fact]
    public async Task The_tenant_sees_the_own_meters_and_a_report_waits_for_the_landlord()
    {
        var own = Assert.Single(await PortalAsync(p => p.MetersAsync(tenant, Ct)));
        Assert.Equal((100m, null), (own.LastValue, own.Pending));

        Validate(await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(130m), Ct)));

        Assert.Equal((130m, new DateOnly(2026, 12, 16)), Assert.Single(await PortalAsync(p => p.MetersAsync(tenant, Ct))).Pending);
        Assert.Equal(100m, (await WithDbAsync(db => db.Set<Meter>().Include(m => m.Readings).SingleAsync(Ct))).Readings.Max(r => r.Value));
        Assert.Equal(130m, Assert.Single(await ReportsAsync(r => r.OpenAsync(property, Ct))).Value);
    }

    [Fact]
    public async Task Implausible_values_and_foreign_meters_are_refused()
    {
        Assert.False((await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(90m), Ct))).Succeeded);
        Assert.False((await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(120m, new DateOnly(2026, 12, 20)), Ct))).Succeeded);
        Assert.False((await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(120m, new DateOnly(2026, 6, 1)), Ct))).Succeeded);
        var stranger = await LinkedAccountAsync(null);
        Assert.False((await PortalAsync(p => p.ReportReadingAsync(stranger, meter, Input(120m), Ct))).Succeeded);
        Assert.Empty(await PortalAsync(p => p.MetersAsync(stranger, Ct)));
        Assert.Empty(await ReportsAsync(r => r.OpenAsync(null, Ct)));
    }

    [Fact]
    public async Task A_new_report_replaces_the_open_one_and_accepting_records_the_reading()
    {
        Validate(await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(130m), Ct)));
        Validate(await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(135m), Ct)));
        var report = Assert.Single(await ReportsAsync(r => r.OpenAsync(null, Ct)));
        Assert.Equal(135m, report.Value);

        var accepted = await ReportsAsync(r => r.AcceptAsync(report.Id, false, Ct));
        Assert.True(accepted.Succeeded, string.Join(", ", accepted.Errors));

        Assert.Empty(await ReportsAsync(r => r.OpenAsync(null, Ct)));
        var stored = await WithDbAsync(db => db.Set<Meter>().Include(m => m.Readings).SingleAsync(Ct));
        Assert.Contains(stored.Readings, r => r.Value == 135m && r.Date == new DateOnly(2026, 12, 16));
        Assert.False((await ReportsAsync(r => r.AcceptAsync(report.Id, false, Ct))).Succeeded);
    }

    [Fact]
    public async Task A_rejected_report_records_nothing()
    {
        Validate(await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(130m), Ct)));
        var report = Assert.Single(await ReportsAsync(r => r.OpenAsync(null, Ct)));

        Validate(await ReportsAsync(r => r.RejectAsync(report.Id, "Foto fehlt", Ct)));

        Assert.Empty(await ReportsAsync(r => r.OpenAsync(null, Ct)));
        Assert.Single((await WithDbAsync(db => db.Set<Meter>().Include(m => m.Readings).SingleAsync(Ct))).Readings);
    }

    [Fact]
    public async Task Deleting_a_meter_closes_its_open_report_and_the_open_list_still_works()
    {
        Validate(await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(130m), Ct)));

        await using (var scope = environment.Services.CreateAsyncScope())
        {
            Validate(await scope.ServiceProvider.GetRequiredService<IMeterService>().DeleteAsync(meter, Ct));
        }

        Assert.Empty(await ReportsAsync(r => r.OpenAsync(property, Ct)));
        var stored = await WithDbAsync(db => db.Set<ReadingReport>().IgnoreQueryFilters().SingleAsync(Ct));
        Assert.Equal((ReadingReportStatus.Rejected, "Der Zähler wurde gelöscht."), (stored.Status, stored.DecisionNote));
    }

    [Fact]
    public async Task The_reminder_goes_out_once_a_year_from_the_15th_of_december_and_not_in_january()
    {
        Assert.Equal(1, await RemindAsync());
        Assert.Equal(0, await RemindAsync());
        environment.Clock.SetUtcNow(new DateTimeOffset(2027, 1, 10, 8, 0, 0, TimeSpan.Zero));
        Assert.Equal(0, await RemindAsync());

        var mail = Assert.Single(await WithDbAsync(db => db.Set<OutgoingMail>().Where(m => m.Template == "reading-reminder").ToListAsync(Ct)));
        Assert.Equal("anna@example.de", mail.To.Single());
        Assert.Contains("/portal/zaehler", mail.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_photo_of_the_meter_travels_with_the_report_into_the_reading()
    {
        Guid photo;
        await using (var scope = environment.Services.CreateAsyncScope())
        {
            photo = (await scope.ServiceProvider.GetRequiredService<IFileStore>().SaveAsync(new MemoryStream(TestFiles.Pdf("zaehler.pdf")), "zaehler.pdf", Ct)).Id;
        }

        Validate(await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(130m, photo: photo), Ct)));
        var report = Assert.Single(await ReportsAsync(r => r.OpenAsync(null, Ct)));
        Assert.Equal(photo, report.PhotoFileId);

        Assert.True((await ReportsAsync(r => r.AcceptAsync(report.Id, false, Ct))).Succeeded);
        var stored = await WithDbAsync(db => db.Set<Meter>().Include(m => m.Readings).SingleAsync(Ct));
        Assert.Equal(photo, stored.Readings.Single(r => r.Value == 130m).PhotoFileId);
    }

    [Fact]
    public async Task An_unusual_consumption_gives_the_tenant_a_hint_but_the_report_is_still_possible()
    {
        await using (var scope = environment.Services.CreateAsyncScope())
        {
            var recorded = await scope.ServiceProvider.GetRequiredService<IMeterService>().RecordReadingAsync(meter, new ReadingInput { Date = new DateOnly(2026, 6, 1), Value = 200m, Kind = ReadingType.Reading }, null, Ct);
            Assert.True(recorded.Succeeded);
        }

        Assert.Empty(await PortalAsync(p => p.ReadingHintsAsync(tenant, meter, Input(300m), Ct)));
        var hint = Assert.Single(await PortalAsync(p => p.ReadingHintsAsync(tenant, meter, Input(1000m), Ct)));
        Assert.StartsWith("Ungewöhnlicher Verbrauch", hint, StringComparison.Ordinal);
        Validate(await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(1000m), Ct)));

        var stranger = await LinkedAccountAsync(null);
        Assert.Empty(await PortalAsync(p => p.ReadingHintsAsync(stranger, meter, Input(1000m), Ct)));
    }

    [Fact]
    public async Task A_tenant_who_has_already_reported_gets_no_reminder()
    {
        Validate(await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(130m), Ct)));

        Assert.Equal(0, await RemindAsync());
        Assert.Empty(await WithDbAsync(db => db.Set<OutgoingMail>().Where(m => m.Template == "reading-reminder").ToListAsync(Ct)));
    }

    [Fact]
    public async Task The_reading_round_is_a_deadline_until_the_meter_has_a_reading_from_december()
    {
        var entries = await RoundDeadlinesAsync();
        var entry = Assert.Single(entries);
        Assert.Equal(new DateOnly(2026, 12, 31), entry.Due);
        Assert.Equal($"/verwaltung/objekte/{property}/zaehler", entry.Link);
        Assert.Empty(await RoundDeadlinesAsync(new DateOnly(2026, 11, 1)));

        Validate(await PortalAsync(p => p.ReportReadingAsync(tenant, meter, Input(130m), Ct)));
        Assert.True((await ReportsAsync(async r => await r.AcceptAsync((await r.OpenAsync(null, Ct)).Single().Id, false, Ct))).Succeeded);
        Assert.Empty(await RoundDeadlinesAsync());
    }

    private async Task<IReadOnlyList<DeadlineEntry>> RoundDeadlinesAsync(DateOnly? until = null)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        var source = scope.ServiceProvider.GetServices<IDeadlineSource>().OfType<ReadingRoundDeadlineSource>().Single();
        return await source.DeadlinesAsync(until ?? new DateOnly(2027, 1, 31), Ct);
    }

    private async Task<int> RemindAsync()
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReadingReminders>().SendAsync(Ct);
    }

    private async Task<T> PortalAsync<T>(Func<ITenantPortal, Task<T>> action)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ITenantPortal>());
    }

    private async Task<T> ReportsAsync<T>(Func<IReadingReports, Task<T>> action)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<IReadingReports>());
    }

    private async Task<T> WithDbAsync<T>(Func<ElocaroDbContext, Task<T>> action)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ElocaroDbContext>());
    }

    private async Task<ClaimsPrincipal> LinkedAccountAsync(Guid? personId)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = $"{Guid.NewGuid():N}@example.de", Email = $"{Guid.NewGuid():N}@example.de", DisplayName = "Anna Test" };
        Assert.True((await manager.CreateAsync(user)).Succeeded);
        Assert.True((await manager.AddToRoleAsync(user, Roles.Tenant)).Succeeded);
        if (personId is { } id)
        {
            var db = scope.ServiceProvider.GetRequiredService<ElocaroDbContext>();
            (await db.Set<Person>().SingleAsync(p => p.Id == id, Ct)).UserId = user.Id;
            await db.SaveChangesAsync(Ct);
        }

        return new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Role, Roles.Tenant)], "test"));
    }

    private static Guid Validate(Result result)
    {
        Assert.True(result.Succeeded, string.Join(", ", result.Errors));
        return result.Id!.Value;
    }
}
