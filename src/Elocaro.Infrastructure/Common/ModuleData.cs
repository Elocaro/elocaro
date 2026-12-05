using Elocaro.Application.Admin;
using Elocaro.Domain.Common;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Infrastructure.Common;

/// <summary>Counts the rows of the entity that stands for a module's data.</summary>
internal sealed class ModuleData<TEntity>(ElocaroDbContext db, AppModule module) : IModuleDataSource
    where TEntity : Entity
{
    public AppModule Module => module;

    public Task<int> CountAsync(CancellationToken cancellationToken = default) => db.Set<TEntity>().CountAsync(cancellationToken);
}

internal static class ModuleDataRegistration
{
    internal static IServiceCollection AddModuleData<TEntity>(this IServiceCollection services, AppModule module)
        where TEntity : Entity =>
        services.AddScoped<IModuleDataSource>(provider => new ModuleData<TEntity>(provider.GetRequiredService<ElocaroDbContext>(), module));
}
