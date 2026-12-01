using System.Security.Claims;
using Elocaro.Application.Accounts;
using Elocaro.Application.Admin;
using Elocaro.Application.Common;
using Elocaro.Application.Documents;
using Elocaro.Application.Files;
using Elocaro.Application.People;
using Elocaro.Application.Todos;
using Elocaro.Domain.Common;
using Elocaro.Domain.Documents;
using Elocaro.Domain.Files;
using Elocaro.Domain.People;
using Elocaro.Domain.Properties;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Documents;

internal sealed class DocumentLibrary(ElocaroDbContext db, IDocumentLeaseSource leaseSource, TimeProvider clock) : IDocumentLibrary
{
    public async Task<IReadOnlyList<DocumentRow>> SearchAsync(DocumentQuery search, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        var query = db.Set<Document>().AsNoTracking();
        if (search.Category is { } category)
        {
            query = query.Where(d => d.Category == category);
        }

        if (search.PropertyId is { } property)
        {
            // A property also includes the documents of its units and leases.
            var units = db.Set<Unit>().Where(e => e.PropertyId == property).Select(e => e.Id);
            var leases = leaseSource.LeaseIdsOfUnits(units);
            query = query.Where(d => d.PropertyId == property || (d.UnitId != null && units.Contains(d.UnitId.Value)) || (d.LeaseId != null && leases.Contains(d.LeaseId.Value)));
        }

        if (search.UnitId is { } unit)
        {
            var leases = leaseSource.LeaseIdsOfUnit(unit);
            query = query.Where(d => d.UnitId == unit || (d.LeaseId != null && leases.Contains(d.LeaseId.Value)));
        }

        if (search.LeaseId is { } lease)
        {
            query = query.Where(d => d.LeaseId == lease);
        }

        if (search.PersonId is { } person)
        {
            var leases = leaseSource.LeaseIdsOfPerson(person);
            query = query.Where(d => d.PersonId == person || (d.LeaseId != null && leases.Contains(d.LeaseId.Value)));
        }

        if (!string.IsNullOrWhiteSpace(search.Text))
        {
            var pattern = "%" + search.Text.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            var files = db.Set<StoredFile>().Where(f => EF.Functions.ILike(f.Name, pattern)).Select(f => f.Id);
            query = query.Where(d => EF.Functions.ILike(d.Title, pattern)
                // Tags joined with a line break (array_to_string): the search text is a single line, so it never spans two tags.
                // (EF.Functions.ILike inside Tags.Any is not translatable with EF Core / Npgsql 11 RC.)
                || EF.Functions.ILike(string.Join('\n', d.Tags), pattern)
                || (d.Note != null && EF.Functions.ILike(d.Note, pattern))
                || files.Contains(d.FileId));
        }

        var documents = await query.OrderByDescending(d => d.Date ?? DateOnly.MinValue).ThenByDescending(d => d.CreatedAt).ToListAsync(cancellationToken);
        return await RowsAsync(documents, cancellationToken);
    }

    public async Task<DocumentDetails?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var document = await db.Set<Document>().AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (document is null)
        {
            return null;
        }

        var file = await db.Set<StoredFile>().AsNoTracking().SingleAsync(f => f.Id == document.FileId, cancellationToken);
        return new DocumentDetails((await RowsAsync([document], cancellationToken))[0], Data(document), file.Name, document.CreatedAt, document.CreatedBy);
    }

    public Task<Result> ValidateAsync(DocumentInput data, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(data);
            var document = new Document(Guid.NewGuid(), data.Title.Trim(), data.Category);
            await ApplyAsync(document, data, cancellationToken);
            return Guid.Empty;
        });

    public async Task<Result> CreateAsync(Guid fileId, DocumentInput data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!await db.Set<StoredFile>().AnyAsync(f => f.Id == fileId, cancellationToken))
        {
            return Result.Failed("Die Datei wurde nicht gefunden.");
        }

        return await Command.ExecuteAsync(async () =>
        {
            var document = new Document(fileId, data.Title.Trim(), data.Category);
            await ApplyAsync(document, data, cancellationToken);
            db.Add(document);
            await db.SaveChangesAsync(cancellationToken);
            return document.Id;
        });
    }

    public Task<Result> UpdateAsync(Guid id, DocumentInput data, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(data);
            var document = await db.Set<Document>().SingleOrDefaultAsync(d => d.Id == id, cancellationToken) ?? throw new NotFoundException();
            await ApplyAsync(document, data, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return id;
        });

    public Task<Result> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var document = await db.Set<Document>().SingleOrDefaultAsync(d => d.Id == id, cancellationToken) ?? throw new NotFoundException();
            db.Remove(document);
            await db.SaveChangesAsync(cancellationToken);
            return id;
        });

    public async Task<IReadOnlyList<DocumentRow>> SharedAsync(ClaimsPrincipal user, Guid? propertyId = null, CancellationToken cancellationToken = default)
    {
        var visible = await DocumentShares.VisibleAsync(db, leaseSource, user, GermanTime.Today(clock.GetUtcNow()), cancellationToken);
        var documents = await visible.OrderByDescending(d => d.Date ?? DateOnly.MinValue).ThenByDescending(d => d.CreatedAt).ToListAsync(cancellationToken);
        var lines = await RowsAsync(documents, cancellationToken);
        if (propertyId is null)
        {
            return lines;
        }

        var toProperty = (await SearchAsync(new DocumentQuery(PropertyId: propertyId), cancellationToken)).Select(z => z.Id).ToHashSet();
        return lines.Where(z => toProperty.Contains(z.Id)).ToList();
    }

    public async Task<IReadOnlyList<DocumentReadView>> ReadsAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var reads = await db.Set<DocumentRead>().AsNoTracking().Where(l => l.DocumentId == id).OrderBy(l => l.ReadAt).ToListAsync(cancellationToken);
        var userIds = reads.Select(l => l.UserId).ToList();
        var names = (await db.Set<Person>().AsNoTracking().Where(p => p.UserId != null && userIds.Contains(p.UserId.Value)).ToListAsync(cancellationToken))
            .ToDictionary(p => p.UserId!.Value, p => p.DisplayName);
        return reads.Select(l => new DocumentReadView(names.GetValueOrDefault(l.UserId, "Unbekannt"), l.ReadAt)).ToList();
    }

    public async Task<ReferenceOptions> ReferenceOptionsAsync(CancellationToken cancellationToken = default)
    {
        var properties = await db.Set<Property>().AsNoTracking().OrderBy(o => o.Name).Select(o => new ReferenceOption(o.Id, o.Name)).ToListAsync(cancellationToken);
        var people = await db.Set<Person>().AsNoTracking().Where(p => p.AnonymizedAt == null).OrderBy(p => p.LastName).ThenBy(p => p.FirstName).ToListAsync(cancellationToken);
        return new ReferenceOptions(
            properties,
            await leaseSource.UnitOptionsAsync(cancellationToken),
            await leaseSource.LeaseOptionsAsync(cancellationToken),
            people.Select(p => new ReferenceOption(p.Id, p.DisplayName)).ToList());
    }

    private async Task ApplyAsync(Document document, DocumentInput data, CancellationToken cancellationToken)
    {
        document.Title = data.Title.Trim();
        document.Category = data.Category;
        document.Date = data.Date;
        document.ExpiresOn = data.ExpiresOn;
        document.Note = string.IsNullOrWhiteSpace(data.Note) ? null : data.Note.Trim();
        document.SharedWithTenants = data.SharedWithTenants;
        document.SharedWithCaretakers = data.SharedWithCaretakers;
        if (data.TenantsInformedElsewhere && document.TenantsNotifiedAt is null)
        {
            document.MarkTenantsNotified(clock.GetUtcNow());
        }

        document.SetTags((data.Tags ?? "").Split(',', ';'));
        document.SetReference(data.PropertyId, data.UnitId, data.LeaseId, data.PersonId);
        document.TemplateRevisionId = data.TemplateRevisionId ?? document.TemplateRevisionId;
        document.Validate();

        if ((data.PropertyId is { } o && !await db.Set<Property>().AnyAsync(x => x.Id == o, cancellationToken))
            || (data.UnitId is { } e && !await db.Set<Unit>().AnyAsync(x => x.Id == e, cancellationToken))
            || (data.LeaseId is { } v && !await leaseSource.LeaseExistsAsync(v, cancellationToken))
            || (data.PersonId is { } p && !await db.Set<Person>().AnyAsync(x => x.Id == p, cancellationToken)))
        {
            throw new RuleViolationException("Ein gewählter Bezug wurde nicht gefunden.");
        }
    }

    private async Task<List<DocumentRow>> RowsAsync(List<Document> documents, CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
        {
            return [];
        }

        var fileIds = documents.Select(d => d.FileId).ToList();
        var files = await db.Set<StoredFile>().AsNoTracking().Where(f => fileIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, cancellationToken);
        var properties = await db.Set<Property>().AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.Name, cancellationToken);
        var leaseIds = documents.Where(d => d.LeaseId is not null).Select(d => d.LeaseId!.Value).Distinct().ToList();
        var (unitNames, leases) = await leaseSource.NamesAsync(leaseIds, cancellationToken);
        var personIds = documents.Where(d => d.PersonId is not null).Select(d => d.PersonId!.Value).Distinct().ToList();
        var people = (await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToListAsync(cancellationToken)).ToDictionary(p => p.Id, p => p.DisplayName);

        return documents.Select(d =>
        {
            var reference = new List<string>();
            if (d.PropertyId is { } o)
            {
                reference.Add(properties.GetValueOrDefault(o, "Objekt"));
            }

            if (d.UnitId is { } e)
            {
                reference.Add(unitNames.GetValueOrDefault(e) ?? "Einheit");
            }

            if (d.LeaseId is { } v)
            {
                reference.Add("Vertrag " + (leases.TryGetValue(v, out var m) ? unitNames.GetValueOrDefault(m) : ""));
            }

            if (d.PersonId is { } p)
            {
                reference.Add(people.GetValueOrDefault(p, "Person"));
            }

            var file = files[d.FileId];
            return new DocumentRow(d.Id, d.FileId, d.Title, d.Category, d.Date, d.ExpiresOn, d.Tags, string.Join(" · ", reference), file.MimeType, file.Size, d.SharedWithTenants, d.SharedWithCaretakers);
        }).ToList();
    }

    private static DocumentInput Data(Document d) => new()
    {
        Title = d.Title,
        Category = d.Category,
        Date = d.Date,
        ExpiresOn = d.ExpiresOn,
        Tags = string.Join(", ", d.Tags),
        Note = d.Note,
        PropertyId = d.PropertyId,
        UnitId = d.UnitId,
        LeaseId = d.LeaseId,
        PersonId = d.PersonId,
        SharedWithTenants = d.SharedWithTenants,
        SharedWithCaretakers = d.SharedWithCaretakers,
    };
}

/// <summary>
/// Which released documents a tenant or caretaker may see. Tenants: documents of their leases and of their
/// person, plus those of the units/properties they currently live in. Caretakers: documents of their assigned properties.
/// The narrowest reference decides: with a person or lease set only these count, a unit only counts without them, a property only
/// without anything narrower (a document of one tenant's lease that also names the house is not for the other tenants of the house).
/// </summary>
internal static class DocumentShares
{
    public static async Task<IQueryable<Document>> VisibleAsync(ElocaroDbContext db, IDocumentLeaseSource leaseSource, ClaimsPrincipal user, DateOnly today, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var none = db.Set<Document>().Where(_ => false);
        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return none;
        }

        var documents = db.Set<Document>().AsNoTracking();
        if (user.IsInRole(Roles.Tenant))
        {
            var personIds = await db.Set<Person>().Where(p => p.UserId == userId).Select(p => p.Id).ToListAsync(cancellationToken);
            if (personIds.Count == 0)
            {
                return none;
            }

            var (leaseIds, unitIds) = leaseSource.TenantScopeOf(personIds, today);
            var propertyIds = db.Set<Unit>().Where(e => unitIds.Contains(e.Id)).Select(e => e.PropertyId);
            // The narrowest reference decides: person or lease, only without them the unit, only without that the property.
            return documents.Where(d => d.SharedWithTenants && (
                (d.PersonId != null && personIds.Contains(d.PersonId.Value))
                || (d.LeaseId != null && leaseIds.Contains(d.LeaseId.Value))
                || (d.PersonId == null && d.LeaseId == null && d.UnitId != null && unitIds.Contains(d.UnitId.Value))
                || (d.PersonId == null && d.LeaseId == null && d.UnitId == null && d.PropertyId != null && propertyIds.Contains(d.PropertyId.Value))));
        }

        if (user.IsInRole(Roles.Caretaker))
        {
            var propertyIds = db.Set<PropertyAssignment>().Where(z => z.UserId == userId).Select(z => z.PropertyId);
            var unitIds = db.Set<Unit>().Where(e => propertyIds.Contains(e.PropertyId)).Select(e => e.Id);
            var leaseIds = leaseSource.LeaseIdsOfUnits(unitIds);
            // The narrowest reference decides here as well (a document of a person is not tied to a property).
            return documents.Where(d => d.SharedWithCaretakers && (
                (d.PersonId == null && d.LeaseId != null && leaseIds.Contains(d.LeaseId.Value))
                || (d.PersonId == null && d.LeaseId == null && d.UnitId != null && unitIds.Contains(d.UnitId.Value))
                || (d.PersonId == null && d.LeaseId == null && d.UnitId == null && d.PropertyId != null && propertyIds.Contains(d.PropertyId.Value))));
        }

        return none;
    }
}

/// <summary>Allows tenants and caretakers to download the files of released documents (<c>/dateien/{id}</c>).</summary>
internal sealed class DocumentFileShare(ElocaroDbContext db, IDocumentLeaseSource leaseSource, TimeProvider clock) : IFileShare
{
    public async Task<bool> IsSharedAsync(Guid fileId, ClaimsPrincipal user, CancellationToken cancellationToken = default) =>
        await (await DocumentShares.VisibleAsync(db, leaseSource, user, GermanTime.Today(clock.GetUtcNow()), cancellationToken)).AnyAsync(d => d.FileId == fileId, cancellationToken);
}

/// <summary>Dashboard: documents whose validity ends within 60 days (e.g. energy certificate, insurance).</summary>
[Module(AppModule.Documents)]
internal sealed class DocumentExpiryTodos(ElocaroDbContext db, TimeProvider clock) : ITodoSource
{
    public async Task<IReadOnlyList<TodoItem>> TodosAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.IsInRole(Roles.Admin) && !user.HasClaim(Permissions.ClaimType, nameof(AccessRight.MasterData)))
        {
            return [];
        }

        var today = GermanTime.Today(clock.GetUtcNow());
        var cutoff = today.AddDays(60);
        var documents = await db.Set<Document>().AsNoTracking().Where(d => d.ExpiresOn != null && d.ExpiresOn <= cutoff).OrderBy(d => d.ExpiresOn).ToListAsync(cancellationToken);
        return documents.Select(d => new TodoItem(
            "Dokumente",
            d.ExpiresOn < today ? $"Abgelaufen: {d.Title}" : $"Läuft ab: {d.Title}",
            $"/verwaltung/dokumente/{d.Id}",
            d.ExpiresOn < today ? Urgency.Urgent : Urgency.Soon,
            "Verlängern bzw. neues Dokument ablegen; das Ablaufdatum am alten Dokument dann entfernen.",
            d.ExpiresOn)).ToList();
    }
}

/// <summary>Documents of the person (directly or via their leases) for the GDPR access request.</summary>
internal sealed class DocumentPersonalData(IDocumentLibrary fileStore) : IPersonalDataSource
{
    public string Section => "documents";

    public async Task<object?> DataAsync(Guid personId, CancellationToken cancellationToken = default)
    {
        var documents = await fileStore.SearchAsync(new DocumentQuery(PersonId: personId), cancellationToken);
        return documents.Count == 0 ? null : documents.Select(d => new { d.Title, Category = d.Category.ToString(), d.Date, d.Reference, StoredFile = $"/dateien/{d.FileId}" }).ToList();
    }
}
