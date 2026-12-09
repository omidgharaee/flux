using System.Text.Json;
using Microsoft.Win32;

namespace DownloadManager.App;

internal static class BrowserHostRegistration
{
    private const string HostName = "com.flux.downloadmanager";
    private const string ExtensionId = "bhcpnjjgcelccaoikjjjkhelmchpipje";
    public static bool Registered { get; private set; }
    public static void TryRegister()
    {
        var host = Path.Combine(AppContext.BaseDirectory, "BrowserBridge", "DownloadManager.BrowserBridge.exe");
        if (!File.Exists(host)) return;
        try
        {
            var folder = Path.Combine(FileSystem.AppDataDirectory, "BrowserIntegration");
            Directory.CreateDirectory(folder);
            using (var settingsKey = Registry.CurrentUser.CreateSubKey(@"Software\FluxDownloadManager"))
                settingsKey.SetValue("StateDirectory", FileSystem.AppDataDirectory);
            var manifest = Path.Combine(folder, HostName + ".json");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new
            {
                name = HostName, description = "Flux browser download bridge", path = host,
                type = "stdio", allowed_origins = new[] { $"chrome-extension://{ExtensionId}/" }
            }, new JsonSerializerOptions { WriteIndented = true }));
            foreach (var browser in new[] { @"Software\Google\Chrome", @"Software\Microsoft\Edge" })
            {
                using var key = Registry.CurrentUser.CreateSubKey(browser + @"\NativeMessagingHosts\" + HostName);
                key.SetValue("", manifest);
            }
            Registered = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Registered = false;
        }
        EnsureStartupUsesTrayFlag();
    }

    private static void EnsureStartupUsesTrayFlag()
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath)) return;
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (runKey?.GetValue("Flux Download Manager") is not string existing) return;
            var trimmed = existing.Trim();
            var quotedExe = $"\"{processPath}\"";
            if (string.Equals(trimmed, quotedExe, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, processPath, StringComparison.OrdinalIgnoreCase))
            {
                runKey.SetValue("Flux Download Manager", quotedExe + " --startup", RegistryValueKind.String);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}
