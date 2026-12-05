namespace Elocaro.Application.Admin;

/// <summary>
/// A module reports how much data it holds, so switching it off can say what becomes unreachable. The module state only collects
/// the answers and knows none of the modules.
/// </summary>
public interface IModuleDataSource
{
    AppModule Module { get; }

    Task<int> CountAsync(CancellationToken cancellationToken = default);
}
