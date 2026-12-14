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
public sealed class CreateProjectMonthSingleStepTests
{
    // Values seeded for the run's year. Assertions below are derived from these.
    private static readonly YearValues CurrentYearValues = new(
        CostProfile: 100m, SubcontractEach: 5m, Hours: 8m, TimeCost: 20m, Pay: 4m,
        InvoiceAmount: 15m, CostOfWork: 7m, TestUnitPrice: 3m);

    // Deliberately different values for the previous year: none of them may appear in the run's year.
    private static readonly YearValues PreviousYearValues = new(
        CostProfile: 999m, SubcontractEach: 50m, Hours: 80m, TimeCost: 200m, Pay: 40m,
        InvoiceAmount: 150m, CostOfWork: 70m, TestUnitPrice: 30m);

    [SkippableFact]
    public async Task ExecuteCoreAsync_SuccessPath()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var project = harness.Id("P1");

        await SeedYearAsync(harness, project, harness.FpsYear, CurrentYearValues);

        var result = await RunDeleteThenStepAsync(db, harness.FpsYear);

        Assert.Equal("CreateProjectMonthSingle", result.StepName);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);
        await AssertRowMatchesAsync(db, project, harness.FpsYear, CurrentYearValues);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_SameProjectAndMonthInPreviousYear_UsesOnlyRunYear()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var project = harness.Id("P1");
        var previousYear = harness.FpsYear - 1;

        await SkipIfYearNotConfiguredAsync(harness, previousYear);

        await SeedYearAsync(harness, project, previousYear, PreviousYearValues);
        await SeedYearAsync(harness, project, harness.FpsYear, CurrentYearValues);

        var result = await RunDeleteThenStepAsync(db, harness.FpsYear);

        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);
        // RowsAffected covers every projectmonth row of the year, not just this test's project, so it is not asserted.
        // AssertRowMatchesAsync reads the row with SingleAsync: the previous year must not add a second row.
        await AssertRowMatchesAsync(db, project, harness.FpsYear, CurrentYearValues);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_OverLongNumericInPreviousYear_Succeeds()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var project = harness.Id("P1");
        var previousYear = harness.FpsYear - 1;

        await SkipIfYearNotConfiguredAsync(harness, previousYear);

        // The prod failure: qryjobmonth_time.sumofhours = 11944.409999999999524058290569596 (32 significant digits)
        // in an old year. Only reproducible where timecostcalcs.time is numeric; a double precision column
        // cannot hold the value.
        var timeType = await harness.ScalarStringAsync(@"
            SELECT data_type FROM information_schema.columns
            WHERE table_schema = 'fps' AND table_name = 'timecostcalcs' AND column_name = 'time'");
        Skip.If(timeType != "numeric", $"timecostcalcs.time is '{timeType}', not numeric; over-long values cannot be stored.");

        await SeedYearAsync(harness, project, previousYear, PreviousYearValues with { HoursSql = "11944.409999999999524058290569596" });
        await SeedYearAsync(harness, project, harness.FpsYear, CurrentYearValues);

        var result = await RunDeleteThenStepAsync(db, harness.FpsYear);

        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);
        await AssertRowMatchesAsync(db, project, harness.FpsYear, CurrentYearValues);
    }

    private static async Task<StepResult> RunDeleteThenStepAsync(BatchJobsDbContext db, int fpsYear)
    {
        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), fpsYear);

        var deleteResult = await new DeleteProjectMonth2Step().ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        return await new CreateProjectMonthSingleStep().ExecuteAsync(context, CancellationToken.None);
    }

    private static async Task AssertRowMatchesAsync(BatchJobsDbContext db, string project, int fpsYear, YearValues expected)
    {
        var row = await db.RsProjectMonth2.AsNoTracking()
            .SingleAsync(x => x.Project == project && x.MonthNo == 1 && x.FpsYear == fpsYear);

        var subcontracts = expected.SubcontractEach * 2;
        var transferCost = expected.TestUnitPrice; // volume 1

        Assert.Equal(project, row.Project);
        Assert.Equal(1, row.MonthNo);
        Assert.Equal(fpsYear, row.FpsYear);
        Assert.Equal(expected.CostProfile, row.CostProfile);
        Assert.Equal(subcontracts, row.SubContracts);
        Assert.Equal(expected.SubcontractEach, row.Animals);
        Assert.Equal(expected.SubcontractEach, row.NonAnimal);
        Assert.Equal((double)expected.TimeCost, row.TimeCosts);
        Assert.Equal((double)transferCost, row.TransferCosts);
        Assert.Equal(subcontracts + expected.TimeCost + transferCost, row.TotalCost);
        Assert.Equal(expected.InvoiceAmount, row.Invoices);
        Assert.Equal(expected.CostOfWork, row.Coiw);
        Assert.Equal(expected.CostProfile, row.SumOfCostProfile);
        Assert.Equal((double)transferCost, row.PortSales);
        Assert.True((row.MstoneDue ?? 0d) >= 0d);
        Assert.True((row.DueDone ?? 0d) >= 0d);
        Assert.True((row.OnTime ?? 0d) >= 0d);
        Assert.Equal((double)expected.Hours, row.TotalHours);
        Assert.Equal((double)expected.Pay, row.PayCosts ?? 0d);
    }

    private static async Task SkipIfYearNotConfiguredAsync(RecreateSummariesPostgresTestHarness harness, int year)
    {
        var configured = await harness.ScalarIntAsync($"SELECT count(*)::int FROM fps.tblyearmaster WHERE fpsyear = {year}");
        Skip.If(configured == 0, $"FPS year {year} is not in tblyearmaster in the test database.");
    }

    /// <summary>
    /// Seeds one project, month 1, for one FPS year, with every source the step's 7 views read.
    /// Reference rows (profit centre, cost centre, workgroup, counters) are kept distinct per year.
    /// </summary>
    private static async Task SeedYearAsync(RecreateSummariesPostgresTestHarness harness, string project, int year, YearValues v)
    {
        var program = "PRS1";
        var testCode = harness.Id("T1");
        var workGroup = harness.Id($"WG{year}");
        var profitCentre = harness.Id($"PC{year}");
        var costCentre = Random.Shared.Next(700001, 799999);
        var counterOffset = year == harness.FpsYear ? 0 : 10;
        var hours = v.HoursSql ?? v.Hours.ToString(System.Globalization.CultureInfo.InvariantCulture);

        string Money(decimal value) => $"{value.ToString(System.Globalization.CultureInfo.InvariantCulture)}::money";

        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.tlkpprogram (programno, fpsyear, sector_name)
            SELECT '{program}', {year}, 'charge'
            WHERE NOT EXISTS (SELECT 1 FROM fps.tlkpprogram WHERE programno = '{program}' AND fpsyear = {year});

            INSERT INTO fps.tlkpproject
                (parentproject, projecttitle, program, customer, transferincome, custincome, projectstatus, disease,
                 contract, isdefraproject, incomeaccountcode, fpsyear)
            VALUES
                ('{project}', 'Project PMS', '{program}', 'Cust', 0::money, 0::money, 'Active', 'General',
                 'Contract', 0, 'IA1', {year});

            INSERT INTO fps.tblkpprofitcentre (profitcentre, profitcentrename, division, fpsyear)
            VALUES ('{profitCentre}', 'Profit Centre', (SELECT divname FROM fps.tlkpdivision LIMIT 1), {year});

            INSERT INTO fps.costcentre (costcentre, profitcentre, fpsyear)
            VALUES ({costCentre}, '{profitCentre}', {year});

            INSERT INTO fps.workgroup (workgroup, profitcentre, costcentre, fpsyear)
            VALUES ('{workGroup}', '{profitCentre}', {costCentre}, {year});

            INSERT INTO fps.projectmonth (project, monthno, costprofile, fpsyear)
            VALUES ('{project}', 1, {Money(v.CostProfile)}, {year});

            INSERT INTO fps.proj_subcontract (subcontcounter, project, month, amount, acctcode, fpsyear)
            VALUES
                ({910001 + counterOffset}, '{project}', 1, {Money(v.SubcontractEach)}, 'LargeAnimals', {year}),
                ({910002 + counterOffset}, '{project}', 1, {Money(v.SubcontractEach)}, 'Other', {year});

            INSERT INTO fps.timecostcalcs
                (workgroup, jobcode, project, month, staffid, name, chargerate, time, cost, pay, nonpay, overhead, fpsyear)
            VALUES
                ('{workGroup}', '{harness.Id("JC")}', '{project}', 1, '{harness.Id("S1")}', 'Staff', 1::money,
                 {hours}, {v.TimeCost.ToString(System.Globalization.CultureInfo.InvariantCulture)},
                 {Money(v.Pay)}, 0::money, 0::money, {year});

            INSERT INTO fps.milestone
                (project, milestoneref, objectiveref, plandate, actualdate, monthnofin, year, fpsyear)
            VALUES
                ('{project}', 'MS1', 'OBJ1', DATE '2026-01-10', DATE '2026-01-10', 1, '2026', {year});

            INSERT INTO fps.proj_invoice (projectparent, month, amount, costofwork, invoicecounter, fpsyear)
            VALUES ('{project}', 1, {Money(v.InvoiceAmount)}, {Money(v.CostOfWork)}, {920001 + counterOffset}, {year});

            INSERT INTO fps.testorproduct (itemcode, owner, jobstatus, defraunitprice, fpsyear)
            VALUES ('{testCode}', 'PA', 'AC', 1::money, {year});

            INSERT INTO fps.tlkptestreqmt (testcode, buyer, unitprice, norequired, projectbuyercode, active, fpsyear)
            VALUES ('{testCode}', '{project}', {Money(v.TestUnitPrice)}, 1, '{project}', 1, {year});

            INSERT INTO fps.tlkptestcapability (testcode, workgroup, planportfolio, fpsyear)
            VALUES ('{testCode}', '{workGroup}', '{project}', {year});

            INSERT INTO fps.monthlyoutput (buyer, workgroup, testcode, month, volume, fpsyear)
            VALUES ('{project}', '{workGroup}', '{testCode}', 1, 1, {year});
        ");
    }

    private sealed record YearValues(
        decimal CostProfile,
        decimal SubcontractEach,
        decimal Hours,
        decimal TimeCost,
        decimal Pay,
        decimal InvoiceAmount,
        decimal CostOfWork,
        decimal TestUnitPrice)
    {
        /// <summary>Optional literal for timecostcalcs.time, used to seed values a decimal cannot hold.</summary>
        public string? HoursSql { get; init; }
    }
}
