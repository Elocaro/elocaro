using Elocaro.Application.Common;
using Elocaro.Application.Leases;
using Elocaro.Application.People;
using Elocaro.Application.Properties;
using Elocaro.Domain.Common;
using Elocaro.Domain.Leases;
using Elocaro.Infrastructure.Persistence;
using Elocaro.Integration.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Integration.Tests.Properties;

public class OccupancyPlanTests(PostgresFixture postgres) : IAsyncLifetime
{
    private InfrastructureEnvironment environment = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => environment = await InfrastructureEnvironment.CreateAsync(postgres);

    public async ValueTask DisposeAsync() => await environment.DisposeAsync();

    [Fact]
    public async Task The_plan_lists_leases_per_flat_and_room_clipped_to_the_year_and_leaves_vacancy_as_gaps()
    {
        var house = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct)));
        var flat = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateUnitAsync(house, new UnitInput { Name = "Wohnung 1" }, Ct)));
        var wg = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateUnitAsync(house, new UnitInput { Name = "WG" }, Ct)));
        var room1 = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = "Zimmer 1" }, Ct)));
        Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = "Zimmer 2" }, Ct)));
        var anna = Validate(await WithAsync<IPersonService, Result>(s => s.CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, Ct)));
        var ben = Validate(await WithAsync<IPersonService, Result>(s => s.CreateAsync(new PersonInput { FirstName = "Ben", LastName = "Meier" }, null, Ct)));
        Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = flat, Start = new DateOnly(2024, 6, 1), TenantIds = [anna], BaseRent = 500m, OperatingCostPrepayment = 100m }, Ct)));
        Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = room1, Start = new DateOnly(2026, 3, 1), FixedTermUntil = new DateOnly(2026, 8, 31), TenantIds = [ben], BaseRent = 300m }, Ct)));

        var plan = (await WithAsync<IOccupancyPlan, OccupancyPlan?>(s => s.GetAsync(house, Period.CalendarYear(2026), Ct)))!;

        Assert.Equal(["Wohnung 1", "Zimmer 1", "Zimmer 2"], plan.Rows.Select(r => r.Label));
        Assert.Equal([null, "WG", "WG"], plan.Rows.Select(r => r.Group));
        var annaBar = Assert.Single(plan.Rows[0].Bars);
        Assert.Equal((new Period(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)), new DateOnly(2024, 6, 1), true, 600m), (annaBar.Period, annaBar.LeaseStart, annaBar.Open, annaBar.Rent));
        var benBar = Assert.Single(plan.Rows[1].Bars);
        Assert.Equal((new Period(new DateOnly(2026, 3, 1), new DateOnly(2026, 8, 31)), false, "Ben Meier"), (benBar.Period, benBar.Open, benBar.Tenant));
        Assert.Empty(plan.Rows[2].Bars);
        Assert.Null(await WithAsync<IOccupancyPlan, OccupancyPlan?>(s => s.GetAsync(Guid.NewGuid(), Period.CalendarYear(2026), Ct)));
    }

    [Fact]
    public async Task Withdrawing_a_termination_does_not_take_back_a_further_room_let_since()
    {
        var house = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct)));
        var wg = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateUnitAsync(house, new UnitInput { Name = "WG" }, Ct)));
        var room1 = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = "Zimmer 1" }, Ct)));
        var room2 = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = "Zimmer 2" }, Ct)));
        var anna = Validate(await WithAsync<IPersonService, Result>(s => s.CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, Ct)));
        var ben = Validate(await WithAsync<IPersonService, Result>(s => s.CreateAsync(new PersonInput { FirstName = "Ben", LastName = "Meier" }, null, Ct)));
        var lease = Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = room1, AdditionalRoomIds = [room2], Start = new DateOnly(2026, 1, 1), TenantIds = [anna], BaseRent = 500m }, Ct)));
        Validate(await WithAsync<ILeaseService, Result>(s => s.MoveOutAsync(lease, new MoveOutInput { End = new DateOnly(2026, 6, 30) }, Ct)));
        Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = room2, Start = new DateOnly(2026, 7, 1), TenantIds = [ben], BaseRent = 300m }, Ct)));

        var withdrawn = await WithAsync<ILeaseService, Result>(s => s.RevokeTerminationAsync(lease, Ct));
        var later = await WithAsync<ILeaseService, Result>(s => s.MoveOutAsync(lease, new MoveOutInput { End = new DateOnly(2026, 7, 31) }, Ct));

        Assert.Contains("schon vermietet", Assert.Single(withdrawn.Errors), StringComparison.Ordinal);
        Assert.Contains("schon vermietet", Assert.Single(later.Errors), StringComparison.Ordinal);
        Validate(await WithAsync<ILeaseService, Result>(s => s.MoveOutAsync(lease, new MoveOutInput { End = new DateOnly(2026, 5, 31) }, Ct))); // earlier is no problem
    }

    [Fact]
    public async Task One_lease_can_cover_several_rooms_and_a_room_cannot_be_rented_twice()
    {
        var house = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct)));
        var wg = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateUnitAsync(house, new UnitInput { Name = "WG" }, Ct)));
        var room1 = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = "Zimmer 1" }, Ct)));
        var room2 = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = "Zimmer 2" }, Ct)));
        var room3 = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = "Zimmer 3" }, Ct)));
        var anna = Validate(await WithAsync<IPersonService, Result>(s => s.CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, Ct)));
        var ben = Validate(await WithAsync<IPersonService, Result>(s => s.CreateAsync(new PersonInput { FirstName = "Ben", LastName = "Meier" }, null, Ct)));
        var lease = Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = room1, AdditionalRoomIds = [room2], Start = new DateOnly(2026, 1, 1), TenantIds = [anna], BaseRent = 500m }, Ct)));

        var other = await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = room2, Start = new DateOnly(2026, 6, 1), TenantIds = [ben], BaseRent = 300m }, Ct));
        Assert.False(other.Succeeded);
        Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = room3, Start = new DateOnly(2026, 6, 1), TenantIds = [ben], BaseRent = 300m }, Ct)));

        var plan = (await WithAsync<IOccupancyPlan, OccupancyPlan?>(s => s.GetAsync(house, Period.CalendarYear(2026), Ct)))!;
        Assert.Equal(["Anna Schmidt", "Anna Schmidt", "Ben Meier"], plan.Rows.Select(r => Assert.Single(r.Bars).Tenant));

        var occupancy = await WithAsync<IOccupancyLookup, IReadOnlyDictionary<Guid, Occupancy>>(s => s.AtAsync([room1, room2, room3], new DateOnly(2026, 7, 1), Ct));
        Assert.Equal(lease, occupancy[room2].LeaseId);
        Assert.Equal(lease, occupancy[room1].LeaseId);

        Validate(await WithAsync<ILeaseService, Result>(s => s.RemoveRoomAsync(lease, room2, Ct)));
        var details = (await WithAsync<ILeaseService, LeaseDetails?>(s => s.GetAsync(lease, Ct)))!;
        Assert.Equal(["Zimmer 1"], details.Rooms!.Select(r => r.Name));
    }

    [Fact]
    public async Task The_database_stops_two_users_who_let_the_same_further_room_at_the_same_time()
    {
        var house = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct)));
        var wg = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateUnitAsync(house, new UnitInput { Name = "WG" }, Ct)));
        var rooms = new List<Guid>();
        foreach (var name in new[] { "Zimmer 1", "Zimmer 2", "Zimmer 3" })
        {
            rooms.Add(Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = name }, Ct))));
        }

        var anna = Validate(await WithAsync<IPersonService, Result>(s => s.CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, Ct)));
        var first = Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = rooms[0], Start = new DateOnly(2026, 1, 1), TenantIds = [anna], BaseRent = 500m }, Ct)));
        var second = Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = rooms[1], Start = new DateOnly(2026, 1, 1), TenantIds = [anna], BaseRent = 500m }, Ct)));

        // Past the check of the service, as when both have checked before either has saved.
        await using var one = environment.Services.CreateAsyncScope();
        await using var two = environment.Services.CreateAsyncScope();
        var db1 = one.ServiceProvider.GetRequiredService<ElocaroDbContext>();
        var db2 = two.ServiceProvider.GetRequiredService<ElocaroDbContext>();
        await using var transaction = await db1.Database.BeginTransactionAsync(Ct);
        (await db1.Set<Lease>().Include(l => l.ExtraRooms).SingleAsync(l => l.Id == first, Ct)).AddRoom(rooms[2]);
        await db1.SaveChangesAsync(Ct);
        await db1.Database.ExecuteSqlRawAsync("SET CONSTRAINTS ALL IMMEDIATE", Ct); // checked and locked, not committed yet
        (await db2.Set<Lease>().Include(l => l.ExtraRooms).SingleAsync(l => l.Id == second, Ct)).AddRoom(rooms[2]);
        var waiting = db2.SaveChangesAsync(Ct);
        await Task.Delay(300, Ct);
        Assert.False(waiting.IsCompleted);
        await transaction.CommitAsync(Ct);

        var errors = await Assert.ThrowsAnyAsync<Exception>(() => waiting);
        Assert.True(DatabaseErrors.IsOverlap(errors), errors.ToString());

        // As first room of a new lease, and by a longer term of an older one.
        await using var three = environment.Services.CreateAsyncScope();
        var db3 = three.ServiceProvider.GetRequiredService<ElocaroDbContext>();
        db3.Add(new Lease(rooms[2], wg, rooms[2], new DateOnly(2026, 6, 1), null));
        Assert.True(DatabaseErrors.IsOverlap(await Assert.ThrowsAnyAsync<Exception>(() => db3.SaveChangesAsync(Ct))));

        db3.ChangeTracker.Clear();
        var earlier = new Lease(rooms[2], wg, rooms[2], new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));
        db3.Add(earlier);
        await db3.SaveChangesAsync(Ct);
        earlier.CorrectTerm(new DateOnly(2025, 1, 1), new DateOnly(2026, 1, 31));
        Assert.True(DatabaseErrors.IsOverlap(await Assert.ThrowsAnyAsync<Exception>(() => db3.SaveChangesAsync(Ct))));
    }

    [Fact]
    public async Task A_room_that_is_only_an_additional_room_of_a_lease_cannot_be_deleted()
    {
        var house = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct)));
        var wg = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateUnitAsync(house, new UnitInput { Name = "WG" }, Ct)));
        var room1 = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = "Zimmer 1" }, Ct)));
        var room2 = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(wg, new RoomInput { Name = "Zimmer 2" }, Ct)));
        var anna = Validate(await WithAsync<IPersonService, Result>(s => s.CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, Ct)));
        Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = room1, AdditionalRoomIds = [room2], Start = new DateOnly(2026, 1, 1), TenantIds = [anna], BaseRent = 500m }, Ct)));

        var result = await WithAsync<IPropertyService, Result>(s => s.DeleteRoomAsync(room2, Ct));

        Assert.False(result.Succeeded);
        Assert.Contains("Mietverträge", string.Join(' ', result.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rooms_can_be_added_after_the_whole_flat_lease_ended_but_not_while_it_runs()
    {
        var house = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct)));
        var ended = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateUnitAsync(house, new UnitInput { Name = "Wohnung 1" }, Ct)));
        var running = Validate(await WithAsync<IPropertyService, Result>(s => s.CreateUnitAsync(house, new UnitInput { Name = "Wohnung 2" }, Ct)));
        var anna = Validate(await WithAsync<IPersonService, Result>(s => s.CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, Ct)));
        Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = ended, Start = new DateOnly(2015, 1, 1), FixedTermUntil = new DateOnly(2016, 12, 31), TenantIds = [anna], BaseRent = 500m }, Ct)));
        Validate(await WithAsync<ILeaseService, Result>(s => s.CreateAsync(new LeaseCreation { RentalUnitId = running, Start = new DateOnly(2015, 1, 1), TenantIds = [anna], BaseRent = 500m }, Ct)));

        Validate(await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(ended, new RoomInput { Name = "Zimmer 1" }, Ct)));
        var blocked = await WithAsync<IPropertyService, Result>(s => s.CreateRoomAsync(running, new RoomInput { Name = "Zimmer 1" }, Ct));

        Assert.False(blocked.Succeeded);
        var message = string.Join(' ', blocked.Errors);
        Assert.Contains("Anna Schmidt", message, StringComparison.Ordinal);
        Assert.Contains("seit 01.01.2015", message, StringComparison.Ordinal);
    }

    private static Guid Validate(Result result)
    {
        Assert.True(result.Succeeded, string.Join(", ", result.Errors));
        return result.Id!.Value;
    }

    private async Task<T> WithAsync<TService, T>(Func<TService, Task<T>> action)
        where TService : notnull
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }
}
