using Elocaro.Application.Bank;
using Elocaro.Application.Common;
using Elocaro.Domain.Bank;
using Elocaro.Domain.Bank.Matching;
using Elocaro.Domain.Common;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Properties;
using Elocaro.Domain.Receipts;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Bank;

internal sealed class MatchRules(ElocaroDbContext db) : IMatchRules
{
    public async Task<IReadOnlyList<MatchRuleRow>> ListAsync(CancellationToken cancellationToken = default)
    {
        var rules = await db.Set<MatchRule>().AsNoTracking().OrderBy(r => r.Priority).ThenBy(r => r.CreatedAt).ToListAsync(cancellationToken);
        var properties = await db.Set<Property>().AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.Name, cancellationToken);
        return rules.Select(r => new MatchRuleRow(r.Id, r.Name, r.Priority, Condition(r), Target(r, properties), r.Action)).ToList();
    }

    public async Task<MatchRuleInput?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var rule = await db.Set<MatchRule>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        return rule is null ? null : new MatchRuleInput
        {
            Name = rule.Name,
            Priority = rule.Priority,
            Direction = rule.Direction,
            CounterpartyIban = rule.CounterpartyIban,
            CounterpartyContains = rule.CounterpartyContains,
            PurposeContains = rule.PurposeContains,
            Action = rule.Action,
            CostType = rule.CostType,
            PropertyId = rule.PropertyId,
            UnitId = rule.UnitId,
            Allocable = rule.Allocable,
            LeaseId = rule.LeaseId,
        };
    }

    public async Task<MatchRuleDraft?> DraftAsync(Guid transactionId, CancellationToken cancellationToken = default)
    {
        var transaction = await db.Set<Transaction>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == transactionId, cancellationToken);
        if (transaction is null)
        {
            return null;
        }

        var income = transaction.Amount > 0;
        var iban = Iban.IsValid(transaction.CounterpartyIban) ? transaction.CounterpartyIban : null;
        var name = TrimToNull(transaction.CounterpartyName);
        var rule = new MatchRuleInput
        {
            Name = name is null ? "" : $"Regel für {name}"[..Math.Min(100, name.Length + 10)],
            Direction = income ? RuleDirection.Income : RuleDirection.Expense,
            // The IBAN is unambiguous; the name is spelled differently from booking to booking and only stands in for a missing IBAN.
            CounterpartyIban = iban,
            CounterpartyContains = iban is null ? name : null,
            Action = transaction.Status == TransactionStatus.Ignored ? RuleAction.Ignore : income ? RuleAction.Lease : RuleAction.Expense,
        };

        // Only a transaction with one target says what the next one is; a payment of a recorded receipt must not become new costs every time.
        var parts = await db.Set<TransactionAssignment>().AsNoTracking().Where(a => a.TransactionId == transactionId).Take(2).ToListAsync(cancellationToken);
        var part = parts.Count == 1 ? parts[0] : null;
        if (!income && part is { ReceiptCreated: true, CostItemId: { } itemId })
        {
            var item = await db.Set<CostItem>().AsNoTracking().SingleAsync(c => c.Id == itemId, cancellationToken);
            rule.CostType = item.CostType;
            rule.PropertyId = item.PropertyId;
            rule.UnitId = item.UnitId;
            rule.Allocable = item.Allocable == CostTypes.Find(item.CostType)?.Allocable ? null : item.Allocable;
        }
        else if (income && part?.PaymentId is { } paymentId)
        {
            rule.LeaseId = await db.Set<Payment>().Where(p => p.Id == paymentId).Select(p => (Guid?)p.LeaseId).SingleAsync(cancellationToken);
        }

        var worthwhile = rule.Name.Length > 0 && (rule.CostType is not null || rule.LeaseId is not null);
        if (worthwhile)
        {
            var input = new MatchInput(transaction.BookingDate, transaction.Amount, transaction.CounterpartyName, transaction.CounterpartyIban, transaction.Purpose, null);
            worthwhile = !(await db.Set<MatchRule>().AsNoTracking().ToListAsync(cancellationToken)).Any(r => r.Matches(input));
        }

        return new MatchRuleDraft(rule, worthwhile);
    }

    public Task<Result> SaveAsync(Guid? id, MatchRuleInput data, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(data);
            var rule = id is { } existing
                ? await db.Set<MatchRule>().SingleOrDefaultAsync(r => r.Id == existing, cancellationToken) ?? throw new NotFoundException()
                : new MatchRule(data.Name, data.Action);
            rule.Name = data.Name.Trim();
            rule.Priority = data.Priority;
            rule.Direction = data.Direction;
            rule.SetCounterpartyIban(data.CounterpartyIban);
            rule.CounterpartyContains = TrimToNull(data.CounterpartyContains);
            rule.PurposeContains = TrimToNull(data.PurposeContains);
            rule.Action = data.Action;
            rule.CostType = TrimToNull(data.CostType);
            rule.PropertyId = data.PropertyId;
            rule.UnitId = data.UnitId;
            rule.Allocable = data.Allocable;
            rule.LeaseId = data.LeaseId;
            rule.Validate();

            if (rule.PropertyId is { } property && !await db.Set<Property>().AnyAsync(o => o.Id == property, cancellationToken))
            {
                throw new RuleViolationException("Das Objekt wurde nicht gefunden.");
            }

            if (rule.UnitId is { } unit && !await db.Set<Unit>().AnyAsync(e => e.Id == unit && (rule.PropertyId == null || e.PropertyId == rule.PropertyId), cancellationToken))
            {
                throw new RuleViolationException("Die Einheit gehört nicht zum gewählten Objekt.");
            }

            if (rule.LeaseId is { } lease && !await db.Set<Domain.Leases.Lease>().AnyAsync(v => v.Id == lease, cancellationToken))
            {
                throw new RuleViolationException("Das Mietverhältnis wurde nicht gefunden.");
            }

            if (id is null)
            {
                db.Add(rule);
            }

            await db.SaveChangesAsync(cancellationToken);
            return rule.Id;
        });

    public Task<Result> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var rule = await db.Set<MatchRule>().SingleOrDefaultAsync(r => r.Id == id, cancellationToken) ?? throw new NotFoundException();
            db.Remove(rule);
            await db.SaveChangesAsync(cancellationToken);
            return id;
        });

    public async Task<int?> CountMatchesAsync(MatchRuleInput data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        var rule = new MatchRule("Vorschau", data.Action)
        {
            Direction = data.Direction,
            CounterpartyContains = TrimToNull(data.CounterpartyContains),
            PurposeContains = TrimToNull(data.PurposeContains),
        };
        try
        {
            rule.SetCounterpartyIban(data.CounterpartyIban);
        }
        catch (RuleViolationException)
        {
            return null;
        }

        if (rule.CounterpartyIban is null && rule.CounterpartyContains is null && rule.PurposeContains is null)
        {
            return null;
        }

        var transactions = await db.Set<Transaction>().AsNoTracking()
            .Select(t => new MatchInput(t.BookingDate, t.Amount, t.CounterpartyName, t.CounterpartyIban, t.Purpose, null))
            .ToListAsync(cancellationToken);
        return transactions.Count(rule.Matches);
    }

    private static string Condition(MatchRule r)
    {
        var parts = new List<string>();
        if (r.Direction != RuleDirection.Any)
        {
            parts.Add(r.Direction == RuleDirection.Income ? "Eingang" : "Ausgabe");
        }

        if (r.CounterpartyIban is not null)
        {
            parts.Add($"Gegen-IBAN {Iban.Format(r.CounterpartyIban)}");
        }

        if (r.CounterpartyContains is not null)
        {
            parts.Add($"Name enthält „{r.CounterpartyContains}“");
        }

        if (r.PurposeContains is not null)
        {
            parts.Add($"Zweck enthält „{r.PurposeContains}“");
        }

        return string.Join(", ", parts);
    }

    private static string Target(MatchRule r, Dictionary<Guid, string> properties) => r.Action switch
    {
        RuleAction.Ignore => "Ignorieren (privat)",
        RuleAction.Lease => "Miete eines Mietverhältnisses",
        _ => $"{CostTypes.Find(r.CostType ?? "")?.Name ?? r.CostType}{(r.PropertyId is { } p ? ", " + properties.GetValueOrDefault(p, "?") : "")}",
    };

    private static string? TrimToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
