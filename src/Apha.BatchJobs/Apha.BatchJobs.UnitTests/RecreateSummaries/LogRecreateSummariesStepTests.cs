using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Apha.BatchJobs.Application.Jobs.ManualJobs.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.RecreateSummaries.Steps;
using Apha.BatchJobs.Domain.Enums;
using Npgsql;

namespace Apha.BatchJobs.UnitTests.RecreateSummaries;

[Trait("Category", "Integration")]
public sealed class LogRecreateSummariesStepTests
{
    // The step calls setval on fps.recreatesummaries_log_id_seq, and sequence changes are not rolled back
    // with the test transaction. Remove the Skip only when running against an isolated database.
    private const string SharedSequenceSkipReason =
        "Changes fps.recreatesummaries_log_id_seq, which is not rolled back; run only against an isolated database.";

    [Fact(Skip = SharedSequenceSkipReason)]
    public async Task ExecuteCoreAsync_SuccessPath()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;

        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.tblperiod (periodname, endperiod, periodlocked, fpsyear)
            VALUES ('{harness.Id("P5")}', 5, 0, {harness.FpsYear});
        ");

        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), harness.FpsYear);
        var step = new LogRecreateSummariesStep(5, harness.FpsYear, "DOMAIN\\user");
        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        // Assert
        Assert.Equal("LogRecreateSummaries", result.StepName);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        // Validate output in RsRecreateSummariesLog
        var row = await db.RsRecreateSummariesLog.AsNoTracking()
            .SingleAsync(x => x.Period == 5 && x.UserId == "user");
        Assert.Equal(5, row.Period);
        Assert.Equal("user", row.UserId); // Normalized
        Assert.Equal(harness.FpsYear, row.FpsYear);
        Assert.True((DateTime.UtcNow - row.DateDone).TotalSeconds < 10); // DateDone is recent
    }

    [Fact(Skip = SharedSequenceSkipReason)]
    public async Task ExecuteCoreAsync_MonthWithoutPeriod_StoresRunYear()
    {
        // D14.3: the year was looked up from tblperiod and stored as 0 when the run's period was missing.
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        const int monthWithoutPeriod = 13;

        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), harness.FpsYear);
        var step = new LogRecreateSummariesStep(monthWithoutPeriod, harness.FpsYear, "DOMAIN\\user3");

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);
        var row = await db.RsRecreateSummariesLog.AsNoTracking()
            .SingleAsync(x => x.Period == monthWithoutPeriod && x.UserId == "user3");
        Assert.Equal(harness.FpsYear, row.FpsYear);
    }

    [Fact(Skip = SharedSequenceSkipReason)]
    public async Task ExecuteCoreAsync_ResyncsSequenceWhenBehindExistingExplicitIdRows()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;

        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.tblperiod (periodname, endperiod, periodlocked, fpsyear)
            VALUES ('{harness.Id("P7")}', 7, 0, {harness.FpsYear});
        ");

        // Simulate a prior bulk load that wrote explicit id values, leaving the
        // sequence behind MAX(id) -- the exact drift that caused a live 23505
        // duplicate-key failure against fps.period_timecostcalcs in batchjob_testing.
        var driftedId = await harness.ScalarIntAsync(
            "SELECT COALESCE(MAX(id), 0) + 1000 FROM fps.recreatesummaries_log");
        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.recreatesummaries_log (id, userid, period, datedone, fpsyear)
            VALUES ({driftedId}, 'seed', 1, now(), {harness.FpsYear});
        ");

        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), harness.FpsYear);
        var step = new LogRecreateSummariesStep(7, harness.FpsYear, "DOMAIN\\user2");

        // Act: must not fail with a duplicate-key violation even though the
        // sequence's last_value is now far behind driftedId.
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);
        var row = await db.RsRecreateSummariesLog.AsNoTracking()
            .SingleAsync(x => x.Period == 7 && x.UserId == "user2");
        Assert.True(row.Id > driftedId);
    }
}
