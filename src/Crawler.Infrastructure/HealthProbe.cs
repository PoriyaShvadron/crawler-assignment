namespace Crawler.Infrastructure;

/// <summary>
/// <c>dotnet App.dll --probe http://localhost:8080/health/ready</c> exits 0 when the endpoint answers 2xx, else 1.
/// Lets Docker health-check the services without adding curl or wget to the runtime image.
/// </summary>
public static class HealthProbe
{
    public static async Task<int?> TryRunAsync(string[] args)
    {
        if (args is not ["--probe", var url]) return null;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using var response = await http.GetAsync(url);
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception)
        {
            return 1;
        }
    }
}
