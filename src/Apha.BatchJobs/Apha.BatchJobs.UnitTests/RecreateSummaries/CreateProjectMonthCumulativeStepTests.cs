using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Apha.BatchJobs.Application.Jobs.ManualJobs.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.RecreateSummaries.Steps;
using Apha.BatchJobs.Infrastructure.Data;
using Apha.BatchJobs.Domain.Enums;
using Npgsql;

namespace Apha.BatchJobs.UnitTests.RecreateSummaries;

/// <summary>
/// The step is a single INSERT ... SELECT, so it is tested against PostgreSQL (the in-memory provider cannot run SQL).
/// The tests use the test database's own tblperiod and tblkperiodmonth rows for the run's year and seed
/// projectmonth2 and projectmonthcasework rows for one test project in every month of one period.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CreateProjectMonthCumulativeStepTests
{
    [SkippableFact]
    public async Task ExecuteCoreAsync_SuccessPath_SumsEveryMonthOfThePeriod()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var project = harness.Id("P1");
        var period = await FindPeriodAsync(db, harness.FpsYear);

        await SeedMonthsAsync(harness, project, harness.FpsYear, period.Months, MonthValues.Standard);

        var result = await RunDeleteThenStepAsync(db, harness.FpsYear);

        Assert.Equal("CreateProjectMonthCumulative", result.StepName);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await ReadRowAsync(db, project, period.EndPeriod, harness.FpsYear);
        var n = period.Months.Length;

        Assert.Equal(period.PeriodName, row.PeriodName);
        Assert.Equal(35m * n, row.CumCost);
        Assert.Equal(15m * n, row.CumInvoices);
        Assert.Equal(7m * n, row.CumCoiw);
        Assert.Equal(2m * n, row.CumPortSales);
        Assert.Equal(100m * n, row.CumProfile);
        Assert.Equal(1d * n, row.SumOfMstoneDue);
        Assert.Equal(1d * n, row.SumOfDueDone);
        Assert.Equal(1d * n, row.SumOfOnTime);
        Assert.Equal(1m * n, row.CumCwDebit);
        Assert.Equal(2m * n, row.CumCwCredit);
        Assert.Equal(8d * n, row.CumTotalHours);
        Assert.Equal(10d * n, row.CumSubContracts);
        Assert.Equal(3d * n, row.CumTestCosts);
        Assert.Equal(4d * n, row.CumPayCosts);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_SumOfCostProfile_IsProjectTotalProfileNotCumulativeSum()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var project = harness.Id("P1");
        var period = await FindPeriodAsync(db, harness.FpsYear);

        // Monthly profile 100 each; the project's total profile for the year (qryJobMonth_TotProfile) is 1200.
        await SeedMonthsAsync(harness, project, harness.FpsYear, period.Months, MonthValues.Standard with { SumOfCostProfileSql = "1200" });

        var result = await RunDeleteThenStepAsync(db, harness.FpsYear);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await ReadRowAsync(db, project, period.EndPeriod, harness.FpsYear);
        Assert.Equal(100m * period.Months.Length, row.CumProfile); // cumulative
        Assert.Equal(1200m, row.SumOfCostProfile);                  // baseline: ProjectMonth2.SumOfCostProfile as is
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_AllNullValues_StayNullAsInBaseline()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var project = harness.Id("P1");
        var period = await FindPeriodAsync(db, harness.FpsYear);

        // SQL SUM over only NULLs is NULL; the old LINQ version stored 0.
        await SeedMonthsAsync(harness, project, harness.FpsYear, period.Months, MonthValues.Standard with
        {
            CostProfileSql = "NULL",
            SumOfCostProfileSql = "NULL",
            MilestoneSql = "NULL"
        });

        var result = await RunDeleteThenStepAsync(db, harness.FpsYear);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await ReadRowAsync(db, project, period.EndPeriod, harness.FpsYear);
        Assert.Null(row.CumProfile);
        Assert.Null(row.SumOfCostProfile);
        Assert.Null(row.SumOfMstoneDue);
        Assert.Null(row.SumOfDueDone);
        Assert.Null(row.SumOfOnTime);
        Assert.Equal(35m * period.Months.Length, row.CumCost);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_SameProjectInPreviousYear_UsesOnlyRunYear()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var project = harness.Id("P1");
        var previousYear = harness.FpsYear - 1;
        var period = await FindPeriodAsync(db, harness.FpsYear);

        var configured = await harness.ScalarIntAsync($"SELECT count(*)::int FROM fps.tblyearmaster WHERE fpsyear = {previousYear}");
        Skip.If(configured == 0, $"FPS year {previousYear} is not in tblyearmaster in the test database.");

        await SeedMonthsAsync(harness, project, previousYear, period.Months, MonthValues.Standard with { CostProfileSql = "999" });
        await SeedMonthsAsync(harness, project, harness.FpsYear, period.Months, MonthValues.Standard);

        var result = await RunDeleteThenStepAsync(db, harness.FpsYear);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await ReadRowAsync(db, project, period.EndPeriod, harness.FpsYear);
        Assert.Equal(100m * period.Months.Length, row.CumProfile);

        var previousYearRows = await db.RsProjectMonth3.AsNoTracking()
            .CountAsync(x => x.Project == project && x.FpsYear == previousYear);
        Assert.Equal(0, previousYearRows);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_PeriodNameStoredUnderAnotherYear_CountsEachMonthOnce()
    {
        // tblkperiodmonth is a view over tblperiod and tblperiodmonth, so a period name stored under
        // two years (DBA check A5) gives its months twice. The year join must count each month once.
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var project = harness.Id("P1");
        var period = await FindPeriodAsync(db, harness.FpsYear);

        try
        {
            // The same period under the previous year (rolled back with the test).
            await harness.ExecuteSqlAsync($@"
                INSERT INTO fps.tblperiod (periodname, periodtype, startperiod, endperiod, finalsummariesrun, periodlocked, fpsyear)
                SELECT periodname, periodtype, startperiod, endperiod, finalsummariesrun, periodlocked, {harness.FpsYear - 1}
                FROM fps.tblperiod
                WHERE periodname = '{period.PeriodName}' AND fpsyear = {harness.FpsYear};");
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState is "23505" or "23503" or "23514")
        {
            Skip.If(true, $"The test database does not allow the period under FPS year {harness.FpsYear - 1} ({ex.SqlState}).");
        }

        await SeedMonthsAsync(harness, project, harness.FpsYear, period.Months, MonthValues.Standard);

        var result = await RunDeleteThenStepAsync(db, harness.FpsYear);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await ReadRowAsync(db, project, period.EndPeriod, harness.FpsYear);
        var n = period.Months.Length;
        Assert.Equal(100m * n, row.CumProfile); // not 200 * n
        Assert.Equal(35m * n, row.CumCost);
        Assert.Equal(1m * n, row.CumCwDebit);
    }

    private static async Task<StepResult> RunDeleteThenStepAsync(BatchJobsDbContext db, int fpsYear)
    {
        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), fpsYear);

        var deleteResult = await new DeleteProjectMonth3Step().ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        return await new CreateProjectMonthCumulativeStep().ExecuteAsync(context, CancellationToken.None);
    }

    private static Task<RsProjectMonth3Table> ReadRowAsync(BatchJobsDbContext db, string project, int endPeriod, int fpsYear)
        => db.RsProjectMonth3.AsNoTracking()
            .SingleAsync(x => x.Project == project && x.EndPeriod == endPeriod && x.FpsYear == fpsYear);

    /// <summary>
    /// Picks the run year's period with the most months, so the test checks a real cumulative sum.
    /// Months are taken from the run year's tblkperiodmonth rows, as the step's year join does.
    /// </summary>
    private static async Task<PeriodInfo> FindPeriodAsync(BatchJobsDbContext db, int fpsYear)
    {
        var periods = await db.RsTblPeriod.AsNoTracking()
            .Where(p => p.FpsYear == fpsYear && p.PeriodName != null)
            .Select(p => new { p.EndPeriod, p.PeriodName })
            .ToListAsync();

        Skip.If(periods.Count == 0, $"tblperiod has no rows for FPS year {fpsYear} in the test database.");

        PeriodInfo? best = null;
        foreach (var p in periods)
        {
            var months = await db.RsTblkPeriodMonth.AsNoTracking()
                .Where(m => m.PeriodName == p.PeriodName && m.FpsYear == fpsYear)
                .Select(m => m.MonthNo)
                .Distinct()
                .OrderBy(m => m)
                .ToArrayAsync();

            if (months.Length > 0 && (best is null || months.Length > best.Months.Length))
            {
                best = new PeriodInfo(p.EndPeriod, p.PeriodName!, months);
            }
        }

        Skip.If(best is null, $"No tblperiod row for FPS year {fpsYear} has months in tblkperiodmonth.");
        return best!;
    }

    private static async Task SeedMonthsAsync(
        RecreateSummariesPostgresTestHarness harness, string project, int year, int[] months, MonthValues v)
    {
        var projectMonth2 = string.Join(",\n", months.Select(m => $@"
                ('{project}', {m}, {year}, {v.CostProfileSql}, 10, 35, 15, 7, {v.SumOfCostProfileSql}, 2,
                 {v.MilestoneSql}, {v.MilestoneSql}, {v.MilestoneSql}, 8, 3, 4)"));

        var casework = string.Join(",\n", months.Select(m => $"('{project}', {m}, {year}, 1, 2)"));

        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.projectmonth2
                (project, monthno, fpsyear, costprofile, subcontracts, totalcost, invoices, coiw, sumofcostprofile, portsales,
                 mstonedue, due__done, ontime, totalhours, transfercosts, paycosts)
            VALUES {projectMonth2};

            INSERT INTO fps.projectmonthcasework (project, monthno, fpsyear, cwdebit, cwcredit)
            VALUES {casework};
        ");
    }

    private sealed record PeriodInfo(int EndPeriod, string PeriodName, int[] Months);

    /// <summary>SQL literals seeded into every month. The fixed columns are listed in SeedMonthsAsync.</summary>
    private sealed record MonthValues(string CostProfileSql, string SumOfCostProfileSql, string MilestoneSql)
    {
        public static MonthValues Standard { get; } = new(CostProfileSql: "100", SumOfCostProfileSql: "100", MilestoneSql: "1");
    }
}
