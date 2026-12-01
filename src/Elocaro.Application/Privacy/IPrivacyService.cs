using Elocaro.Application.Common;

namespace Elocaro.Application.Privacy;

/// <summary>GDPR: data access request (Art. 15) and deletion/anonymization after the retention period (Art. 17).</summary>
public interface IPrivacyService
{
    /// <summary>All data stored about the person as JSON (UTF-8). The retrieval is logged.</summary>
    Task<byte[]?> AccessReportAsync(Guid personId, CancellationToken cancellationToken = default);

    /// <summary>Persons whose data is no longer needed (suggestion only, nothing happens automatically).</summary>
    Task<IReadOnlyList<AnonymizationSuggestion>> SuggestionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The first day on which the person may be anonymized because the retention period of the last relation has expired
    /// (<c>null</c> = no restriction by a period: no relation, an active one - that blocks otherwise - or none with an end date).
    /// </summary>
    Task<DateOnly?> EarliestAnonymizationAsync(Guid personId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently removes name, contact data, addresses, IBANs and the values in the change log, and deletes the user account
    /// (ending its sessions). Only possible without active references (e.g. running leases) and after the retention period.
    /// </summary>
    Task<Result> AnonymizeAsync(Guid personId, CancellationToken cancellationToken = default);
}

public sealed record AnonymizationSuggestion(Guid PersonId, string DisplayName, string Reason, DateOnly? LastRelation);
