using Microsoft.AspNetCore.Mvc.Testing;
using PastFix.Core;

namespace PastFix.Api.Tests;

/// <summary>Starts the API in memory against the repo's demo data.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("DataPath", DataFolder.Resolve(null));
    }
}
