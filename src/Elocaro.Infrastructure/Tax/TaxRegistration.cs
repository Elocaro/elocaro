using Elocaro.Application.Admin;
using Elocaro.Application.Tax;
using Elocaro.Infrastructure.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Infrastructure.Tax;

/// <summary>Registrations of the Tax module.</summary>
internal static class TaxRegistration
{
    internal static IServiceCollection AddTaxModule(this IServiceCollection services)
    {
        services.AddScoped<IOptionUsageSource, Tax.TaxOptionUsage>();
        services.AddScoped<IDepreciationService, DepreciationService>();
        services.AddScoped<ILoanService, LoanService>();
        services.AddScoped<IMaintenanceService, MaintenanceService>();
        services.AddScoped<IAnlageVService, AnlageVService>();
        services.AddModuleData<Elocaro.Domain.Tax.Loan>(AppModule.Tax);
        services.AddModuleData<Elocaro.Domain.Tax.PropertyAcquisition>(AppModule.Tax);
        return services;
    }
}
