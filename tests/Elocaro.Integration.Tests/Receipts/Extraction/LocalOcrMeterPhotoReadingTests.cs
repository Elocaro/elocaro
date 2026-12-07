using System.Net;
using System.Text;
using Elocaro.Application.Receipts;
using Elocaro.Domain.Metering;
using Elocaro.Infrastructure.Receipts.Extraction;
using Microsoft.Extensions.Options;

namespace Elocaro.Integration.Tests.Receipts.Extraction;

/// <summary>The local text recognition for meter photos: choosing the reading among the lines and talking to the service.</summary>
public class LocalOcrMeterPhotoReadingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OcrLine Line(string text, double score = 0.97, double height = 40) => new(text, score, height);

    [Fact]
    public void The_tallest_number_is_the_reading_and_the_meter_number_is_not()
    {
        var result = LocalOcrMeterPhotoReading.Pick([Line("W-4711", height: 18), Line("00123,456", height: 60), Line("m3", height: 12)], "W-4711", MeasurementUnit.CubicMeters);

        Assert.Null(result.Error);
        Assert.Equal(123.456m, result.Value);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void A_line_with_the_meter_number_is_never_taken_as_the_reading()
    {
        var result = LocalOcrMeterPhotoReading.Pick([Line("4711 0815", height: 90), Line("2345,6", height: 30)], "47110815", MeasurementUnit.KilowattHours);

        Assert.Equal(2345.6m, result.Value);
    }

    [Theory]
    [InlineData("1 2 3 4 5", 12345)]
    [InlineData("1.234,5 kWh", 1234.5)]
    [InlineData("1234.5", 1234.5)]
    [InlineData("007", 7)]
    public void Spaces_and_separators_are_understood(string text, double expected)
    {
        var result = LocalOcrMeterPhotoReading.Pick([Line(text)], "X", MeasurementUnit.KilowattHours);

        Assert.Equal((decimal)expected, result.Value);
    }

    [Fact]
    public void Doubtful_and_ambiguous_values_come_with_a_warning()
    {
        var unsure = LocalOcrMeterPhotoReading.Pick([Line("12345,6", score: 0.6)], "X", MeasurementUnit.CubicMeters);
        var ambiguous = LocalOcrMeterPhotoReading.Pick([Line("12345,6", height: 60), Line("98765", height: 50)], "X", MeasurementUnit.CubicMeters);

        Assert.Contains(unsure.Warnings, w => w.Contains("unsicher", StringComparison.Ordinal));
        Assert.Contains(ambiguous.Warnings, w => w.Contains("mehrere Zahlen", StringComparison.Ordinal));
    }

    [Fact]
    public void Missing_decimals_of_a_water_meter_are_pointed_out_but_not_for_electricity()
    {
        var water = LocalOcrMeterPhotoReading.Pick([Line("00123456")], "X", MeasurementUnit.CubicMeters);
        var electricity = LocalOcrMeterPhotoReading.Pick([Line("00123456")], "X", MeasurementUnit.KilowattHours);

        Assert.Contains(water.Warnings, w => w.Contains("Nachkommastellen", StringComparison.Ordinal));
        Assert.Empty(electricity.Warnings);
    }

    [Fact]
    public void Without_digits_there_is_no_value()
    {
        var result = LocalOcrMeterPhotoReading.Pick([Line("Zähler"), Line("5")], "X", MeasurementUnit.CubicMeters);

        Assert.Null(result.Value);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task The_service_answer_is_read_and_a_photo_it_cannot_open_is_reported()
    {
        var answers = new Queue<HttpResponseMessage>(
        [
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"lines\":[{\"text\":\"48213\",\"score\":0.98,\"height\":51.5}]}", Encoding.UTF8, "application/json") },
            new HttpResponseMessage(HttpStatusCode.UnprocessableEntity),
        ]);
        var handler = new FakeHttpHandler(_ => answers.Dequeue());
        using var http = new HttpClient(handler);
        var ocr = new HttpLocalOcr(http, Options.Create(new MeterPhotoReadingOptions { Ocr = { BaseUrl = new Uri("http://ocr.test:8080/") } }));

        var lines = await ocr.ReadAsync(new byte[] { 1, 2, 3 }, Ct);
        var error = await Assert.ThrowsAsync<ExtractionException>(() => ocr.ReadAsync(new byte[] { 1 }, Ct));

        var line = Assert.Single(lines);
        Assert.Equal("48213", line.Text);
        Assert.Equal(51.5, line.Height);
        Assert.Contains("nicht öffnen", error.Message, StringComparison.Ordinal);
        Assert.All(handler.Requests, r => Assert.Equal(new Uri("http://ocr.test:8080/read"), r.Url));
    }

    [Fact]
    public async Task An_unreachable_or_failing_service_gives_a_hint_instead_of_an_exception()
    {
        var down = new FakeHttpHandler(_ => throw new HttpRequestException("refused"));
        var broken = FakeHttpHandler.Status(HttpStatusCode.InternalServerError);
        foreach (var handler in new[] { down, broken })
        {
            using var http = new HttpClient(handler);
            var ocr = new HttpLocalOcr(http, Options.Create(new MeterPhotoReadingOptions()));

            var error = await Assert.ThrowsAsync<ExtractionException>(() => ocr.ReadAsync(new byte[] { 1 }, Ct));

            Assert.Equal(HttpLocalOcr.Unavailable, error.Message);
        }
    }
}
