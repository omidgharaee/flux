using System.Net;
using System.Text.Json;
using DownloadManager.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class AppUpdateTests
{
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test)
    {
        var installerBytes = "MZ-FLUX-INSTALLER-FIXTURE-PAYLOAD"u8.ToArray();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(installerBytes));
        var mode = "release-with-asset";

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();

        var origin = "";
        app.Run(async context =>
        {
            var path = context.Request.Path.Value ?? "/";
            if (path == "/repos/omidgharaee/flux/releases/latest")
            {
                if (mode == "tags-only")
                {
                    context.Response.StatusCode = 404;
                    return;
                }
                var tag = mode == "uptodate" ? "v1.0.0" : "v1.1.0";
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    tag_name = tag,
                    body = "Release notes for " + tag,
                    html_url = $"https://github.com/omidgharaee/flux/releases/tag/{tag}",
                    assets = new[]
                    {
                        new { name = mode == "wrong-name" ? "Other.exe" : "Flux-Installer.exe", size = installerBytes.LongLength,
                              digest = mode == "missing-digest" ? null : "sha256:" + hash,
                              browser_download_url = (mode == "wrong-host" ? "https://example.org" : origin) + $"/omidgharaee/flux/releases/download/{tag}/Flux-Installer.exe" }
                    }
                }));
                return;
            }
            if (path == "/repos/omidgharaee/flux/tags")
            {
                context.Response.ContentType = "application/json";
                var tags = mode switch
                {
                    "rc" => new[] { new { name = "v1.2.0-rc1" } },
                    "bare-tag" => new[] { new { name = "v1.2.0" } },
                    "tags-only" => new[] { new { name = "v1.2.0" }, new { name = "v1.0.0" } },
                    "uptodate" => new[] { new { name = "v1.0.0" } },
                    _ => new[] { new { name = "v1.1.0" }, new { name = "v1.0.0" } }
                };
                await context.Response.WriteAsync(JsonSerializer.Serialize(tags));
                return;
            }
            if (path.StartsWith("/repos/omidgharaee/flux/releases/tags/", StringComparison.Ordinal))
            {
                context.Response.StatusCode = 404;
                return;
            }
            if (path == "/omidgharaee/flux/releases/download/v1.1.0/Flux-Installer.exe")
            {
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = installerBytes.LongLength;
                await context.Response.Body.WriteAsync(installerBytes);
                return;
            }
            context.Response.StatusCode = 404;
        });

        await app.StartAsync();
        var port = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        origin = $"http://127.0.0.1:{port}";

        try
        {
            await test("AppUpdater parses SemVer tags, normalizes daily check time, and resolves GitHub releases and tags", async () =>
            {
                Check(AppUpdater.TryParseVersion("v1.0.0", out var v100) && v100 == new Version(1, 0, 0), "Failed to parse v1.0.0");
                Check(AppUpdater.TryParseVersion("refs/tags/v2.3.4-rc1", out var v234) && v234 == new Version(2, 3, 4), "Failed to parse ref tag");
                Check(!AppUpdater.TryParseVersion("not-a-version", out _), "Accepted invalid version");
                Check(AppUpdater.TryNormalizeCheckTime("9:05", out var t) && t == "09:05", "Failed to normalize 9:05");
                Check(!AppUpdater.TryNormalizeCheckTime("25:99", out _), "Accepted invalid check time");

                using var http = new HttpClient();

                mode = "release-with-asset";
                var update = await AppUpdater.CheckForUpdatesAsync("1.0.0", http, CancellationToken.None, origin);
                Check(update.HasUpdate && update.TagName == "v1.1.0" && update.LatestVersion == "1.1.0", "Expected update v1.1.0");
                Check(update.AssetName == "Flux-Installer.exe" && update.AssetSize == installerBytes.LongLength, "Expected Flux-Installer.exe asset");
                Check(update.DownloadUrl == origin + "/omidgharaee/flux/releases/download/v1.1.0/Flux-Installer.exe", "Unexpected download URL: " + update.DownloadUrl);

                Check(update.Sha256 == hash && !AppUpdater.IsOfficialInstaller(update), "Expected local test release only");
                foreach (var candidate in new[] { "rc", "bare-tag" })
                {
                    mode = candidate;
                    var stable = await AppUpdater.CheckForUpdatesAsync("1.0.0", http, default, origin);
                    Check(stable.TagName == "v1.1.0" && stable.DownloadUrl == update.DownloadUrl, "Lost stable installer");
                }
                foreach (var invalid in new[] { "wrong-host", "wrong-name", "missing-digest" })
                {
                    mode = invalid;
                    var blocked = await AppUpdater.CheckForUpdatesAsync("1.0.0", http, default, origin);
                    Check(blocked.DownloadUrl == null, "Accepted invalid installer: " + invalid);
                }
                Check(AppUpdater.IsOfficialInstaller(update with
                {
                    DownloadUrl = "https://github.com/omidgharaee/flux/releases/download/v1.1.0/Flux-Installer.exe"
                }), "Official installer was rejected");
                mode = "uptodate";
                var same = await AppUpdater.CheckForUpdatesAsync("1.0.0", http, CancellationToken.None, origin);
                Check(!same.HasUpdate && same.TagName == "v1.0.0", "Expected no update for v1.0.0");

                mode = "tags-only";
                var tagOnly = await AppUpdater.CheckForUpdatesAsync("1.0.0", http, CancellationToken.None, origin);
                Check(tagOnly.HasUpdate && tagOnly.TagName == "v1.2.0" && tagOnly.DownloadUrl == null, "Expected tag-only update v1.2.0");
            });

            await test("Incorrect update digest blocks publication and removes the unusable partial", async () =>
            {
                var opts = new EngineOptions(Path.Combine(root, "bad-update", "db"), Path.Combine(root, "bad-update", "files"));
                await using var engine = new DownloadEngine(opts);
                var id = await engine.AddAsync(new(origin + "/omidgharaee/flux/releases/download/v1.1.0/Flux-Installer.exe",
                    IsAppUpdate: true, AppUpdateVersion: "v1.1.0", UpdateSha256: new string('0', 64)));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (engine.GetDownloads().Single().Status is not (DownloadStatus.Failed or DownloadStatus.Completed))
                    await Task.Delay(25, timeout.Token);
                var job = engine.GetDownloads().Single();
                Check(job.Status == DownloadStatus.Failed && !File.Exists(job.DestinationPath), "Bad installer published");
                Check(!File.Exists(Path.Combine(opts.DefaultDownloadDirectory, ".flux-partials", id.ToString("N") + ".part")),
                    "Damaged installer could be reused");
            });

            await test("App update settings and IsAppUpdate download metadata persist across restart and fire DownloadCompleted", async () =>
            {
                var options = new EngineOptions(Path.Combine(root, "app-update", "state"), Path.Combine(root, "app-update", "files"));
                Guid updateJobId;
                DownloadSnapshot? completedSnap = null;
                var completedTcs = new TaskCompletionSource<DownloadSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);

                mode = "release-with-asset";
                await using (var engine = new DownloadEngine(options))
                {
                    await engine.InitializeAsync();
                    engine.DownloadCompleted += snap => { if (snap.IsAppUpdate) completedTcs.TrySetResult(snap); };

                    var invalidRejected = false;
                    try { await engine.UpdateSettingsAsync(engine.Settings with { AutoUpdateCheckTime = "99:99" }); }
                    catch (ArgumentException) { invalidRejected = true; }
                    Check(invalidRejected, "Invalid update check time was not rejected");

                    await engine.UpdateSettingsAsync(engine.Settings with
                    {
                        AutoCheckUpdates = false,
                        AutoUpdateCheckTime = "14:30",
                        AutoDownloadUpdates = true
                    });

                    var checkedInfo = await engine.CheckForUpdatesAsync("1.0.0", CancellationToken.None, origin);
                    Check(checkedInfo.HasUpdate && checkedInfo.DownloadUrl != null, "Engine CheckForUpdatesAsync failed");

                    updateJobId = await engine.AddAsync(new DownloadRequest(
                        checkedInfo.DownloadUrl!,
                        FileName: "Flux-Installer-v1.1.0.exe",
                        IsAppUpdate: true,
                        AppUpdateVersion: checkedInfo.TagName, UpdateSha256: checkedInfo.Sha256));

                    completedSnap = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    Check(completedSnap.Id == updateJobId && completedSnap.IsAppUpdate && completedSnap.AppUpdateVersion == "v1.1.0",
                        "Completed snapshot missing AppUpdate metadata");
                    Check((await File.ReadAllBytesAsync(completedSnap.DestinationPath)).SequenceEqual(installerBytes),
                        "Downloaded update payload mismatch");
                }

                await using (var restored = new DownloadEngine(options))
                {
                    await restored.InitializeAsync();
                    Check(!restored.Settings.AutoCheckUpdates &&
                          restored.Settings.AutoUpdateCheckTime == "14:30" &&
                          restored.Settings.AutoDownloadUpdates,
                        "Update settings did not survive restart");
                    var restoredJob = restored.GetDownloads().Single(d => d.Id == updateJobId);
                    Check(restoredJob.UpdateSha256 == hash, "Lost update hash");
                    await File.AppendAllTextAsync(restoredJob.DestinationPath, "changed");
                    using var changed = File.OpenRead(restoredJob.DestinationPath);
                    bool rejected = false;
                    try { await AppUpdater.VerifyInstallerAsync(changed, restoredJob.UpdateSha256); }
                    catch (InvalidDataException) { rejected = true; }
                    Check(rejected, "Tampered update passed verification");
                    Check(restoredJob.IsAppUpdate && restoredJob.AppUpdateVersion == "v1.1.0",
                        "Download IsAppUpdate metadata did not survive restart");
                }
            });
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
