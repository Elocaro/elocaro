namespace Elocaro.Application.People;

/// <summary>
/// Extension point for business modules: in which role a person appears (tenant, guarantor, ticket ...). Determines the
/// role display, prevents deletion and provides the end of the last relationship for the retention period.
/// </summary>
public interface IPersonReference
{
    Task<IReadOnlyList<PersonRelation>> ReferencesAsync(IReadOnlyCollection<Guid> personIds, CancellationToken cancellationToken = default);
}

/// <param name="Role">E.g. "Mieter", "Bürge".</param>
/// <param name="Description">E.g. "Wohnung 1, Lindenweg 3 (seit 01.03.2026)".</param>
/// <param name="Active">Is the relationship still ongoing (e.g. lease not ended)?</param>
/// <param name="EndsOn">End of the relationship; basis of the retention period.</param>
/// <param name="Kind">Typed kind of the relationship; the portal role of a new access follows from it, not from the display text <paramref name="Role"/>.</param>
public sealed record PersonRelation(Guid PersonId, string Role, string Description, bool Active, DateOnly? EndsOn, string? Link = null, PersonRelationKind Kind = PersonRelationKind.Other);

/// <summary>Kinds of relationships the portal role of a person depends on.</summary>
public enum PersonRelationKind
{
    Other = 0,

    /// <summary>Party of a lease (tenant or guarantor).</summary>
    LeaseParty = 1,

    /// <summary>Owner of a property.</summary>
    PropertyOwner = 2,
}

/// <summary>Extension point for the GDPR: each module provides the data stored about the person and removes it when the person is anonymized.</summary>
public interface IPersonalDataSource
{
    /// <summary>Section name in the response, e.g. "mietvertraege".</summary>
    string Section { get; }

    /// <returns>Serializable data, or <c>null</c> if the module stores nothing about the person.</returns>
    Task<object?> DataAsync(Guid personId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes what identifies the person from the records of the module (called inside the transaction of the anonymization).
    /// Update in bulk (<c>ExecuteUpdate</c>), so that the old values do not end up in the change log.
    /// </summary>
    /// <returns>Ids of the affected records; their old values in the change log are removed as well.</returns>
    Task<IReadOnlyCollection<Guid>> AnonymizeAsync(PersonIdentity person, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyCollection<Guid>>([]);
}

/// <summary>What the records of a module can carry of a person who is being anonymized.</summary>
/// <param name="Names">Spellings of the name, the longest first.</param>
public sealed record PersonIdentity(Guid PersonId, Guid? UserId, IReadOnlyList<string> Names)
{
    /// <summary>Text that takes the place of a removed name or text.</summary>
    public const string Placeholder = "(anonymisiert)";
}
