using Elocaro.Application.Common;
using Elocaro.Application.Metering;
using Elocaro.Application.Properties;
using Elocaro.Domain.Metering;
using Elocaro.Infrastructure.Receipts.Extraction;
using Elocaro.Integration.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Integration.Tests.Receipts.Extraction;

/// <summary>Reading a meter photo with a fake provider server: request, interpretation, warnings and data protection.</summary>
public class MeterPhotoReadingTests(PostgresFixture postgres)
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Claude(bool consent = true) => new()
    {
        ["ReceiptExtraction:Provider"] = "Claude",
        ["ReceiptExtraction:AcceptExternalProcessing"] = consent ? "true" : "false",
        ["ReceiptExtraction:Claude:ApiKey"] = "sk-ant-meter-secret",
        ["ReceiptExtraction:Claude:BaseUrl"] = "https://claude.test/",
    };

    private async Task<(InfrastructureEnvironment Environment, Guid Meter)> SetupAsync(Dictionary<string, string?>? configuration, FakeHttpHandler handler)
    {
        var environment = await InfrastructureEnvironment.CreateAsync(postgres, configuration, services =>
        {
            services.AddHttpClient<ClaudeReceiptExtractor>().ConfigurePrimaryHttpMessageHandler(() => handler);
            services.AddHttpClient<OllamaReceiptExtractor>().ConfigurePrimaryHttpMessageHandler(() => handler);
        });
        await using var scope = environment.Services.CreateAsyncScope();
        var house = (await scope.ServiceProvider.GetRequiredService<IPropertyService>().CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct)).Id!.Value;
        var meter = await scope.ServiceProvider.GetRequiredService<IMeterService>().CreateAsync(
            house,
            new MeterCreation { Data = new MeterInput { Type = MeterType.ColdWater, Name = "Kaltwasser", Number = "W-4711" }, InstalledOn = new DateOnly(2025, 1, 1), InitialReading = 0m },
            Ct);
        Assert.True(meter.Succeeded, string.Join(' ', meter.Errors));
        return (environment, meter.Id!.Value);
    }

    private static async Task<MeterPhotoResult> ReadAsync(InfrastructureEnvironment environment, Guid meter, byte[] photo)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IMeterPhotoReading>().ReadAsync(meter, photo, Ct);
    }

    [Fact]
    public async Task The_reading_is_taken_from_the_answer_and_a_doubtful_value_and_a_foreign_number_are_warned_about()
    {
        var handler = FakeHttpHandler.Json(FakeHttpHandler.ClaudeToolResponse(new { reading = "123,456", meter_number = "9999", confidence = 0.5 }));
        var (environment, meter) = await SetupAsync(Claude(), handler);
        await using var _ = environment;

        var result = await ReadAsync(environment, meter, Jpeg);

        Assert.Null(result.Error);
        Assert.Equal(123.456m, result.Value);
        Assert.Contains(result.Warnings, w => w.Contains("unsicher", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("9999", StringComparison.Ordinal));
        var body = Assert.Single(handler.Requests).Json();
        Assert.Equal("record_meter_reading", body.GetProperty("tool_choice").GetProperty("name").GetString());
        Assert.Equal("image/jpeg", body.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("source").GetProperty("media_type").GetString());
    }

    [Fact]
    public async Task A_local_model_answering_in_text_is_read_and_an_unreadable_photo_gives_no_value()
    {
        var answers = new Queue<string>(["{\"reading\": 42.5, \"meter_number\": \"4711\", \"confidence\": 0.95}", "{\"reading\": null, \"confidence\": 0.1}"]);
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage { Content = new StringContent(FakeHttpHandler.OllamaResponse(answers.Dequeue())) });
        var (environment, meter) = await SetupAsync(new() { ["ReceiptExtraction:Provider"] = "Ollama", ["ReceiptExtraction:Ollama:BaseUrl"] = "http://ollama.test:11434/" }, handler);
        await using var _ = environment;

        var read = await ReadAsync(environment, meter, Jpeg);
        var unreadable = await ReadAsync(environment, meter, Jpeg);

        Assert.Equal(42.5m, read.Value);
        Assert.Empty(read.Warnings);
        Assert.Null(unreadable.Value);
        Assert.NotNull(unreadable.Error);
    }

    [Fact]
    public async Task Nothing_is_sent_without_consent_or_for_another_file_type()
    {
        var handler = FakeHttpHandler.Json("{}");
        var (environment, meter) = await SetupAsync(Claude(consent: false), handler);
        await using var _ = environment;
        Assert.NotNull((await ReadAsync(environment, meter, Jpeg)).Error);

        var (ready, other) = await SetupAsync(Claude(), handler);
        await using var __ = ready;
        Assert.Contains("JPG oder PNG", (await ReadAsync(ready, other, "%PDF-1.4"u8.ToArray())).Error, StringComparison.Ordinal);

        Assert.Empty(handler.Requests);
    }
}
