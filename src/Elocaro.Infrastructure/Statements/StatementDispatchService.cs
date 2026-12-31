using Elocaro.Application.Common;
using Elocaro.Application.Communication;
using Elocaro.Application.Documents;
using Elocaro.Application.Files;
using Elocaro.Application.Finance;
using Elocaro.Application.Leases;
using Elocaro.Application.Statements;
using Elocaro.Domain.Admin;
using Elocaro.Domain.Common;
using Elocaro.Domain.Communication;
using Elocaro.Domain.Documents;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Leases;
using Elocaro.Domain.Metering;
using Elocaro.Domain.OperatingCosts;
using Elocaro.Domain.People;
using Elocaro.Domain.Receipts;
using Elocaro.Domain.Statements;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Leases;
using Elocaro.Infrastructure.OperatingCosts;
using Elocaro.Infrastructure.Persistence;
using Elocaro.Infrastructure.Properties;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Writer;

namespace Elocaro.Infrastructure.Statements;

/// <summary>
/// Letter, booking and delivery of a released statement per tenancy. Rendering and sending follow the dunning: the letter is stored
/// immutably in the file store and shared in the document library (portal), the mail is the proof of dispatch.
/// </summary>
internal sealed class StatementDispatchService(
    ElocaroDbContext db,
    IStatements statements,
    IPdfGenerator pdf,
    IMailSender mail,
    IDocumentLibrary documents,
    IFileStore files,
    ILeaseService leases,
    ITenantAccounts accounts,
    IOptions<StatementOptions> options,
    IOptions<ApplicationOptions> application,
    TimeProvider clock) : IStatementDispatch
{
    public async Task<DispatchOverview?> OverviewAsync(Guid statementId, CancellationToken cancellationToken = default)
    {
        var statement = await statements.GetAsync(statementId, cancellationToken);
        if (statement is null)
        {
            return null;
        }

        var today = GermanTime.Today(clock.GetUtcNow());
        var period = statement.Summary.BillingPeriod;
        var leaseIds = statement.Result.Tenants.Select(t => t.LeaseId).ToList();
        var leaseList = await db.Set<Lease>().AsNoTracking().IgnoreQueryFilters().Include(v => v.Parties).Where(v => leaseIds.Contains(v.Id)).ToListAsync(cancellationToken);
        var personIds = leaseList.SelectMany(v => v.Tenant).Select(p => p.PersonId).Distinct().ToList();
        var people = await db.Set<Person>().AsNoTracking().Include(p => p.Addresses).Where(p => personIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var dispatches = await db.Set<StatementDispatch>().AsNoTracking().Where(d => leaseIds.Contains(d.LeaseId)).ToListAsync(cancellationToken);
        var revisions = await db.Set<BillingStatement>().AsNoTracking()
            .Where(s => s.PropertyId == statement.Summary.PropertyId && s.BillingPeriod.From == period.From && s.BillingPeriod.To == period.To)
            .Select(s => new { s.Id, s.Revision }).ToListAsync(cancellationToken);
        var proposals = (await db.Set<PrepaymentProposal>().AsNoTracking().Where(p => leaseIds.Contains(p.LeaseId)).ToListAsync(cancellationToken)).ToLookup(p => p.DispatchId);
        var mails = await MailsAsync(dispatches, cancellationToken);
        var landlord = await db.Set<LandlordProfile>().AsNoTracking().AnyAsync(cancellationToken);
        var deadline = StatementDeadline.Of(period);

        var rows = new List<TenancyDispatch>();
        foreach (var tenant in statement.Result.Tenants.OrderBy(t => t.Rental, StringComparer.CurrentCulture).ThenBy(t => t.Term.From))
        {
            var lease = leaseList.Single(v => v.Id == tenant.LeaseId);
            var own = dispatches.Where(d => d.LeaseId == tenant.LeaseId).ToList();
            var earlier = own.Where(d => revisions.Any(r => r.Id == d.StatementId && r.Revision < statement.Summary.Revision)).Sum(d => d.BookedAmount);
            var (toBook, excluded) = Amounts(tenant.Balance, earlier, today > deadline);
            var current = own.SingleOrDefault(d => d.StatementId == statementId);
            var tenants = lease.Tenant.Select(p => people.GetValueOrDefault(p.PersonId)).OfType<Person>().ToList();
            var addressProblem = current is null ? LetterParts.MissingForwardingAddress(tenants, lease.End, today) : null;
            rows.Add(new TenancyDispatch(
                tenant.LeaseId,
                tenant.Label,
                tenant.Rental,
                tenant.Balance,
                earlier,
                toBook,
                excluded,
                [.. lease.Tenant.Select(p => people.GetValueOrDefault(p.PersonId)?.Email).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)],
                current is null ? null : ToRecord(current, mails, proposals[current.Id]),
                addressProblem,
                addressProblem is null ? null : tenants.FirstOrDefault()?.Id));
        }

        return new DispatchOverview(statement, rows, deadline, !landlord);
    }

    public async Task<byte[]> PreviewAsync(Guid statementId, Guid leaseId, DispatchInput options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var prepared = await PrepareAsync(statementId, leaseId, options, cancellationToken);
        return await pdf.GenerateAsync(prepared.Request, cancellationToken);
    }

    public Task<Result> DispatchAsync(Guid statementId, Guid leaseId, DispatchInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var prepared = await PrepareAsync(statementId, leaseId, input, cancellationToken);
            if (!prepared.IsCurrent)
            {
                throw new RuleViolationException("Diese Fassung der Abrechnung wurde durch eine neuere ersetzt. Bitte die neue Fassung versenden.");
            }

            if (await db.Set<StatementDispatch>().AnyAsync(d => d.StatementId == statementId && d.LeaseId == leaseId, cancellationToken))
            {
                throw new RuleViolationException("Diese Abrechnung wurde für den Mietvertrag bereits versendet.");
            }

            if (input.Channel == DispatchChannel.Email && prepared.Emails.Count == 0)
            {
                throw new RuleViolationException("Für die Mieter ist keine E-Mail-Adresse hinterlegt. Bitte als Postversand erfassen und das PDF ausdrucken.");
            }

            var today = GermanTime.Today(clock.GetUtcNow());
            var period = prepared.Statement.Summary.BillingPeriod;
            var title = $"Betriebskostenabrechnung {Format(period)}";
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var file = await pdf.GenerateAndStoreAsync(prepared.Request, $"{title}{(prepared.Statement.Summary.Revision > 1 ? $" Fassung {prepared.Statement.Summary.Revision}" : "")} {prepared.Tenant.Label}.pdf", cancellationToken);
            var documentResult = await documents.CreateAsync(file.Id, new DocumentInput
            {
                Title = $"{title}{(prepared.Statement.Summary.Revision > 1 ? $" (Fassung {prepared.Statement.Summary.Revision})" : "")}",
                Category = DocumentCategory.Statement,
                Date = today,
                LeaseId = leaseId,
                PropertyId = prepared.Statement.Summary.PropertyId,
                SharedWithTenants = true,
                TenantsInformedElsewhere = true,
                Note = "Beim Versand der Abrechnung automatisch abgelegt und im Mieterportal bereitgestellt.",
            }, cancellationToken);
            if (!documentResult.Succeeded)
            {
                throw new RuleViolationException(string.Join(' ', documentResult.Errors));
            }

            Guid? chargeId = null;
            if (prepared.ToBook != 0)
            {
                var charge = new Charge(
                    leaseId,
                    prepared.ToBook > 0 ? ChargeType.AdditionalPayment : ChargeType.Refund,
                    prepared.Due,
                    prepared.ToBook,
                    $"{title}{(prepared.Statement.Summary.Revision > 1 ? $" (Fassung {prepared.Statement.Summary.Revision})" : "")}: {(prepared.ToBook > 0 ? "Nachzahlung" : "Guthaben")}")
                { Note = $"Aus der Abrechnung vom {today:dd.MM.yyyy}." };
                db.Add(charge);
                chargeId = charge.Id;
            }

            // The open prepayments of the period are settled with the result: afterwards only the result of the statement is owed.
            var revisionText = prepared.Statement.Summary.Revision > 1 ? $" (Fassung {prepared.Statement.Summary.Revision})" : "";
            foreach (var settlement in prepared.Settlements)
            {
                var settle = Charge.SettleOpenPrepayments(
                    leaseId,
                    settlement.Component,
                    period.From,
                    period.To!.Value,
                    statementId,
                    today,
                    -settlement.Amount,
                    $"Ausgleich offener Vorauszahlungen {settlement.Name} {Format(period)}{revisionText}");
                settle.Note = $"Aus der Abrechnung vom {today:dd.MM.yyyy}: Die Abrechnung behandelt die offenen Vorauszahlungen als nicht gezahlt, sie werden deshalb nicht zusätzlich gefordert.";
                db.Add(settle);
            }

            Guid? mailId = null;
            if (input.Channel == DispatchChannel.Email)
            {
                mailId = await mail.EnqueueAsync(new MailRequest(prepared.Emails, "statement", prepared.Model, [file.Id], $"statement:{statementId}:{leaseId}"), cancellationToken);
            }

            var dispatch = new StatementDispatch(
                statementId,
                leaseId,
                input.Channel,
                today,
                file.Id,
                documentResult.Id,
                mailId,
                prepared.Tenant.Balance,
                prepared.ToBook,
                chargeId,
                DispatchNote(prepared));
            db.Add(dispatch);
            foreach (var proposal in prepared.Proposals)
            {
                db.Add(new PrepaymentProposal(dispatch.Id, leaseId, proposal.Component, proposal.Current, proposal.NewAmount, proposal.EffectiveFrom));
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return dispatch.Id;
        });

    public async Task<byte[]?> PostalLettersAsync(Guid statementId, CancellationToken cancellationToken = default)
    {
        var overview = await OverviewAsync(statementId, cancellationToken);
        var letters = new List<byte[]>();
        foreach (var fileId in (overview?.Tenancies ?? []).Where(t => t.AwaitsPost).Select(t => t.Dispatch!.FileId))
        {
            await using var file = await files.OpenAsync(fileId, cancellationToken) ?? throw new NotFoundException();
            using var buffer = new MemoryStream();
            await file.Content.CopyToAsync(buffer, cancellationToken);
            var letter = buffer.ToArray();
            letters.Add(letter);
            using var document = PdfDocument.Open(letter);
            if (document.NumberOfPages % 2 == 1)
            {
                using var blank = new PdfDocumentBuilder();
                blank.AddPage(PageSize.A4);
                letters.Add(blank.Build());
            }
        }

        return letters.Count == 0 ? null : await pdf.MergeAsync(letters, cancellationToken);
    }

    public Task<Result> ConfirmReceiptAsync(Guid dispatchId, DeliveryConfirmation input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var dispatch = await db.Set<StatementDispatch>().SingleOrDefaultAsync(d => d.Id == dispatchId, cancellationToken) ?? throw new NotFoundException();
            dispatch.ConfirmReceipt(input.ReceivedOn ?? throw new RuleViolationException("Bitte das Zugangsdatum angeben."), input.Note);
            await db.SaveChangesAsync(cancellationToken);
            return dispatch.Id;
        });

    public Task<Result> ApplyProposalAsync(Guid proposalId, decimal? amount, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var proposal = await db.Set<PrepaymentProposal>().SingleOrDefaultAsync(p => p.Id == proposalId, cancellationToken) ?? throw new NotFoundException();
            if (proposal.Status != ProposalStatus.Open)
            {
                throw new RuleViolationException("Der Vorschlag wurde bereits entschieden.");
            }

            var result = await leases.SetComponentAsync(proposal.LeaseId, new ComponentInput { Kind = proposal.Component, From = proposal.EffectiveFrom, Amount = amount ?? proposal.Proposed }, cancellationToken);
            if (!result.Succeeded)
            {
                throw new RuleViolationException(string.Join(' ', result.Errors));
            }

            proposal.Apply(GermanTime.Today(clock.GetUtcNow()));
            await db.SaveChangesAsync(cancellationToken);
            await accounts.GenerateChargesAsync(proposal.LeaseId, cancellationToken);
            return proposal.Id;
        });

    public Task<Result> DeclineProposalAsync(Guid proposalId, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var proposal = await db.Set<PrepaymentProposal>().SingleOrDefaultAsync(p => p.Id == proposalId, cancellationToken) ?? throw new NotFoundException();
            proposal.Decline(GermanTime.Today(clock.GetUtcNow()));
            await db.SaveChangesAsync(cancellationToken);
            return proposal.Id;
        });

    /// <summary>Amount to book and whether an additional payment is excluded because the deadline has passed.</summary>
    internal static (decimal ToBook, bool Excluded) Amounts(decimal balance, decimal earlierBooked, bool afterDeadline)
    {
        var raw = balance - earlierBooked;
        return raw > 0 && afterDeadline ? (0m, true) : (raw, false);
    }

    private static string? DispatchNote(Prepared prepared)
    {
        var notes = new List<string>();
        if (prepared.ClaimExcluded)
        {
            notes.Add("Nachzahlung wegen abgelaufener Frist (§ 556 Abs. 3 BGB) nicht geltend gemacht.");
        }

        if (prepared.Settlements.Count > 0)
        {
            notes.Add($"Offene Vorauszahlungen ausgeglichen: {string.Join(", ", prepared.Settlements.Select(c => $"{c.Name} {c.Amount.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("de-DE"))} €"))}.");
        }

        return notes.Count == 0 ? null : string.Join(' ', notes);
    }

    private static string Format(Period period) =>
        period.From.Month == 1 && period.From.Day == 1 && period.To is { Month: 12, Day: 31 } ? period.From.Year.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{period.From:dd.MM.yyyy}–{period.To:dd.MM.yyyy}";

    private async Task<Dictionary<Guid, OutgoingMail>> MailsAsync(IReadOnlyList<StatementDispatch> dispatches, CancellationToken cancellationToken)
    {
        var ids = dispatches.Select(d => d.MailId).OfType<Guid>().ToList();
        return await db.Set<OutgoingMail>().AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, cancellationToken);
    }

    private static DispatchRecord ToRecord(StatementDispatch d, Dictionary<Guid, OutgoingMail> mails, IEnumerable<PrepaymentProposal> proposals)
    {
        var outgoing = d.MailId is { } id ? mails.GetValueOrDefault(id) : null;
        return new DispatchRecord(
            d.Id,
            d.Channel,
            d.SentOn,
            d.FileId,
            d.BookedAmount,
            d.Note,
            outgoing?.Status switch { MailStatus.Sent => "zugestellt", MailStatus.Failed => "fehlgeschlagen", MailStatus.Pending => "wartet auf Versand", _ => null },
            outgoing?.SentAt,
            d.ReceivedOn,
            d.ReceiptNote,
            [.. proposals.OrderBy(p => p.Component).Select(p => new ProposalRow(p.Id, p.Component, p.Current, p.Proposed, p.EffectiveFrom, p.Status, p.DecidedOn))],
            d.MailId,
            outgoing?.Status == MailStatus.Failed);
    }

    private async Task<Prepared> PrepareAsync(Guid statementId, Guid leaseId, DispatchInput input, CancellationToken cancellationToken)
    {
        var statement = await statements.GetAsync(statementId, cancellationToken) ?? throw new NotFoundException();
        var tenant = statement.Result.Tenants.FirstOrDefault(t => t.LeaseId == leaseId)
            ?? throw new RuleViolationException("Der Mietvertrag ist nicht Teil dieser Abrechnung.");
        var lease = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties).Include(v => v.Components).SingleOrDefaultAsync(v => v.Id == leaseId, cancellationToken) ?? throw new NotFoundException();
        var landlord = await SenderProfiles.ForUnitAsync(db, lease.UnitId, cancellationToken)
            ?? throw new RuleViolationException("Es ist noch kein Vermieterprofil hinterlegt (Einstellungen → Vermieter). Es wird für Briefkopf und Absender benötigt.");
        var today = GermanTime.Today(clock.GetUtcNow());
        var period = statement.Summary.BillingPeriod;

        var personIds = lease.Tenant.Select(p => p.PersonId).ToList();
        var people = (await db.Set<Person>().AsNoTracking().Include(p => p.Addresses).Where(p => personIds.Contains(p.Id)).ToListAsync(cancellationToken))
            .OrderBy(p => personIds.IndexOf(p.Id)).ToList();
        var rentalUnits = await RentalUnit.GetAsync(db, cancellationToken);
        var rentalUnit = rentalUnits.GetValueOrDefault(lease.RentalUnitId);
        var property = rentalUnit is null ? null : await db.Set<Domain.Properties.Property>().AsNoTracking().SingleOrDefaultAsync(o => o.Id == rentalUnit.PropertyId, cancellationToken);
        var emails = people.Select(p => p.Email).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (input.Channel == DispatchChannel.Post && LetterParts.MissingForwardingAddress(people, lease.End, today) is { } noAddress)
        {
            // The letter would otherwise be addressed to the flat, where the next tenant lives. By e-mail the address block is not needed.
            throw new RuleViolationException(noAddress);
        }

        var earlierIds = await db.Set<BillingStatement>().AsNoTracking()
            .Where(s => s.PropertyId == statement.Summary.PropertyId && s.BillingPeriod.From == period.From && s.BillingPeriod.To == period.To && s.Revision < statement.Summary.Revision)
            .Select(s => s.Id).ToListAsync(cancellationToken);
        var earlier = await db.Set<StatementDispatch>().AsNoTracking().Where(d => d.LeaseId == leaseId && earlierIds.Contains(d.StatementId)).SumAsync(d => d.BookedAmount, cancellationToken);
        var deadline = StatementDeadline.Of(period);
        var (toBook, excluded) = Amounts(tenant.Balance, earlier, today > deadline);
        var due = today.AddDays(options.Value.PaymentDays);

        // Prepayments the statement treated as unpaid are not claimed on top of the result; a correction books only the difference.
        var settlements = new List<Settlement>();
        if (!excluded)
        {
            var settledEarlier = await db.Set<Charge>().AsNoTracking()
                .Where(c => c.LeaseId == leaseId && c.Kind == ChargeType.PrepaymentSettlement && c.StatementId != null && earlierIds.Contains(c.StatementId.Value))
                .GroupBy(c => c.Component)
                .Select(g => new { Component = g.Key, Amount = -g.Sum(c => c.Amount) })
                .ToListAsync(cancellationToken);
            foreach (var (group, component, name) in new[]
            {
                (CostGroup.Operating, RentComponentType.OperatingCostPrepayment, "Betriebskosten"),
                (CostGroup.Heating, RentComponentType.HeatingCostPrepayment, "Heizkosten"),
            })
            {
                var balance = tenant.Groups.FirstOrDefault(g => g.Group == group && g.Calculated);
                var open = balance is null ? 0m : Math.Max(0m, balance.PrepaymentsDue - balance.PrepaymentsPaid);
                var difference = open - settledEarlier.Where(e => e.Component == component).Sum(e => e.Amount);
                if (difference != 0)
                {
                    settlements.Add(new Settlement(component, name, difference));
                }
            }
        }

        var safety = input.SafetyPercent ?? options.Value.PrepaymentSafetyPercent;
        var effective = input.PrepaymentFrom ?? PrepaymentCalculator.DefaultEffectiveDate(today);
        var proposals = new List<Proposed>();
        if (input.ProposePrepayments && (lease.Term.To is null || lease.Term.To > effective))
        {
            foreach (var (group, component, name) in new[]
            {
                (CostGroup.Operating, RentComponentType.OperatingCostPrepayment, "Betriebskostenvorauszahlung"),
                (CostGroup.Heating, RentComponentType.HeatingCostPrepayment, "Heizkostenvorauszahlung"),
            })
            {
                var balance = tenant.Groups.FirstOrDefault(g => g.Group == group && g.Calculated);
                if (balance is null || lease.AmountAt(component, today) is not { } current)
                {
                    continue;
                }

                var proposed = PrepaymentCalculator.Propose(balance.Share, tenant.Days, period.Days, safety);
                if (proposed != current)
                {
                    proposals.Add(new Proposed(component, name, current, proposed, effective));
                }
            }
        }

        var meters = await MeterRowsAsync(lease, lease.Term.Intersect(period) ?? period, cancellationToken);
        // A lease with an operating cost flat rate receives only the heating statement: the group may be missing.
        var operating = tenant.Groups.FirstOrDefault(g => g.Group == CostGroup.Operating);
        var heating = tenant.Groups.FirstOrDefault(g => g.Group == CostGroup.Heating && g.Calculated
            && (g.PrepaymentsDue != 0 || g.PrepaymentsPaid != 0 || tenant.Lines.Any(l => l.Group == CostGroup.Heating)));
        var summary = statement.Summary;

        // Link and QR code to the portal only if the tenants can use it: a public address is configured and a tenant has an account.
        var portalLink = application.Value.HasPublicBaseUrl && people.Any(p => p.UserId is not null && p.AnonymizedAt is null) ? application.Value.Link("portal/abrechnungen") : null;
        var model = new
        {
            PortalLink = portalLink?.AbsoluteUri,
            PortalQr = portalLink is null ? null : PortalLinkQr.DataUri(portalLink),
            Salutation = LetterParts.SalutationOf(people),
            RentalUnit = rentalUnit is null ? "" : $"{rentalUnit.Property}, {tenant.Rental}",
            PeriodFrom = period.From,
            PeriodTo = period.To!.Value,
            PeriodLabel = Format(period),
            TenancyFrom = tenant.Term.Intersect(period)?.From,
            TenancyTo = tenant.Term.Intersect(period)?.To,
            tenant.Days,
            Correction = summary.Revision > 1 ? new { summary.Revision, Reason = summary.Note ?? "" } : null,
            HasOperating = operating is not null,
            HasHeating = heating is not null,
            HeatingNumber = operating is null ? 1 : 2,
            ResultNumber = (operating is null ? 0 : 1) + (heating is null ? 0 : 1) + 1,
            OperatingLines = Lines(tenant, CostGroup.Operating),
            HeatingLines = Lines(tenant, CostGroup.Heating),
            Operating = operating is null ? null : Group(operating),
            Heating = heating is null ? null : Group(heating),
            tenant.Balance,
            BalanceAbs = Math.Abs(tenant.Balance),
            EarlierBooked = earlier,
            ToBookRaw = tenant.Balance - earlier,
            ToBookAbs = Math.Abs(tenant.Balance - earlier),
            ToBook = toBook,
            OpenPrepayments = settlements.Sum(c => c.Amount),
            ClaimWaived = excluded,
            Due = due,
            Proposals = proposals.Select(p => new { p.Name, p.Current, Proposed = p.NewAmount, p.EffectiveFrom }).ToList(),
            SafetyPercent = safety,
            Meters = meters,
            Sections = statement.Result.Sections.Select(s => new { s.Title, s.Notice, Entries = s.Entries.Select(e => new { e.Title, e.Formula, e.Values, e.Result, e.Note, e.Unit }).ToList() }).ToList(),
            Labor = new { Any = tenant.HouseholdLabor != 0 || tenant.TradesmanLabor != 0, Household = tenant.HouseholdLabor, Tradesman = tenant.TradesmanLabor },
            SenderName = landlord.Name,
            landlord.Iban,
            landlord.Bic,
            // Only for a payment due: a refund or a zero balance needs no transfer from the tenant.
            PaymentQr = toBook > 0 ? PaymentQr.DataUri(landlord.Name, landlord.Iban, landlord.Bic, toBook, $"{(rentalUnit is null ? "" : $"{rentalUnit.Property}, {tenant.Rental}")}, Abrechnung {Format(period)}") : null,
            landlord.Bank,
        };
        var request = new PdfRequest("statement", $"Betriebskostenabrechnung {Format(period)}", model, new PostalAddress(new PostalAddress(LetterParts.AddressRowsOf(people, rentalUnit is null ? null : tenant.Rental, property, today, lease.End)).Rows), Date: today, PropertyId: property?.Id);
        var isCurrent = summary.Current;
        return new Prepared(statement, tenant, request, model, emails, toBook, excluded, due, proposals, settlements, isCurrent);
    }

    private static List<object> Lines(TenantStatement tenant, CostGroup group) =>
        [.. tenant.Lines.Where(l => l.Group == group).Select(l => (object)new { l.Name, l.Key, l.CostTotal, l.Basis, l.Share, l.NotAgreed })];

    private static object Group(GroupBalance g) => new
    {
        g.Share,
        g.PrepaymentsPaid,
        g.PrepaymentsDue,
        g.Balance,
        BalanceAbs = Math.Abs(g.Balance),
    };

    /// <summary>Meters of the rented unit with readings at the start and end of the period (the part of it in which the lease ran: earlier consumption belongs to the previous tenant).</summary>
    private async Task<List<object>> MeterRowsAsync(Lease lease, Period period, CancellationToken cancellationToken)
    {
        var unitId = lease.UnitId;
        var roomIds = lease.RoomIds;
        var propertyId = await db.Set<Domain.Properties.Unit>().AsNoTracking().Where(u => u.Id == unitId).Select(u => u.PropertyId).SingleAsync(cancellationToken);
        var all = await db.Set<Meter>().AsNoTracking().Include(m => m.Readings).Include(m => m.Terms).Where(m => m.PropertyId == propertyId).ToListAsync(cancellationToken);
        var source = new MeterConsumptionSource(all);
        var meters = all
            .Where(m => (m.UnitId == unitId && m.RoomId == null || roomIds.Contains(m.RoomId ?? Guid.Empty)) && m.InstalledOn <= period.To && (m.RemovedOn is null || m.RemovedOn >= period.From))
            .OrderBy(m => m.Type).ThenBy(m => m.Number).ToList();
        var rows = new List<object>();
        foreach (var meter in meters)
        {
            var start = meter.IsDerived ? null : ConsumptionCalculator.ReadingAt(meter.Readings, period.From.AddDays(-1));
            var end = meter.IsDerived ? null : ConsumptionCalculator.ReadingAt(meter.Readings, period.To!.Value);
            var consumption = meter.IsDerived
                ? source.MeterQuantity(meter.Id, period).Value
                : start is not null && end is not null ? end.Value - start.Value : (decimal?)null;
            rows.Add(new
            {
                meter.Number,
                Type = meter.IsDerived ? $"{TypeName(meter.Type)} (berechnet)" : TypeName(meter.Type),
                StartDate = period.From.AddDays(-1),
                StartValue = start?.Value,
                EndDate = period.To!.Value,
                EndValue = end?.Value,
                Derived = meter.IsDerived,
                Consumption = consumption,
                Unit = meter.MeasurementUnit switch { MeasurementUnit.CubicMeters => "m³", MeasurementUnit.KilowattHours => "kWh", MeasurementUnit.MegawattHours => "MWh", _ => "l" },
            });
        }

        return rows;
    }

    private static string TypeName(MeterType type) => type switch
    {
        MeterType.ColdWater => "Kaltwasser",
        MeterType.HotWater => "Warmwasser",
        MeterType.Heat => "Wärme",
        MeterType.Electricity => "Strom",
        MeterType.Gas => "Gas",
        _ => "Öltank",
    };

    /// <summary>Open prepayments of a component to settle with the statement (the difference to what an earlier version settled).</summary>
    private sealed record Settlement(RentComponentType Component, string Name, decimal Amount);

    private sealed record Proposed(RentComponentType Component, string Name, decimal Current, decimal NewAmount, DateOnly EffectiveFrom);

    private sealed record Prepared(
        StoredStatement Statement,
        TenantStatement Tenant,
        PdfRequest Request,
        object Model,
        IReadOnlyList<string> Emails,
        decimal ToBook,
        bool ClaimExcluded,
        DateOnly Due,
        IReadOnlyList<Proposed> Proposals,
        IReadOnlyList<Settlement> Settlements,
        bool IsCurrent);
}
