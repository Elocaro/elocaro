using Elocaro.Application.Admin;
using Elocaro.Application.Bank;
using Elocaro.Application.Receipts;
using Elocaro.Application.Tax;
using Elocaro.Application.Todos;
using Elocaro.Infrastructure.Bank.FinTs;
using Elocaro.Infrastructure.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Infrastructure.Bank;

/// <summary>Registrations of the Bank module.</summary>
internal static class BankRegistration
{
    internal static IServiceCollection AddBankModule(this IServiceCollection services)
    {
        services.AddScoped<IBankService, BankService>();
        services.AddSingleton<FinTsSessions>();
        services.AddScoped<IFinTsService, FinTsService>();
        services.AddScoped<IPaymentAssignment, PaymentAssignment>();
        services.AddScoped<IReceiptTransactions, ReceiptTransactions>();
        services.AddScoped<IMatchRules, MatchRules>();
        services.AddScoped<ILoanBookings, LoanBookings>();
        services.AddScoped<ITodoSource, BankTodos>();
        services.AddModuleData<Elocaro.Domain.Bank.BankAccount>(AppModule.Bank);
        return services;
    }
}
