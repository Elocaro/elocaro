using System.Net;
using Elocaro.Application.Communication;
using Elocaro.Application.Documents;
using Elocaro.Application.Finance;
using Elocaro.Application.Leases;
using Elocaro.Domain.Common;
using Elocaro.Domain.Documents;
using Elocaro.Domain.Leases;
using Elocaro.Domain.Payments;
using Elocaro.Domain.People;
using Elocaro.Domain.Properties;
using Elocaro.Infrastructure.Documents;
using Elocaro.Infrastructure.Leases;
using Elocaro.Infrastructure.Persistence;
using Elocaro.Infrastructure.Properties;
using Elocaro.Infrastructure.Templates;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Correspondence;

internal sealed class Letters(ElocaroDbContext db, IPdfGenerator pdf, IDocumentLibrary documents, IMailSender mail, TimeProvider clock, ITenantAccounts tenantAccounts, IDeposits deposits) : ILetters
{
    public async Task<IReadOnlyList<LetterRecipient>> RecipientsAsync(Guid propertyId, bool includeEndedAndFuture = false, CancellationToken cancellationToken = default)
    {
        var today = GermanTime.Today(clock.GetUtcNow());
        var rentalUnits = await RentalUnit.GetAsync(db, cancellationToken);
        var unitIds = rentalUnits.Values.Where(e => e.PropertyId == propertyId).Select(e => e.Id).ToList();
        var leases = await LeasesAsync(unitIds, today, includeEndedAndFuture, cancellationToken);
        var people = await PeopleAsync(leases, cancellationToken);
        return leases
            .Select(v => (Lease: v, Tenants: TenantsOf(v, people)))
            .OrderBy(x => rentalUnits[x.Lease.RentalUnitId].Name, StringComparer.CurrentCulture)
            .ThenBy(x => x.Lease.Term.From)
            .Select(x => new LetterRecipient(x.Lease.Id, string.Join(", ", x.Tenants.Select(p => p.DisplayName)), rentalUnits[x.Lease.RentalUnitId].Name, x.Tenants.Any(p => !string.IsNullOrWhiteSpace(p.Email)),
                x.Lease.Term.From, x.Lease.Term.To, x.Lease.Term.From <= today && (x.Lease.Term.To is null || x.Lease.Term.To >= today)))
            .ToList();
    }

    public async Task<TemplatePreview> PreviewAsync(Guid templateId, Guid leaseId, CancellationToken cancellationToken = default)
    {
        try
        {
            var template = await LetterTemplateAsync(templateId, cancellationToken);
            var letter = await PrepareAsync(template, leaseId, cancellationToken);
            return new TemplatePreview(await pdf.GenerateAsync(letter.Request, cancellationToken), []);
        }
        catch (Exception ex) when (ex is RuleViolationException or InvalidOperationException or TemplateErrorException or ArgumentException)
        {
            return new TemplatePreview(null, [MessageOf(ex)]);
        }
        catch (HttpRequestException)
        {
            return new TemplatePreview(null, ["Der PDF-Dienst ist nicht erreichbar."]);
        }
    }

    public async Task<LetterRunResult> CreateAsync(LetterRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        DocumentTemplate template;
        try
        {
            template = await LetterTemplateAsync(request.TemplateId, cancellationToken);
        }
        catch (RuleViolationException ex)
        {
            return new LetterRunResult([], [ex.Message]);
        }

        var recipients = (await RecipientsAsync(request.PropertyId, true, cancellationToken)).ToDictionary(r => r.LeaseId);
        var allowed = recipients.Keys.ToHashSet();
        var revision = await db.Set<DocumentTemplateRevision>().AsNoTracking()
            .SingleAsync(r => r.TemplateId == template.Id && r.Number == template.Revision, cancellationToken);
        var outcomes = new List<LetterOutcome>();

        // Render every letter first (without the PDF converter): a template that fails for one tenant must not stop the run halfway.
        var broken = new List<LetterOutcome>();
        foreach (var leaseId in request.LeaseIds.Distinct().Where(allowed.Contains))
        {
            try
            {
                await pdf.RenderHtmlAsync((await PrepareAsync(template, leaseId, cancellationToken)).Request, cancellationToken);
            }
            catch (Exception ex) when (ex is TemplateErrorException or ArgumentException)
            {
                var recipient = recipients[leaseId];
                broken.Add(new LetterOutcome(leaseId, $"{recipient.Tenants} ({recipient.RentalUnit})", false, MessageOf(ex), null, false));
            }
            catch (Exception ex) when (ex is RuleViolationException or InvalidOperationException)
            {
                // Reported per tenant when the letters are created.
            }
        }

        if (broken.Count > 0)
        {
            return new LetterRunResult(broken, [$"Es wurde nichts erzeugt und nichts versendet: Die Vorlage „{template.Name}“ funktioniert bei {broken.Count} von {request.LeaseIds.Distinct().Count()} Empfängern nicht. Bitte die Vorlage korrigieren oder diese Empfänger abwählen."]);
        }

        foreach (var leaseId in request.LeaseIds.Distinct())
        {
            if (!allowed.Contains(leaseId))
            {
                outcomes.Add(new LetterOutcome(leaseId, "?", false, "Der Mietvertrag gehört nicht zu diesem Objekt oder ist beendet.", null, false));
                continue;
            }

            outcomes.Add(await CreateOneAsync(template, revision.Id, leaseId, request, cancellationToken));
        }

        return new LetterRunResult(outcomes, outcomes.Count == 0 ? ["Es wurde kein Mieter gewählt."] : []);
    }

    private async Task<LetterOutcome> CreateOneAsync(DocumentTemplate template, Guid revisionId, Guid leaseId, LetterRequest request, CancellationToken cancellationToken)
    {
        var recipient = "?";
        try
        {
            var letter = await PrepareAsync(template, leaseId, cancellationToken);
            recipient = letter.Recipient;
            string? note = null;
            if (request.SendByMail && letter.Emails.Count == 0)
            {
                note = "Keine E-Mail-Adresse hinterlegt: das PDF liegt bei den Dokumenten und kann per Post gesendet werden.";
                // The PDF is still created (for the post), but there is nobody to send it to.
                request = new LetterRequest { TemplateId = request.TemplateId, PropertyId = request.PropertyId, ShareWithTenants = request.ShareWithTenants, SendByMail = false };
            }

            var today = letter.Request.Date!.Value;
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var file = await pdf.GenerateAndStoreAsync(letter.Request, FileName(letter.Request.Title, letter.Recipient), cancellationToken);
            var title = $"{letter.Request.Title} – {letter.Recipient}";
            var document = await documents.CreateAsync(file.Id, new DocumentInput
            {
                Title = title.Length > 200 ? title[..200] : title,
                Category = DocumentCategory.Correspondence,
                Date = today,
                LeaseId = leaseId,
                SharedWithTenants = request.ShareWithTenants,
                TenantsInformedElsewhere = request.SendByMail,
                TemplateRevisionId = revisionId,
                Note = $"Aus der Vorlage „{template.Name}“ (Fassung {template.Revision}) erzeugt.",
            }, cancellationToken);
            if (!document.Succeeded)
            {
                throw new RuleViolationException(string.Join(' ', document.Errors));
            }

            if (request.SendByMail)
            {
                await mail.EnqueueAsync(new MailRequest(
                    letter.Emails,
                    "letter",
                    new { Title = letter.Request.Title, letter.Salutation, SenderName = letter.SenderName },
                    [file.Id],
                    $"letter:{document.Id}"), cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new LetterOutcome(leaseId, recipient, true, note, document.Id, request.SendByMail);
        }
        catch (Exception ex) when (ex is RuleViolationException or InvalidOperationException or HttpRequestException or TemplateErrorException or ArgumentException)
        {
            db.ChangeTracker.Clear();
            return new LetterOutcome(leaseId, recipient, false, ex is HttpRequestException ? "Der PDF-Dienst ist nicht erreichbar." : MessageOf(ex), null, false);
        }
    }

    /// <summary>The message without the parameter hint .NET appends to an <see cref="ArgumentException"/>.</summary>
    private static string MessageOf(Exception ex) => ex is ArgumentException { ParamName: { } name } argument ? argument.Message.Replace($" (Parameter '{name}')", "", StringComparison.Ordinal) : ex.Message;

    private async Task<DocumentTemplate> LetterTemplateAsync(Guid templateId, CancellationToken cancellationToken)
    {
        var template = await db.Set<DocumentTemplate>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == templateId, cancellationToken)
            ?? throw new RuleViolationException("Die Vorlage wurde nicht gefunden.");
        return template.Kind == TemplateKind.Letter ? template : throw new RuleViolationException("Ein Baustein lässt sich nicht als Schreiben versenden.");
    }

    private async Task<Prepared> PrepareAsync(DocumentTemplate template, Guid leaseId, CancellationToken cancellationToken)
    {
        var today = GermanTime.Today(clock.GetUtcNow());
        var lease = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties).Include(v => v.Components).Include(v => v.ExtraRooms).AsSplitQuery().SingleOrDefaultAsync(v => v.Id == leaseId, cancellationToken)
            ?? throw new RuleViolationException("Der Mietvertrag wurde nicht gefunden.");
        var landlord = await SenderProfiles.ForUnitAsync(db, lease.UnitId, cancellationToken)
            ?? throw new RuleViolationException("Es ist noch kein Vermieterprofil hinterlegt (Einstellungen → Vermieter). Es wird für Briefkopf und Absender benötigt.");
        var people = TenantsOf(lease, await PeopleAsync([lease], cancellationToken));
        var rentalUnits = await RentalUnit.GetAsync(db, cancellationToken);
        var rentalUnit = rentalUnits.GetValueOrDefault(lease.RentalUnitId) ?? throw new RuleViolationException("Die Mietsache wurde nicht gefunden.");
        rentalUnit = rentalUnit with { Name = RentalUnit.LabelOf(lease.RentalUnitId, lease.ExtraRooms.Select(r => r.RoomId), rentalUnits) };
        var property = await db.Set<Property>().AsNoTracking().SingleAsync(o => o.Id == rentalUnit.PropertyId, cancellationToken);

        var baseRent = lease.AmountAt(RentComponentType.BaseRent, today) ?? 0;
        var operating = (lease.AmountAt(RentComponentType.OperatingCostPrepayment, today) ?? 0) + (lease.AmountAt(RentComponentType.OperatingCostFlatRate, today) ?? 0);
        var heating = lease.AmountAt(RentComponentType.HeatingCostPrepayment, today) ?? 0;
        var account = await tenantAccounts.GetAsync(leaseId, cancellationToken);
        var deposit = await deposits.GetAsync(leaseId, cancellationToken);
        var roomIds = lease.RoomIds;
        var roomAreas = (await db.Set<Room>().AsNoTracking().Include(r => r.Areas).Where(r => roomIds.Contains(r.Id)).ToListAsync(cancellationToken)).Select(r => r.AreaOn(today)?.Area).ToList();
        var area = roomAreas.Count > 0
            ? roomAreas.Contains(null) ? null : roomAreas.Sum()
            : (await db.Set<Unit>().AsNoTracking().Include(e => e.Areas).SingleOrDefaultAsync(e => e.Id == lease.UnitId, cancellationToken))?.AreaOn(today)?.LivingArea;
        var salutation = LetterParts.SalutationOf(people);
        var mandate = (await db.Set<DirectDebitMandate>().AsNoTracking().Where(m => m.LeaseId == leaseId).ToListAsync(cancellationToken)).Where(m => m.IsActiveOn(today)).MaxBy(m => m.SignedOn);
        var model = new LetterModel(
            salutation, string.Join(" und ", people.Select(p => p.DisplayName)), $"{rentalUnit.Name}, {property.Name}",
            property.Name, property.Street, property.PostalCode, property.City, lease.Start, lease.End, landlord.Name, today,
            landlord.Bank, landlord.Iban is null ? null : Iban.Format(landlord.Iban), landlord.Bic,
            baseRent, operating, heating, lease.MonthlyRentOn(today), lease.Deposit,
            deposit?.Account.Received ?? 0, deposit?.Account.Interest ?? 0, deposit?.Account.Deducted ?? 0, deposit?.Account.Refunded ?? 0, deposit?.Account.Balance ?? 0,
            account?.AccountingStart is null ? null : account.Due, area,
            mandate?.Reference, landlord.CreditorId, mandate is null ? null : "…" + Iban.Compact(mandate.DebtorIban)[^4..]);

        var snippets = await TemplateSnippets.LoadAsync(db, cancellationToken);
        var subject = WebUtility.HtmlDecode(ScribanRenderer.RenderText(template.Subject, model, snippets: snippets).Html).Trim();

        if (LetterParts.MissingForwardingAddress(people, lease.End, today) is { } noAddress)
        {
            throw new RuleViolationException(noAddress);
        }

        var request = new PdfRequest(null, subject, model, new PostalAddress(LetterParts.AddressRowsOf(people, rentalUnit.Name, property, today, lease.End)), template.Body, today, property.Id);
        var emails = people.Select(p => p.Email).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new Prepared(request, string.Join(", ", people.Select(p => p.DisplayName)), emails, salutation, landlord.Name);
    }

    private async Task<List<Lease>> LeasesAsync(List<Guid> rentalUnitIds, DateOnly today, bool includeEndedAndFuture, CancellationToken cancellationToken) =>
        await db.Set<Lease>().AsNoTracking().Include(v => v.Parties)
            .Where(v => rentalUnitIds.Contains(v.RentalUnitId) && (includeEndedAndFuture || (v.Term.From <= today && (v.Term.To == null || v.Term.To >= today))))
            .ToListAsync(cancellationToken);

    private async Task<Dictionary<Guid, Person>> PeopleAsync(IEnumerable<Lease> leases, CancellationToken cancellationToken)
    {
        var ids = leases.SelectMany(v => v.Parties.Select(p => p.PersonId)).Distinct().ToList();
        return await db.Set<Person>().AsNoTracking().Include(p => p.Addresses).Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
    }

    private static List<Person> TenantsOf(Lease lease, Dictionary<Guid, Person> people) =>
        lease.Tenant.Select(p => people.GetValueOrDefault(p.PersonId)).OfType<Person>().ToList();

    private static string FileName(string title, string recipient)
    {
        var name = $"{title} {recipient}";
        var cleaned = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)).Trim();
        return (cleaned.Length > 200 ? cleaned[..200] : cleaned) + ".pdf";
    }

    private sealed record Prepared(PdfRequest Request, string Recipient, IReadOnlyList<string> Emails, string Salutation, string SenderName);
}
