using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace WindowsSystemMonitor.App;

public sealed record UpdateCheckResult(bool UpdateAvailable, string CurrentVersion, string LatestVersion, string ReleaseUrl, string ReleaseNotes, string Message);

public static class UpdateService
{
    private const string ReleasesApi = "https://api.github.com/repos/detikykyryzu-alt/Windows-System-Monitor/releases/latest";
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsSystemMonitor-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var current = GetCurrentVersion();
        try
        {
            using var response = await Client.GetAsync(ReleasesApi, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new(false, current, current, "https://github.com/detikykyryzu-alt/Windows-System-Monitor/releases", "",
                    "GitHub не предоставил доступ к Releases. Репозиторий может быть приватным либо релиз ещё не опубликован.");

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            var tag = root.TryGetProperty("tag_name", out var tagValue) ? tagValue.GetString() ?? "" : "";
            var url = root.TryGetProperty("html_url", out var urlValue) ? urlValue.GetString() ?? "" : "";
            var notes = root.TryGetProperty("body", out var bodyValue) ? bodyValue.GetString() ?? "" : "";
            var latest = NormalizeVersion(tag);
            var installed = NormalizeVersion(current);
            var available = Version.TryParse(latest, out var latestVersion) &&
                            Version.TryParse(installed, out var installedVersion) &&
                            latestVersion > installedVersion;
            return new(available, current, tag, url, notes,
                available ? $"Доступна новая версия {tag}." : $"Установлена актуальная версия ({current}).");
        }
        catch (HttpRequestException)
        {
            return new(false, current, current, "", "", "Не удалось связаться с GitHub. Проверьте подключение к интернету и доступность репозитория.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, current, current, "", "", "Проверка обновлений превысила время ожидания.");
        }
        catch (JsonException)
        {
            return new(false, current, current, "", "", "GitHub вернул ответ, который не удалось обработать.");
        }
    }

    public static string GetCurrentVersion()
    {
        var info = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) return info.Split('+')[0];
        return Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.1.0";
    }

    private static string NormalizeVersion(string value)
    {
        var normalized = value.Trim().TrimStart('v', 'V');
        var suffix = normalized.IndexOf('-', StringComparison.Ordinal);
        return suffix >= 0 ? normalized[..suffix] : normalized;
    }
}
