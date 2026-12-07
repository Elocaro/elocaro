using Elocaro.Application.Common;
using Elocaro.Application.Metering;
using Elocaro.Application.Properties;
using Elocaro.Domain.Metering;
using Elocaro.Infrastructure.Receipts.Extraction;
using Elocaro.Integration.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Integration.Tests.Receipts.Extraction;

/// <summary>Choosing the local text recognition for meter photos by configuration.</summary>
public class LocalOcrProviderTests(PostgresFixture postgres)
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeOcr(params OcrLine[] lines) : ILocalOcr
    {
        public Task<IReadOnlyList<OcrLine>> ReadAsync(ReadOnlyMemory<byte> image, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OcrLine>>(lines);
    }

    [Fact]
    public async Task The_local_provider_reads_without_any_external_service_and_checks_the_file_type()
    {
        await using var environment = await InfrastructureEnvironment.CreateAsync(
            postgres,
            new Dictionary<string, string?> { ["MeterPhotoReading:Provider"] = "LocalOcr" },
            services => services.AddSingleton<ILocalOcr>(new FakeOcr(new OcrLine("48213", 0.98, 50), new OcrLine("E-4711", 0.9, 20))));
        await using var scope = environment.Services.CreateAsyncScope();
        var house = (await scope.ServiceProvider.GetRequiredService<IPropertyService>().CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct)).Id!.Value;
        var meter = (await scope.ServiceProvider.GetRequiredService<IMeterService>().CreateAsync(
            house,
            new MeterCreation { Data = new MeterInput { Type = MeterType.Electricity, Name = "Strom", Number = "E-4711" }, InstalledOn = new DateOnly(2025, 1, 1), InitialReading = 0m },
            Ct)).Id!.Value;
        var reader = scope.ServiceProvider.GetRequiredService<IMeterPhotoReading>();

        var result = await reader.ReadAsync(meter, Png, Ct);
        var pdf = await reader.ReadAsync(meter, "%PDF-1.4"u8.ToArray(), Ct);

        Assert.True(reader.Info.Ready);
        Assert.False(reader.Info.SendsToThirdParty);
        Assert.Equal(48213m, result.Value);
        Assert.Contains("JPG oder PNG", pdf.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_setting_the_vision_model_of_the_receipt_provider_stays_in_charge()
    {
        await using var environment = await InfrastructureEnvironment.CreateAsync(postgres);
        await using var scope = environment.Services.CreateAsyncScope();

        var reader = scope.ServiceProvider.GetRequiredService<IMeterPhotoReading>();

        Assert.False(reader.Info.Ready);
    }
}
