using Elocaro.Application.Audit;
using Elocaro.Domain.Common;
using Elocaro.Infrastructure.Persistence;
using Elocaro.Integration.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Integration.Tests.Persistence;

public class EntityNameTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Every_record_type_has_a_german_name_for_the_activity_list()
    {
        await using var environment = await InfrastructureEnvironment.CreateAsync(postgres);
        await using var scope = environment.Services.CreateAsyncScope();
        var model = scope.ServiceProvider.GetRequiredService<ElocaroDbContext>().Model;

        var missing = model.GetEntityTypes().Select(t => t.ClrType).Where(t => typeof(Entity).IsAssignableFrom(t))
            .Select(t => t.Name).Where(n => !EntityNames.IsKnown(n)).Order(StringComparer.Ordinal).ToList();

        Assert.Empty(missing);
    }
}
