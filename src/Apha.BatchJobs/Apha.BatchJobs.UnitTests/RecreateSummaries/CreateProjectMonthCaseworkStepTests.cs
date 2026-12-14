using System;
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

[Trait("Category", "Integration")]
public sealed class CreateProjectMonthCaseworkStepTests
{
    [SkippableFact]
    public async Task ExecuteCoreAsync_SuccessPath()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var project = await SeedProjectMonthAsync(harness, planCaseworkDebit: "12::money", caseworkSub: "1");

        var row = await RunDeleteThenStepAsync(harness, project);

        Assert.Equal(project, row.Project);
        Assert.Equal(1, row.MonthNo);
        Assert.Equal(1d, row.CwDebit);    // plancaseworkdebit 12 / 12
        Assert.Equal(2d, row.CwCredit);   // transferincome 24 * caseworksub 1 / 12
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_NullPlanCaseworkDebit_StaysNullAsInBaseline()
    {
        // D7.1: the view gives a NULL debit when the project has no planned casework debit.
        // The baseline stores it as NULL; the step used to store 0.
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var project = await SeedProjectMonthAsync(harness, planCaseworkDebit: "NULL", caseworkSub: "1");

        var row = await RunDeleteThenStepAsync(harness, project);

        Assert.Null(row.CwDebit);         // not 0
        Assert.Equal(2d, row.CwCredit);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_NullCaseworkSub_StaysNullAsInBaseline()
    {
        // D7.1: the view gives a NULL credit when the project has no casework flag.
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var project = await SeedProjectMonthAsync(harness, planCaseworkDebit: "12::money", caseworkSub: "NULL");

        var row = await RunDeleteThenStepAsync(harness, project);

        Assert.Equal(1d, row.CwDebit);
        Assert.Null(row.CwCredit);        // not 0
    }

    /// <summary>
    /// Seeds one project with transfer income 24 and the given planned casework debit and casework flag
    /// (SQL literals), and one projectmonth row for month 1. Skips if the test database does not allow a NULL.
    /// </summary>
    private static async Task<string> SeedProjectMonthAsync(
        RecreateSummariesPostgresTestHarness harness, string planCaseworkDebit, string caseworkSub)
    {
        var project = harness.Id("PMCW");
        var program = "PRGCW";

        try
        {
            await harness.ExecuteSqlAsync($@"
                INSERT INTO fps.tlkpprogram (programno, fpsyear, sector_name)
                VALUES ('{program}', {harness.FpsYear}, 'charge');

                INSERT INTO fps.tlkpproject
                    (parentproject, projecttitle, program, customer, transferincome, custincome, projectstatus, disease,
                     contract, caseworksub, plancaseworkdebit, isdefraproject, incomeaccountcode, fpsyear)
                SELECT
                    '{project}',
                    'Test Project',
                    '{program}',
                    p.customer,
                    24::money,
                    0::money,
                    p.projectstatus,
                    p.disease,
                    p.contract,
                    {caseworkSub},
                    {planCaseworkDebit},
                    0,
                    p.incomeaccountcode,
                    {harness.FpsYear}
                FROM fps.tlkpproject p
                WHERE p.fpsyear = {harness.FpsYear}
                LIMIT 1;

                INSERT INTO fps.projectmonth (project, monthno, costprofile, fpsyear)
                VALUES ('{project}', 1, 0::money, {harness.FpsYear});
            ");
        }
        catch (PostgresException ex) when (ex.SqlState == "23502")
        {
            Skip.If(true, $"The test database does not allow NULL there: {ex.MessageText}");
        }

        return project;
    }

    private static async Task<RsProjectMonthCaseworkTable> RunDeleteThenStepAsync(
        RecreateSummariesPostgresTestHarness harness, string project)
    {
        var db = harness.DbContext;
        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), harness.FpsYear);

        var deleteResult = await new DeleteProjectMonthCaseworkStep().ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        var result = await new CreateProjectMonthCaseworkStep().ExecuteAsync(context, CancellationToken.None);
        Assert.Equal("CreateProjectMonthCasework", result.StepName);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        return await db.RsProjectMonthCasework.AsNoTracking()
            .SingleAsync(x => x.Project == project && x.MonthNo == 1 && x.FpsYear == harness.FpsYear);
    }
}
