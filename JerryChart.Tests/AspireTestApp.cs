// Copyright (c) Barry Dorrans. All rights reserved.
// Licensed under the MIT License.

using Aspire.Hosting.Testing;

namespace JerryChart.Tests;

/// <summary>Isolates each integration AppHost from the developer's current and legacy secrets stores.</summary>
internal sealed class AspireTestApp : IDisposable
{
    private readonly DirectoryInfo _secretsDirectory = Directory.CreateTempSubdirectory("jerrychart-aspire-");

    internal Task<IDistributedApplicationTestingBuilder> CreateBuilderAsync(string mysqlPassword, CancellationToken cancellationToken)
    {
        return DistributedApplicationTestingBuilder.CreateAsync<Projects.JerryChart_AppHost>(
            [
                $"--ASPIRE_USER_SECRETS_ID={_secretsDirectory.Name}",
                $"--ASPIRE_SECRETS_FILE={Path.Combine(_secretsDirectory.FullName, "secrets.json")}",
                "Parameters:jetstream-api-key=integration-test-unused",
                $"Parameters:mysql-password={mysqlPassword}"
            ], cancellationToken);
    }

    void IDisposable.Dispose()
    {
        _secretsDirectory.Delete(recursive: true);
    }
}
