using System.Security.Claims;
using Elocaro.Application.Accounts;
using Elocaro.Application.Admin;
using Elocaro.Application.Common;
using Elocaro.Application.Statements;
using Elocaro.Application.Todos;
using Elocaro.Domain.Common;
using Elocaro.Domain.Leases;
using Elocaro.Domain.Properties;
using Elocaro.Domain.Statements;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Statements;

/// <summary>
/// Dashboard: reminder to create the operating cost statement from October of the following year, warnings 6, 4 and 2 weeks
/// before the deadline under § 556 para. 3 BGB (31 December) and a note once it has passed.
/// </summary>
[Module(AppModule.OperatingCosts)]
internal sealed class StatementDeadlineTodos(ElocaroDbContext db, TimeProvider clock) : ITodoSource
{
    public async Task<IReadOnlyList<TodoItem>> TodosAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.IsInRole(Roles.Admin) && !user.HasClaim(Permissions.ClaimType, nameof(AccessRight.Finance)))
        {
            return [];
        }

        var today = GermanTime.Today(clock.GetUtcNow());
        var properties = await db.Set<Property>().AsNoTracking().OrderBy(p => p.Name).Select(p => new { p.Id, p.Name }).ToListAsync(cancellationToken);
        var released = (await db.Set<BillingStatement>().AsNoTracking()
            .Select(s => new { s.PropertyId, s.BillingPeriod.From, s.BillingPeriod.To }).ToListAsync(cancellationToken))
            .ToLookup(s => s.PropertyId, s => new Period(s.From, s.To));

        var dismissed = (await db.Set<StatementReminderDismissal>().AsNoTracking().Select(d => new { d.PropertyId, d.Year }).ToListAsync(cancellationToken))
            .Select(d => (d.PropertyId, d.Year)).ToHashSet();

        var billed = (await db.Set<Lease>().AsNoTracking()
            .Where(v => v.BillingType == BillingType.Prepayment)
            .Join(db.Set<Unit>(), v => v.UnitId, u => u.Id, (v, u) => new { u.PropertyId, v.Term.From, v.Term.To })
            .ToListAsync(cancellationToken))
            .ToLookup(v => v.PropertyId, v => new Period(v.From, v.To));

        var todos = new List<TodoItem>();
        foreach (var property in properties)
        {
            var periods = released[property.Id].ToList();
            // The periods that ended up to two years ago; the older one only matters if nothing was billed for it.
            foreach (var endYear in new[] { today.Year, today.Year - 1, today.Year - 2 })
            {
                var period = BillingCycle.EndingIn(periods, endYear);
                if (StatementDeadline.StateOn(period, today) is not { } state || BillingCycle.IsBilled(periods, period)
                    || dismissed.Contains((property.Id, period.From.Year)) || !billed[property.Id].Any(term => term.Overlaps(period)))
                {
                    continue;
                }

                var label = BillingCycle.Label(period);
                var title = state.Level == DeadlineLevel.Expired
                    ? $"Frist für die Abrechnung {label} verstrichen: {property.Name}"
                    : $"Abrechnung {label} erstellen: {property.Name}";
                var details = state.Level == DeadlineLevel.Expired
                    ? $"Die Frist nach § 556 Abs. 3 BGB endete am {state.Deadline:dd.MM.yyyy}; Nachforderungen sind ausgeschlossen, Guthaben müssen erstattet werden."
                    : $"Noch {state.Days} Tage bis zum {state.Deadline:dd.MM.yyyy} (§ 556 Abs. 3 BGB).";
                todos.Add(new TodoItem(
                    "Abrechnung",
                    title,
                    StatementLinks.Wizard(property.Id, period),
                    state.Level >= DeadlineLevel.Warning ? Urgency.Urgent : state.Level == DeadlineLevel.Notice ? Urgency.Soon : Urgency.Info,
                    details,
                    state.Deadline));
            }
        }

        return todos;
    }
}
