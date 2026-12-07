using Elocaro.Ocr;

// Health check of the container (the runtime image has no wget or curl): "dotnet Elocaro.Ocr.dll healthcheck".
if (args is ["healthcheck"])
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    try
    {
        using var response = await client.GetAsync(new Uri("http://127.0.0.1:8080/health"));
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (HttpRequestException)
    {
        return 1;
    }
    catch (TaskCanceledException)
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);
// Every request (health check every 30 s) would otherwise fill the log at Information level.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = OcrApi.MaxPhotoBytes);
builder.Services.AddSingleton<OcrEngine>();

var app = builder.Build();
app.MapOcrApi();
await app.RunAsync();
return 0;

public partial class Program;
