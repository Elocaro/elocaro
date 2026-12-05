using Elocaro.Application.Common;
using Elocaro.Domain.Tax;

namespace Elocaro.Application.Tax;

/// <summary>Anlage V evaluation per property and year (cash-basis principle, § 11 EStG) and the line mapping per tax year.</summary>
public interface IAnlageVService
{
    /// <summary>The evaluation; <c>null</c> if the property does not exist.</summary>
    /// <param name="surplusForecastPositive">Total surplus forecast is positive: with a rent of 50 % to below 66 % of the local rent the expenses stay fully deductible. <c>null</c>: as saved for the year.</param>
    Task<AnlageVReport?> GetAsync(Guid propertyId, int year, bool? surplusForecastPositive = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The evaluation for one owner: all amounts times the share of the person in the year (weighted by days). <c>null</c> if the
    /// property does not exist or the person did not own it in the year. Amounts are rounded to the cent per posting.
    /// </summary>
    Task<AnlageVReport?> GetForOwnerAsync(Guid propertyId, int year, Guid ownerPersonId, bool? surplusForecastPositive = null, CancellationToken cancellationToken = default);

    /// <summary>Saves the local comparative rent (per year, including allocable costs) of a property and year; <c>null</c> removes it.</summary>
    Task<Result> SaveLocalRentAsync(Guid propertyId, int year, decimal? annualRent, CancellationToken cancellationToken = default);

    /// <summary>Saves the surplus forecast with the local rent of the year; without a saved rent it has no effect and nothing is stored.</summary>
    Task<Result> SaveForecastAsync(Guid propertyId, int year, bool positive, CancellationToken cancellationToken = default);

    /// <summary>Lines of the form for a year: stored values, otherwise the built-in placeholders.</summary>
    Task<IReadOnlyList<LineMappingRow>> GetMappingAsync(int year, CancellationToken cancellationToken = default);

    Task<Result> SaveMappingAsync(int year, IReadOnlyDictionary<AnlageVCategory, int> lines, CancellationToken cancellationToken = default);
}

/// <param name="LocalRent">Local comparative rent per year, if entered.</param>
/// <param name="RentPercent">Actual rent (base rent and allocated costs) as a percentage of the local rent.</param>
public sealed record AnlageVReport(Guid PropertyId, string PropertyName, int Year, AnlageVResult Result, IReadOnlyList<string> Warnings, decimal? LocalRent = null, decimal? RentPercent = null)
{
    /// <summary>Set for the evaluation of one owner.</summary>
    public string? OwnerName { get; init; }

    public decimal? OwnerSharePercent { get; init; }

    /// <summary>The surplus forecast the evaluation was calculated with.</summary>
    public bool SurplusForecastPositive { get; init; }

    /// <summary>The notes among <see cref="Warnings"/> that concern the owner; the others are work for the administration.</summary>
    public IReadOnlyList<string> OwnerNotes { get; init; } = [];
}

public sealed record LineMappingRow(AnlageVCategory Category, AnlageVSection Section, string Label, int LineNumber, bool IsDefault);
