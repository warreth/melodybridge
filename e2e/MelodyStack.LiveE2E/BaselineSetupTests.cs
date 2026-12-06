using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

/// <summary>
/// Builds the reusable Jellyfin baseline once: a real server that has been
/// through its own startup wizard, has an admin user, an API key and an
/// empty Music library, and has been restarted cleanly. Later runs copy
/// that snapshot instead of repeating first-boot migrations.
/// </summary>
[TestFixture]
[Category("LiveE2E")]
public sealed class BaselineSetupTests
{
    private const string AdminUser = "e2eadmin";
    private const string AdminPassword = "e2e-Passw0rd!";
    private const string AppName = "MelodyStackE2E";

    [Test]
    public async Task CreateJellyfinBaseline()
    {
        if (!string.Equals(E2E.Optional("E2E_MODE"), "baseline", StringComparison.OrdinalIgnoreCase))
            Assert.Ignore("Baseline creation runs only with E2E_MODE=baseline.");

        var bin = E2E.Required("E2E_JELLYFIN_BIN");
        var baselineDir = E2E.Required("E2E_BASELINE_DIR");
        var work = E2E.Required("E2E_BASELINE_WORK");
        var port = int.Parse(E2E.Optional("E2E_BASELINE_PORT") ?? "18110");
        var ffmpeg = E2E.Optional("E2E_FFMPEG") ?? "/usr/bin/ffmpeg";
        var logPath = Path.Combine(work, "baseline-jellyfin.log");
        var baseUri = new Uri($"http://127.0.0.1:{port}");

        E2E.Section("Creating the Jellyfin baseline");
        E2E.Log($"Jellyfin binary: {bin}");
        E2E.Log($"Work folder: {work}");

        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        var data = Path.Combine(work, "data");
        var config = Path.Combine(work, "config");
        var cache = Path.Combine(work, "cache");
        var logs = Path.Combine(work, "log");
        var music = Path.Combine(work, "music");
        foreach (var folder in new[] { data, config, cache, logs, music })
            Directory.CreateDirectory(folder);

        // The port is read from network.xml before the first boot. Jellyfin
        // writes the file itself after the wizard; seeding it keeps the
        // baseline off the default 8096 port.
        File.WriteAllText(Path.Combine(config, "network.xml"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <NetworkConfiguration xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <BaseUrl />
              <EnableHttps>false</EnableHttps>
              <RequireHttps>false</RequireHttps>
              <InternalHttpPort>{port}</InternalHttpPort>
              <InternalHttpsPort>{port + 1}</InternalHttpsPort>
              <PublicHttpPort>{port}</PublicHttpPort>
              <PublicHttpsPort>{port + 1}</PublicHttpsPort>
              <AutoDiscovery>false</AutoDiscovery>
              <EnableUPnP>false</EnableUPnP>
              <EnableIPv4>true</EnableIPv4>
              <EnableIPv6>false</EnableIPv6>
              <EnableRemoteAccess>false</EnableRemoteAccess>
              <IgnoreVirtualInterfaces>true</IgnoreVirtualInterfaces>
              <EnablePublishedServerUriByRequest>false</EnablePublishedServerUriByRequest>
            </NetworkConfiguration>
            """);

        var server = new JellyfinHost(bin, data, config, cache, logs, ffmpeg, logPath);
        var version = string.Empty;
        var userId = string.Empty;
        var key = string.Empty;
        try
        {
            await server.StartAsync();
            var publicInfo = await WaitForPublicAsync(baseUri, expectWizard: false);
            version = E2E.ReadString(publicInfo, "Version");
            E2E.Log($"Jellyfin {version} booted with the baseline port {port}");

            using var bare = new HttpApi("jellyfin-baseline", baseUri);
            // Jellyfin 12 initializes its first-user form on the GET. A POST
            // straight after the configuration save answers 404.
            ApiResponse? configuration = null;
            await E2E.WaitUntilAsync(async () =>
            {
                configuration = await bare.GetAsync("/Startup/Configuration");
                return configuration.Ok && configuration.Json is not null;
            }, TimeSpan.FromSeconds(90), "Jellyfin's real startup API",
                TimeSpan.FromSeconds(1));
            Assert.That(configuration!.Ok, Is.True, configuration.ToString());
            var userForm = await bare.GetAsync("/Startup/User");
            Assert.That(userForm.Ok, Is.True, userForm.ToString());

            var configure = await bare.PostAsync("/Startup/Configuration", new
            {
                UICulture = "en-US",
                MetadataCountryCode = "US",
                PreferredMetadataLanguage = "en",
            });
            Assert.That((int)configure.Status, Is.EqualTo(204), configure.ToString());

            var createUser = await bare.PostAsync("/Startup/User", new
            {
                Name = AdminUser,
                Password = AdminPassword,
            });
            Assert.That((int)createUser.Status, Is.EqualTo(204), createUser.ToString());

            var remote = await bare.PostAsync("/Startup/RemoteAccess", new
            {
                EnableRemoteAccess = false,
                EnableAutomaticPortMapping = false,
            });
            Assert.That((int)remote.Status, Is.EqualTo(204), remote.ToString());

            var complete = await bare.PostAsync("/Startup/Complete");
            Assert.That((int)complete.Status, Is.EqualTo(204), complete.ToString());

            var auth = $"MediaBrowser Client=\"Baseline\", Device=\"Setup\", "
                       + $"DeviceId=\"e2e-baseline\", Version=\"1.0\"";
            var login = await bare.SendAsync(
                HttpMethod.Post, "/Users/AuthenticateByName",
                new { Username = AdminUser, Pw = AdminPassword },
                [new KeyValuePair<string, string>("Authorization", auth)]);
            Assert.That(login.Ok, Is.True, login.ToString());
            var userToken = E2E.ReadString(login.Json, "AccessToken");
            userId = E2E.ReadString(login.Json?["User"], "Id");
            Assert.That(userToken, Is.Not.Empty);
            Assert.That(userId, Is.Not.Empty);

            using var admin = new HttpApi("jellyfin-baseline-admin", baseUri,
                "Authorization", $"MediaBrowser Token=\"{userToken}\"");
            var keyCreate = await admin.PostAsync($"/Auth/Keys?App={AppName}");
            Assert.That((int)keyCreate.Status, Is.EqualTo(204), keyCreate.ToString());
            var keyList = await admin.GetAsync("/Auth/Keys");
            Assert.That(keyList.Ok, Is.True, keyList.ToString());
            key = (keyList.Json?["Items"] as JsonArray ?? new JsonArray())
                .OfType<JsonNode>()
                .Where(row => string.Equals(
                    E2E.ReadString(row, "AppName"), AppName, StringComparison.Ordinal))
                .OrderByDescending(row => E2E.ReadString(row, "DateCreated"))
                .Select(row => E2E.ReadString(row, "AccessToken"))
                .FirstOrDefault(value => value.Length > 0);
            Assert.That(key, Is.Not.Null.And.Not.Empty, "No API key was created.");

            var libraryPath = Uri.EscapeDataString(music);
            var library = await admin.PostAsync(
                $"/Library/VirtualFolders?name=Music&collectionType=music"
                + $"&refreshLibrary=true&paths={libraryPath}");
            Assert.That((int)library.Status, Is.EqualTo(204), library.ToString());

            var folders = await admin.GetAsync("/Library/VirtualFolders");
            Assert.That(folders.Ok, Is.True, folders.ToString());
            Assert.That(folders.Json is JsonArray, Is.True);
            Assert.That((folders.Json as JsonArray)!.Any(item =>
                    E2E.ReadString(item, "Name") == "Music"),
                Is.True, "The Music library was not created.");

            // The first wizard boot leaves Jellyfin 12's database connection
            // in a broken state (SQLite error 10 on the next write). A clean
            // restart is part of the baseline and proves writes work.
            await server.StopAsync();
            await server.StartAsync();
            publicInfo = await WaitForPublicAsync(baseUri, expectWizard: true);
            Assert.That(E2E.ReadString(publicInfo, "Version"), Is.EqualTo(version));

            using var adminAfter = new HttpApi("jellyfin-baseline-admin2", baseUri,
                "Authorization", $"MediaBrowser Token=\"{key}\"");
            var users = await adminAfter.GetAsync("/Users");
            Assert.That(users.Ok, Is.True, users.ToString());
            Assert.That((users.Json as JsonArray)!.Any(item =>
                    E2E.ReadString(item, "Id") == userId),
                Is.True, "The admin user was not readable after the restart.");
            var foldersAfter = await adminAfter.GetAsync("/Library/VirtualFolders");
            Assert.That(foldersAfter.Ok, Is.True, foldersAfter.ToString());
            Assert.That((foldersAfter.Json as JsonArray)!.Any(item =>
                    E2E.ReadString(item, "Name") == "Music"),
                Is.True, "The Music library was not readable after the restart.");

            // Prove a write survives the restart, then remove the probe key
            // so the snapshot stays clean.
            var writeProbe = await adminAfter.PostAsync("/Auth/Keys?App=write-probe");
            Assert.That((int)writeProbe.Status, Is.EqualTo(204), writeProbe.ToString());
            var afterWrite = await adminAfter.GetAsync("/Auth/Keys");
            var probe = (afterWrite.Json?["Items"] as JsonArray ?? new JsonArray())
                .OfType<JsonNode>()
                .FirstOrDefault(row => E2E.ReadString(row, "AppName") == "write-probe");
            Assert.That(probe, Is.Not.Null, "The write probe key was not stored.");
            var probeKey = E2E.ReadString(probe, "AccessToken");
            var deleteProbe = await adminAfter.DeleteAsync($"/Auth/Keys/{probeKey}");
            Assert.That(deleteProbe.Ok, Is.True, deleteProbe.ToString());

            await server.StopAsync();
            E2E.Log("Jellyfin stopped cleanly; writing the baseline snapshot");
        }
        finally
        {
            await server.StopAsync();
        }

        if (Directory.Exists(baselineDir))
            Directory.Delete(baselineDir, recursive: true);
        Directory.CreateDirectory(baselineDir);
        CopyDirectory(config, Path.Combine(baselineDir, "config"));
        CopyDirectory(data, Path.Combine(baselineDir, "data"));

        var meta = new JsonObject
        {
            ["jellyfin_version"] = version,
            ["product_name"] = "Jellyfin Server",
            ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["port"] = port,
            ["work_config"] = config,
            ["work_data"] = data,
            ["library_path"] = music,
            ["user_id"] = userId,
            ["username"] = AdminUser,
            ["password"] = AdminPassword,
            ["api_key"] = key,
        };
        File.WriteAllText(
            Path.Combine(baselineDir, "baseline-meta.json"),
            meta.ToJsonString(E2E.Json));

        E2E.Log($"Baseline written to {baselineDir}");
        E2E.Log($"Jellyfin version: {meta["jellyfin_version"]}");
        E2E.Log($"Admin user: {AdminUser} ({userId})");
        Assert.That(File.Exists(Path.Combine(baselineDir, "data", "data", "jellyfin.db")),
            Is.True, "The baseline database is missing.");
    }

    private static async Task<JsonNode> WaitForPublicAsync(Uri baseUri, bool expectWizard)
    {
        using var client = new HttpApi("jellyfin-wait", baseUri);
        JsonNode? info = null;
        await E2E.WaitUntilAsync(async () =>
        {
            try
            {
                var response = await client.GetAsync("/System/Info/Public");
                if (!response.Ok || response.Json is null) return false;
                // The setup host answers with a placeholder before the main
                // application takes the port. Wait for the real product info.
                var product = E2E.ReadString(response.Json, "ProductName");
                var version = E2E.ReadString(response.Json, "Version");
                if (product != "Jellyfin Server" || version.Length == 0) return false;
                info = response.Json;
                var completed = E2E.ReadBool(response.Json, "StartupWizardCompleted");
                return completed == expectWizard;
            }
            catch (HttpRequestException)
            {
                return false;
            }
        }, TimeSpan.FromSeconds(120), "Jellyfin /System/Info/Public", TimeSpan.FromSeconds(1));
        return info!;
    }

    private static async Task<string> ReadVersionAsync(string bin)
    {
        var (exit, stdout, stderr) = await E2E.RunAsync(bin, ["--version"]);
        var line = (stdout + "\n" + stderr)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .FirstOrDefault(value => value.Any(char.IsDigit));
        return exit == 0 && line is not null ? line : "unknown";
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        foreach (var directory in Directory.GetDirectories(source))
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    }

    /// <summary>Starts and stops one real Jellyfin process for the baseline.</summary>
    private sealed class JellyfinHost
    {
        private readonly string _bin;
        private readonly string _data;
        private readonly string _config;
        private readonly string _cache;
        private readonly string _logs;
        private readonly string _ffmpeg;
        private readonly string _logPath;
        private Process? _process;
        private StreamWriter? _writer;

        public JellyfinHost(string bin, string data, string config, string cache,
            string logs, string ffmpeg, string logPath)
        {
            _bin = bin;
            _data = data;
            _config = config;
            _cache = cache;
            _logs = logs;
            _ffmpeg = ffmpeg;
            _logPath = logPath;
        }

        public Task StartAsync()
        {
            var info = new ProcessStartInfo(_bin)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(_bin)!,
            };
            foreach (var arg in new[]
            {
                "--datadir", _data,
                "--configdir", _config,
                "--cachedir", _cache,
                "--logdir", _logs,
                "--ffmpeg", _ffmpeg,
                "--nowebclient",
                "--nonetchange",
            })
                info.ArgumentList.Add(arg);

            _writer = new StreamWriter(_logPath, append: true) { AutoFlush = true };
            _process = new Process { StartInfo = info };
            _process.OutputDataReceived += (_, e) => Write(e.Data);
            _process.ErrorDataReceived += (_, e) => Write(e.Data);
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            E2E.Log($"Jellyfin started (pid {_process.Id})");
            return Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            var process = _process;
            if (process is null) return;
            try
            {
                if (!process.HasExited)
                {
                    var (exit, _, stderr) = await E2E.RunAsync(
                        "kill", ["-TERM", process.Id.ToString()]);
                    if (exit != 0) E2E.Log($"kill -TERM failed: {stderr}");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    try
                    {
                        await process.WaitForExitAsync(timeout.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        E2E.Log("Jellyfin did not stop in 45s; killing it");
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync();
                    }
                }
            }
            finally
            {
                process.Dispose();
                _process = null;
                _writer?.Dispose();
                _writer = null;
            }
        }

        private void Write(string? line)
        {
            if (line is null) return;
            lock (this)
                _writer?.WriteLine(
                    $"[{DateTimeOffset.Now:HH:mm:ss}] {line}");
        }
    }
}
