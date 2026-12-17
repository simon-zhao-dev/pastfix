using Microsoft.Extensions.Configuration;
using Npgsql;
using PastFix.Api;
using PastFix.Storage;

namespace PastFix.Api.Tests;

/// <summary>
/// How the API treats its connection string and the database's errors, without a database: verified TLS through the
/// pooler (plan 5.4), and which errors mean "the database can't be reached" (plan 6.5) rather than a broken setup.
/// </summary>
public class DatabaseSettingsTests
{
    private const string Pooled = "Host=ep-x-pooler.us-east-1.aws.neon.tech;Database=pastfix;Username=pastfix_api;Password=x";

    [Theory]
    [InlineData(Pooled)]
    [InlineData(Pooled + ";SSL Mode=Require;Channel Binding=Prefer")]
    [InlineData(Pooled + ";SSL Mode=Disable;Channel Binding=Disable")]
    [InlineData(Pooled + ";SSL Mode=VerifyFull;Channel Binding=Require")]
    public void With_the_pooler_setting_the_app_string_requires_verified_tls_and_channel_binding(string connectionString)
    {
        var applied = new NpgsqlConnectionStringBuilder(KnowledgeBaseStartup.AppConnectionString(Config(connectionString, pooler: true)));

        Assert.Equal((SslMode.VerifyFull, ChannelBinding.Require), (applied.SslMode, applied.ChannelBinding));
        Assert.Equal(("ep-x-pooler.us-east-1.aws.neon.tech", "pastfix_api", "x"), (applied.Host, applied.Username, applied.Password));
    }

    [Fact]
    public void Without_the_pooler_setting_the_app_string_is_used_as_it_is()
    {
        const string Local = "Host=localhost;Port=5432;Database=pastfix;Username=pastfix_api;Password=pastfix_api";

        Assert.Equal(Local, KnowledgeBaseStartup.AppConnectionString(Config(Local, pooler: false)));
    }

    [Theory]
    [InlineData("08006")] // connection_failure
    [InlineData("08001")] // sqlclient_unable_to_establish_sqlconnection
    [InlineData("53000")] // insufficient_resources
    [InlineData("53300")] // too_many_connections
    [InlineData("57P01")] // admin_shutdown
    [InlineData("57P02")] // crash_shutdown
    [InlineData("57P03")] // cannot_connect_now
    [InlineData("XX000")] // internal_error: Neon's "exceeded the compute time quota" and "endpoint is disabled"
    public void Neon_limit_and_availability_errors_count_as_unreachable(string sqlState)
    {
        Assert.True(DatabaseActivity.IsUnreachable(Server(sqlState)));
    }

    [Theory]
    [InlineData("3D000")] // invalid_catalog_name: the database doesn't exist
    [InlineData("28P01")] // invalid_password
    [InlineData("28000")] // invalid_authorization_specification
    [InlineData("42P01")] // undefined_table: the schema was never applied
    [InlineData("42883")] // undefined_function
    [InlineData("42501")] // insufficient_privilege
    public void Setup_errors_are_not_unreachable(string sqlState)
    {
        Assert.False(DatabaseActivity.IsUnreachable(Server(sqlState)));
    }

    [Fact]
    public void An_error_the_server_never_sent_is_unreachable()
    {
        Assert.True(DatabaseActivity.IsUnreachable(new NpgsqlException("Failed to connect", new System.Net.Sockets.SocketException())));
        Assert.True(DatabaseActivity.IsUnreachable(new TimeoutException()));
        Assert.False(DatabaseActivity.IsUnreachable(new InvalidOperationException()));
    }

    private static PostgresException Server(string sqlState) => new("test", "FATAL", "FATAL", sqlState);

    private static IConfiguration Config(string connectionString, bool pooler) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{Database.ConnectionStringName}"] = connectionString,
            [Database.PoolerSetting] = pooler ? "true" : "false",
        })
        .Build();
}
