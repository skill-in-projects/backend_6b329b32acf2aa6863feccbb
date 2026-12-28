using System;
using System.Threading.Tasks;
using Backend.Models;
using Backend.Services;
using Npgsql;
using Xunit;

namespace Tests;

// The six Failure Lab scenarios as tests. Each one runs the sync job against the scripted vendor and checks the copied
// documents against the vendor's list, the same rule the Failure Lab screen uses. Needs the database from DATABASE_URL.
// These runs are not saved to test_runs.
public class FailureLabTests
{
    [Theory]
    // Correct build: every scenario passes, except scenario 5, where the page the vendor refuses is left out by design
    [InlineData(1, false, false, false, true)]
    [InlineData(2, false, false, false, true)]
    [InlineData(3, false, false, false, true)]
    [InlineData(4, false, false, false, true)]
    [InlineData(5, false, false, false, false)]
    [InlineData(6, false, false, false, true)]
    // Broken build A: a 429 on the last page ends the run early, so 4 documents are missing
    [InlineData(2, true, false, false, false)]
    // Broken build B: every document arrives, so the rule cannot see its extra calls
    [InlineData(1, false, true, false, true)]
    // Broken build C: inserting instead of updating copies page 2 twice
    [InlineData(6, false, false, true, false)]
    public async Task ScenarioPassesOnlyWhenEveryDocumentIsThereOnce(int scenario, bool brokenA, bool brokenB, bool brokenC, bool expectedPass)
    {
        var lab = CreateLab();

        var result = await lab.RunForTestAsync(scenario, new BuildSwitches(brokenA, brokenB, brokenC));

        Assert.Equal(expectedPass, result.Passed);
    }

    [Fact]
    public async Task BrokenBuildBPassesTheRuleButUsesMoreCallsThanTheBudget()
    {
        var lab = CreateLab();

        var result = await lab.RunForTestAsync(1, new BuildSwitches(false, true, false));

        Assert.True(result.Passed);
        Assert.True(result.CallsUsed > FailureLabService.CallBudget);
    }

    private static FailureLabService CreateLab()
    {
        var dataSource = NpgsqlDataSource.Create(ConnectionString());
        var db = new AppDatabase(dataSource);
        return new FailureLabService(dataSource, new SyncService(db, new MockVendorApi(db)));
    }

    // The same conversion Program.cs makes for a postgresql:// address
    private static string ConnectionString()
    {
        var raw = Environment.GetEnvironmentVariable("DATABASE_URL") ?? throw new InvalidOperationException("DATABASE_URL is not set");
        if (!raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase))
            return raw;

        var uri = new Uri(raw);
        var userParts = uri.UserInfo.Split(':', 2);
        return new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = uri.AbsolutePath.TrimStart('/'),
            Username = Uri.UnescapeDataString(userParts[0]),
            Password = userParts.Length > 1 ? Uri.UnescapeDataString(userParts[1]) : "",
            SslMode = SslMode.Require,
        }.ConnectionString;
    }
}
