// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;

using JerryChart.AppHost;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(args);

IResourceBuilder<ParameterResource> mysqlPassword = builder.AddParameter("mysql-password", secret: true);
IResourceBuilder<MySqlServerResource> mysql = builder.AddMySql("mysql", password: mysqlPassword)
    .WithImageTag("8.4")
    .WithArgs("--skip-log-bin");
if (builder.Configuration.GetValue("AppHost:UsePersistentMySql", true))
{
    mysql.WithDataVolume("jerrychart-mysql-data");
}

IResourceBuilder<MySqlDatabaseResource> database = mysql.AddDatabase("jerrychart");

IResourceBuilder<DotnetProjectResource> api = builder.AddDotnetProject(
    "api", Path.Combine("..", "JerryChart.Api", "JerryChart.Api.csproj"),
    options => options.LaunchProfileName = "http")
    .WithHttpHealthCheck("/health")
    .WithReference(database)
    .WaitFor(database);

IResourceBuilder<ParameterResource> archiveKey = builder.AddParameter("jetstream-api-key", secret: true);
IResourceBuilder<DotnetProjectResource> monitor = builder.AddDotnetProject(
    "monitor", Path.Combine("..", "JerryChart.Monitor", "JerryChart.Monitor.csproj"))
    .WithHttpEndpoint(targetPort: 8081, name: "http")
    .WithEnvironment("ASPNETCORE_URLS", "http://localhost:8081")
    .WithHttpHealthCheck("/health")
    .WithReference(database)
    .WaitFor(database)
    .WithEnvironment("Jetstream__ApiKey", archiveKey)
    .WithEnvironment("Logging__LogLevel__JerryChart.Monitor", "Debug");
if (!builder.Configuration.GetValue("AppHost:StartMonitor", true))
{
    monitor.WithExplicitStart();
}

builder.AddJavaScriptApp("web", Path.Combine("..", "JerryChart.Web"))
    .WithRunScript("dev")
    .WithNpm(installCommand: "ci")
    .WithHttpEndpoint(env: "PORT")
    .WithHttpHealthCheck("/health")
    .WithEnvironment("API_BASE_URL", api.GetEndpoint("http"))
    .WithReference(api)
    .WaitFor(api)
    .WithExternalHttpEndpoints();

await using DistributedApplication app = builder.Build();
AppHostLog.Started(app.Services.GetRequiredService<ILoggerFactory>()
    .CreateLogger("JerryChart.AppHost"), ThisAssembly.AssemblyInformationalVersion);
await app.RunAsync();