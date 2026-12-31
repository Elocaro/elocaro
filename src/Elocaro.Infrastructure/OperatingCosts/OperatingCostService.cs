using Elocaro.Application.OperatingCosts;
using Elocaro.Domain.Common;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Heating;
using Elocaro.Domain.Leases;
using Elocaro.Domain.Metering;
using Elocaro.Domain.OperatingCosts;
using Elocaro.Domain.People;
using Elocaro.Domain.Properties;
using Elocaro.Domain.Receipts;
using Elocaro.Infrastructure.Finance;
using Elocaro.Infrastructure.Heating;
using Elocaro.Infrastructure.Leases;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.OperatingCosts;

/// <summary>
/// Assembles the input of the calculation core from the database (units with areas and rooms, leases with persons and
/// actually paid prepayments from the tenant account, cost items with receipts, keys, meters) and runs it. Saves nothing.
/// </summary>
internal sealed class OperatingCostService(ElocaroDbContext db) : IOperatingCosts
{
    private static readonly RentComponentType[] PrepaymentComponents =
    [
        RentComponentType.OperatingCostPrepayment,
        RentComponentType.HeatingCostPrepayment,
        RentComponentType.OperatingCostFlatRate,
    ];

    public Task<OperatingCostPreview?> PreviewAsync(Guid propertyId, int year, CancellationToken cancellationToken = default) =>
        PreviewAsync(propertyId, Period.CalendarYear(year), cancellationToken);

    public async Task<OperatingCostPreview?> PreviewAsync(Guid propertyId, Period billingPeriod, CancellationToken cancellationToken = default)
    {
        var end = billingPeriod.To ?? throw new RuleViolationException("Der Abrechnungszeitraum braucht ein Ende.");
        var start = billingPeriod.From;
        var property = await db.Set<Property>().AsNoTracking()
            .Include(o => o.Units).ThenInclude(e => e.Areas)
            .Include(o => o.Units).ThenInclude(e => e.Room).ThenInclude(z => z.Areas)
            .AsSplitQuery()
            .SingleOrDefaultAsync(o => o.Id == propertyId, cancellationToken);
        if (property is null)
        {
            return null;
        }

        var units = property.Units.Where(e => e.Type is UnitType.Apartment or UnitType.Commercial).OrderBy(e => e.Order).ToList();
        var unitIds = units.Select(e => e.Id).ToList();
        var leases = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties).Include(v => v.People).Include(v => v.ExtraRooms)
            .Where(v => unitIds.Contains(v.UnitId) && v.Term.From <= end && (v.Term.To == null || v.Term.To >= start))
            .AsSplitQuery()
            .ToListAsync(cancellationToken);

        var settings = await FinanceSettingsService.GetOrCreateAsync(db, cancellationToken);
        var descriptions = await LeaseDescriptions.OfAsync(db, leases, cancellationToken);
        var leaseIds = leases.Select(v => v.Id).ToList();
        var charges = (await db.Set<Charge>().AsNoTracking().Where(s => leaseIds.Contains(s.LeaseId)).ToListAsync(cancellationToken)).ToLookup(s => s.LeaseId);
        var payments = (await db.Set<Payment>().AsNoTracking().Where(z => leaseIds.Contains(z.LeaseId)).ToListAsync(cancellationToken)).ToLookup(z => z.LeaseId);

        var billingLeases = new List<BillingLease>();
        foreach (var lease in leases.OrderBy(v => v.Term.From).ThenBy(v => v.Id))
        {
            var allocation = TenantAccounts.Allocate([.. charges[lease.Id]], [.. payments[lease.Id]], settings.Allocation);
            // The settlement of open prepayments from an earlier statement is no payment: the statement must still treat that part as unpaid.
            var settlementIds = charges[lease.Id].Where(s => s.Kind == ChargeType.PrepaymentSettlement).Select(s => s.Id).ToHashSet();
            var prepayments = charges[lease.Id]
                .Where(s => s.Kind == ChargeType.Rent && s.Component is { } component && PrepaymentComponents.Contains(component)
                    && s.ServiceMonth is { } month && Period.Month(month.Year, month.Month).Overlaps(billingPeriod))
                .OrderBy(s => s.ServiceMonth).ThenBy(s => s.Component)
                .Select(s => new PrepaymentMonth(s.ServiceMonth!.Value, s.Component!.Value, s.Amount, allocation.Settled(s.Id) - allocation.Shares.Where(a => a.ClaimId == s.Id && settlementIds.Contains(a.CreditId)).Sum(a => a.Amount)))
                .ToList();
            billingLeases.Add(new BillingLease(
                lease.Id,
                descriptions[lease.Id].Tenant,
                lease.UnitId,
                lease.RoomId,
                lease.Term,
                [.. lease.People.Select(p => new PersonsState(p.Validity, p.Count))],
                lease.ReceivesOperatingCostStatement,
                lease.ExcludedCostTypes.ToHashSet(StringComparer.Ordinal),
                prepayments,
                lease.ReceivesHeatingCostStatement,
                [.. lease.ExtraRooms.Select(r => r.RoomId)]));
        }

        var rules = await db.Set<CostAllocationRule>().AsNoTracking().Include(r => r.Shares)
            .Where(r => r.PropertyId == propertyId).ToListAsync(cancellationToken);
        var meters = await db.Set<Meter>().AsNoTracking().Include(z => z.Readings).Include(z => z.Terms).Where(z => z.PropertyId == propertyId).ToListAsync(cancellationToken);

        var source = new MeterConsumptionSource(meters);
        var heating = HeatingSettings.For(await db.Set<HeatingSettings>().AsNoTracking().Where(h => h.PropertyId == propertyId).ToListAsync(cancellationToken), billingPeriod)
            ?? new HeatingSettings(propertyId);
        var (receiptCosts, statementReceipts) = await CostsAsync(propertyId, billingPeriod, cancellationToken);
        var contracts = await db.Set<SupplyContract>().AsNoTracking().Include(c => c.Tariffs).Where(c => c.PropertyId == propertyId).AsSplitQuery().ToListAsync(cancellationToken);
        var supply = SupplyCostDerivation.Apply(contracts, receiptCosts, statementReceipts, source, billingPeriod, heating.KwhPerUnitFor(billingPeriod), heating, [.. units.Select(u => (u.Id, u.Name))]);
        var input = new BillingInput(
            billingPeriod,
            [.. units.Select(ToBillingUnit)],
            billingLeases,
            supply.Costs,
            [.. rules.Select(r => r.ToBillingRule())],
            source);

        var hints = new List<string>(supply.Hints);
        if (billingLeases.Any(v => v.ReceivesStatement) && (settings.AccountingStart is not { } accountingStart || accountingStart > start))
        {
            hints.Add(settings.AccountingStart is { } from
                ? $"Die Buchhaltung beginnt erst im {from:MM/yyyy}: Vorauszahlungen davor sind im Mieterkonto nicht erfasst und fehlen in der Vorschau."
                : "Es ist kein Buchhaltungsbeginn festgelegt: Das Mieterkonto enthält keine Vorauszahlungen, die Vorschau rechnet ohne.");
        }

        if (heating.Fuel == HeatingFuel.Gas && heating.FuelKwhPerUnit is { } fixedValue && heating.EnergyYears.All(e => e.Year != billingPeriod.To!.Value.Year))
        {
            hints.Add($"Gas: Für {billingPeriod.To!.Value.Year} sind Brennwert und Zustandszahl nicht hinterlegt, es gilt der feste Energieinhalt von {fixedValue:0.####} kWh je m³ (Heizungseinstellungen). Die Jahresrechnung des Versorgers nennt beide Werte.");
        }

        DegreeDayTable? degreeDays = null;
        if (heating.DegreeDayStationId is { } stationId)
        {
            var values = await db.Set<DegreeDayValue>().AsNoTracking().Where(v => v.StationId == stationId).ToListAsync(cancellationToken);
            degreeDays = DegreeDayStationTable.Build(values, billingPeriod);
        }

        return new OperatingCostPreview(
            property.Id,
            property.Name,
            OperatingCostCalculator.Calculate(input, [new HeatingCostCalculator(BuildHeatingParameters(heating, meters, source, billingPeriod, degreeDays))]),
            hints,
            supply.Checks);
    }

    /// <summary>Settings of the property plus the measured values of the heat meter in the hot water circuit and the oil tank stock.</summary>
    private static HeatingParameters BuildHeatingParameters(HeatingSettings settings, IReadOnlyList<Meter> meters, MeterConsumptionSource source, Period period, DegreeDayTable? degreeDays)
    {
        OilStock? oil = null;
        if (settings.Fuel == HeatingFuel.Oil)
        {
            var tank = settings.OilTankMeterId is { } tankId ? meters.FirstOrDefault(m => m.Id == tankId) : null;
            if (tank is null)
            {
                oil = new OilStock(null, null, "Für das Heizöl ist in den Heizungseinstellungen kein Tankzähler gewählt (Bestand zu Beginn und Ende des Zeitraums).");
            }
            else
            {
                var opening = OilStockAt(tank, period.From.AddDays(-1));
                var closing = OilStockAt(tank, period.To!.Value);
                var missing = (opening is null ? $"zum {period.From.AddDays(-1):dd.MM.yyyy}" : null) ?? (closing is null ? $"zum {period.To:dd.MM.yyyy}" : null);
                oil = new OilStock(
                    opening?.Value,
                    closing?.Value,
                    missing is null ? null : $"Für den Tankzähler {tank.Number} fehlt der Bestand {missing} (Ablesung erfassen). Ersatzweise werden die gelieferten Mengen als Verbrauch angesetzt.");
            }
        }

        return new HeatingParameters
        {
            ConsumptionPercent = settings.ConsumptionPercent,
            Fuel = settings.Fuel,
            JointPlant = settings.JointPlant,
            HotWaterHeat = settings.HotWaterHeatMeterId is { } meter ? source.MeterQuantity(meter, period) : null,
            SplitBasis = settings.SplitBasis,
            HeatingHeat = settings.SplitBasis == HotWaterSplitBasis.MeterSum ? source.AssignedQuantity(MeterType.Heat, period) : null,
            HotWaterFormulaFactor = settings.HotWaterFormulaFactor,
            HotWaterTemperature = settings.HotWaterTemperature,
            FuelKwhPerUnit = settings.KwhPerUnitFor(period),
            DegreeDays = degreeDays,
            Oil = oil,
            OilValuation = settings.OilValuation,
            OilOpeningPricePerLiter = settings.OilOpeningPricePerLiter,
            ApplyCarbonCosts = settings.ApplyCarbonCosts,
            CarbonSpecialCase = settings.CarbonSpecialCase,
        };
    }

    /// <summary>
    /// The stock on a day. Between two readings it is interpolated only while it falls: if it rises, oil was delivered in between and
    /// a straight line would show a stock that was never there, so the reading counts as missing.
    /// </summary>
    private static ReadingOnDay? OilStockAt(Meter tank, DateOnly day)
    {
        var stock = ConsumptionCalculator.ReadingAt(tank.Readings, day);
        var next = tank.Readings.Where(r => r.Date > day).MinBy(r => r.Date);
        return stock is { Interpolated: true } && next is not null && next.Value > stock.Value ? null : stock;
    }

    private static BillingUnit ToBillingUnit(Unit unit) =>
        new(
            unit.Id,
            unit.Name,
            [.. unit.Areas.Select(a => new AreaState(a.Validity, a.LivingArea, a.HeatedArea))],
            [.. unit.Room.OrderBy(z => z.Order).Select(z => new BillingRoom(z.Id, z.Name, [.. z.Areas.Select(a => new RoomAreaState(a.Validity, a.AllocationArea))]))],
            unit.SharedFlatBilling,
            unit.SelfPaidCostTypes.ToHashSet(StringComparer.Ordinal));

    private async Task<(List<BillingCost> Costs, HashSet<Guid> StatementReceipts)> CostsAsync(Guid propertyId, Period billingPeriod, CancellationToken cancellationToken)
    {
        var end = billingPeriod.To!.Value;
        var items = await db.Set<CostItem>().AsNoTracking()
            .Where(p => p.PropertyId == propertyId && p.BillingPeriod.From <= end && p.BillingPeriod.To >= billingPeriod.From)
            .ToListAsync(cancellationToken);
        var receiptIds = items.Select(p => p.ReceiptId).Distinct().ToList();
        var receipts = await db.Set<Receipt>().AsNoTracking().Where(b => receiptIds.Contains(b.Id)).ToDictionaryAsync(b => b.Id, cancellationToken);
        var supplierIds = receipts.Values.Select(b => b.SupplierId).OfType<Guid>().Distinct().ToList();
        var suppliers = await db.Set<Person>().AsNoTracking().Where(p => supplierIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.DisplayName, cancellationToken);
        var subtypes = await db.Set<CostSubtype>().AsNoTracking().IgnoreQueryFilters().ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);

        var statements = receipts.Values.Where(b => b.SupplierStatement).Select(b => b.Id).ToHashSet();
        return ([.. items.OrderBy(p => p.BillingPeriod.From).ThenBy(p => p.Id).Select(p =>
        {
            var receipt = receipts[p.ReceiptId];
            var supplier = receipt.SupplierId is { } id ? suppliers.GetValueOrDefault(id) : receipt.SupplierName;
            var description = string.Join(", ", new[] { supplier ?? receipt.SupplierName, receipt.InvoiceNumber is { } number ? $"Rechnung {number}" : $"Rechnung vom {receipt.InvoiceDate:dd.MM.yyyy}" }.Where(t => !string.IsNullOrWhiteSpace(t)));
            return new BillingCost(
                p.Id,
                p.CostType,
                description,
                p.Amount,
                p.BillingPeriod,
                p.Allocable,
                p.UnitId,
                p.Section35a,
                p.LaborCosts,
                p.SubtypeId is { } subtype ? subtypes.GetValueOrDefault(subtype) : null,
                p.HeatingKind,
                p.ReceiptId,
                receipt.FuelQuantity,
                receipt.FuelUnit,
                receipt.Co2Kg);
        })], statements);
    }
}
