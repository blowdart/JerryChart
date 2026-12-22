// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JerryChart.Tests;

/// <summary>Exercises the documented AppHost entry points outside the Aspire test harness.</summary>
[TestClass]
public sealed class AppHostStartupTests
{
    private const string CliPackage = "Aspire.Cli@17.0.2";
    private const string AppHostProject = "JerryChart.AppHost.csproj";
    private const string LegacyPassword = "smoke-test-only-password";
    private const string LegacyArchiveKey = "smoke-test-only-key";

    /// <summary>Gets or sets the current test context.</summary>
    public TestContext TestContext { get; set; }

    /// <summary>Verifies both launchers can start an isolated application with migrated legacy secrets.</summary>
    /// <returns>A task representing the startup smoke test.</returns>
    [TestMethod]
    [TestCategory("Integration")]
    [DoNotParallelize]
    public async Task AppHostLaunchersStartWithLegacySecrets()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        CancellationToken token = timeout.Token;
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "JerryChart.slnx")))
        {
            root = root.Parent;
        }

        Assert.IsNotNull(root, "Could not locate the solution from the test output directory.");
        DirectoryInfo sandbox = Directory.CreateTempSubdirectory("jc-");
        try
        {
            string trackedFiles = await RunAsync(new ProcessStartInfo("git") { WorkingDirectory = root.FullName },
                ["ls-files", "-z"], token);
            foreach (string relativePath in trackedFiles.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                string path = relativePath.Replace('/', Path.DirectorySeparatorChar);
                string destination = Path.Combine(sandbox.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(root.FullName, path), destination);
            }

            string appHost = Path.Combine(sandbox.FullName, "JerryChart.AppHost", AppHostProject);
            string userSecretsId = System.Xml.Linq.XDocument.Load(appHost).Descendants("UserSecretsId").Single().Value;
            string profilePath = Path.Combine(Path.GetDirectoryName(appHost)!, "Properties", "launchSettings.json");
            JsonNode profile = JsonNode.Parse(await File.ReadAllTextAsync(profilePath, token))!["profiles"]!["http"]!;
            profile["launchBrowser"] = false;
            profile["applicationUrl"] = "http://127.0.0.1:0";
            foreach (string key in new[] { "ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL", "ASPIRE_DASHBOARD_MCP_ENDPOINT_URL", "ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL" })
            {
                profile["environmentVariables"]![key] = "http://127.0.0.1:0";
            }

            await File.WriteAllTextAsync(profilePath, new JsonObject
            {
                ["profiles"] = new JsonObject { ["http"] = profile.DeepClone() }
            }.ToJsonString(), token);

            foreach (bool useCli in new[] { true, false })
            {
                DirectoryInfo settings = sandbox.CreateSubdirectory(useCli ? "cli" : "dotnet");
                string legacy = Path.Combine(settings.FullName, "Microsoft", "UserSecrets", userSecretsId, "secrets.json");
                Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
                await File.WriteAllTextAsync(legacy, JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["Parameters:mysql-password"] = LegacyPassword,
                    ["Parameters:jetstream-api-key"] = LegacyArchiveKey
                }), token);
                await VerifyStartupAsync(sandbox.FullName, appHost, settings.FullName, useCli, token);
            }
        }
        finally
        {
            await DeleteSandboxAsync(sandbox);
        }
    }

    private async Task VerifyStartupAsync(string directory, string appHost, string settings, bool useCli, CancellationToken token)
    {
        string migrated = Path.Combine(settings, "migrated.json");
        ProcessStartInfo CreateStartInfo()
        {
            var startInfo = new ProcessStartInfo("dotnet") { WorkingDirectory = directory };
            startInfo.Environment["APPDATA"] = settings;
            startInfo.Environment["ASPIRE_HOME"] = Path.Combine(settings, ".aspire");
            startInfo.Environment["ASPIRE_CLI_TELEMETRY_OPTOUT"] = "1";
            startInfo.Environment["ASPIRE_SECRETS_FILE"] = migrated;
            startInfo.Environment.Remove("ASPIRE_USER_SECRETS_ID");
            startInfo.Environment.Remove("Parameters__mysql-password");
            startInfo.Environment.Remove("Parameters__jetstream-api-key");
            startInfo.Environment["AppHost__UsePersistentMySql"] = "false";
            startInfo.Environment["AppHost__StartMonitor"] = "false";
            startInfo.Environment["DcpPublisher__RandomizePorts"] = "true";
            startInfo.Environment["DcpPublisher__WaitForResourceCleanup"] = "true";
            startInfo.Environment["ASPIRE_ALLOW_UNSECURED_TRANSPORT"] = "true";
            return startInfo;
        }

        string[] args = useCli
            ? ["tool", "exec", CliPackage, "--yes", "--", "run", "--apphost", appHost, "--launch-profile", "http", "--non-interactive"]
            : ["run", "--project", appHost, "--launch-profile", "http"];
        using Process launch = Start(CreateStartInfo(), args);
        string[] cli = ["tool", "exec", CliPackage, "--yes", "--"];
        Task<string> stdout = launch.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderr = launch.StandardError.ReadToEndAsync(CancellationToken.None);
        bool stopped = false;
        try
        {
            while (!File.Exists(migrated))
            {
                Assert.IsFalse(launch.HasExited, "AppHost exited before migrating its legacy secrets.");
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }

            await RunAsync(CreateStartInfo(), [.. cli, "wait", "api", "--apphost", appHost,
                "--timeout", "100", "--non-interactive"], token);
            string resources = await RunAsync(CreateStartInfo(), [.. cli, "describe", "monitor",
                "--apphost", appHost, "--format", "json", "--non-interactive"], token);
            Assert.Contains("\"monitor\"", resources);
            using var secrets = JsonDocument.Parse(await File.ReadAllTextAsync(migrated, token));
            Assert.AreEqual(LegacyPassword, secrets.RootElement.GetProperty("Parameters:mysql-password").GetString());
            Assert.AreEqual(LegacyArchiveKey, secrets.RootElement.GetProperty("Parameters:jetstream-api-key").GetString());
            await RunAsync(CreateStartInfo(), [.. cli, "stop", "--apphost", appHost, "--non-interactive"], token);
            stopped = true;
            await launch.WaitForExitAsync(token);
        }
        finally
        {
            if (!stopped && !launch.HasExited)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    await RunAsync(CreateStartInfo(), [.. cli, "stop", "--apphost", appHost, "--non-interactive"], cleanup.Token);
                    await launch.WaitForExitAsync(cleanup.Token);
                }
                catch (Exception exception) when (exception is AssertFailedException or OperationCanceledException)
                {
                    TestContext.WriteLine($"Graceful AppHost cleanup failed: {exception.Message}");
                }
            }

            await StopAsync(launch);
            using var diagnostics = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            TestContext.WriteLine(await stdout.WaitAsync(diagnostics.Token));
            TestContext.WriteLine(await stderr.WaitAsync(diagnostics.Token));
        }
    }

    private static async Task<string> RunAsync(ProcessStartInfo startInfo, string[] arguments, CancellationToken token)
    {
        using Process process = Start(startInfo, arguments);
        Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(token);
            string stdout = await output;
            Assert.AreEqual(0, process.ExitCode, $"{arguments[0]} failed: {stdout}\n{await error}");
            return stdout;
        }
        finally
        {
            await StopAsync(process);
        }
    }

    private static Process Start(ProcessStartInfo startInfo, string[] arguments)
    {
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    private static async Task DeleteSandboxAsync(DirectoryInfo sandbox)
    {
        for (int attempt = 0; OperatingSystem.IsWindows() && attempt < 9; attempt++)
        {
            try
            {
                sandbox.Delete(recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The CLI can exit just before Windows releases the isolated DCP executable.
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }

        sandbox.Delete(recursive: true);
    }
}
