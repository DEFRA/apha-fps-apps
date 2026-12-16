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
public sealed class CreateFpsTotalsStepTests
{
    [SkippableFact]
    public async Task ExecuteCoreAsync_SuccessPath()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;

        var project = harness.Id("PRJ1");
        var program = $"P{harness.Prefix[2..6]}A";
        var profitCentre = harness.Id("PC1");
        var pcGrade = harness.Id("PCG1");
        var wgGrade = harness.Id("WG1");
        var staffId = harness.Id("S1");
        var spNumber = harness.Id("SP1");
        var animalType = harness.Id("AN1");
        var testCode = harness.Id("T1");
        var costCentre = Random.Shared.Next(700001, 799999);

        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.tlkpprogram (programno, fpsyear, sector_name)
            VALUES ('{program}', {harness.FpsYear}, 'charge');

            INSERT INTO fps.tlkpproject
                (parentproject, projecttitle, program, customer, transferincome, custincome, projectstatus, disease,
                 contract, plancaseworkdebit, pvsincome, budget_cvl, profit, isdefraproject, incomeaccountcode, fpsyear)
            VALUES
                ('{project}', 'Project', '{program}', 'Cust', 200::money, 100::money, 'Active', 'General',
                 'Contract', 10::money, 5::money, 50::money, 20::money, 0, 'IA1', {harness.FpsYear});

            INSERT INTO fps.tbladditionalcosts (jobcode, account, description, itemcost, fpsyear)
            VALUES ('{project}', 'A1', 'Additional', 1::money, {harness.FpsYear});

            INSERT INTO fps.tblanimals (animaltype, planbyweek, dailyrate, defradailyrate, fpsyear)
            VALUES ('{animalType}', false, 1::money, 1::money, {harness.FpsYear});

            INSERT INTO fps.tblanimalreq (jobcode, animaltype, numberofdays, numberofanimals, indcounter, fpsyear)
            VALUES ('{project}', '{animalType}', 1, 2, 990001, {harness.FpsYear});

            INSERT INTO fps.tblkpprofitcentre (profitcentre, profitcentrename, division, fpsyear)
            VALUES ('{profitCentre}', 'Profit Centre', (SELECT divname FROM fps.tlkpdivision LIMIT 1), {harness.FpsYear});

            INSERT INTO fps.profitcentregrade
                (pcgrade, divisiongrade, gradecode, profitcentre, chargerate, payrate, defrachargerate, fpsyear)
            VALUES
                ('{pcGrade}', 'D1', 'GC1', '{profitCentre}', 3::money, 7::money, 3::money, {harness.FpsYear});

            INSERT INTO fps.costcentre (costcentre, profitcentre, fpsyear)
            VALUES ({costCentre}, '{profitCentre}', {harness.FpsYear});

            INSERT INTO fps.workgroup (workgroup, profitcentre, costcentre, fpsyear)
            VALUES ('{harness.Id("WG")}', '{profitCentre}', {costCentre}, {harness.FpsYear});

            INSERT INTO fps.workgroupgrade (wggrade, profitcentregrade, gradecode, workgroup, fpsyear)
            VALUES ('{wgGrade}', '{pcGrade}', 'GC1', '{harness.Id("WG")}', {harness.FpsYear});

            INSERT INTO fps.tblemployee (spnumber, firstname, lastname, fpsyear)
            VALUES ('{spNumber}', 'Staff', 'One', {harness.FpsYear});

            INSERT INTO fps.tblwgemployee
                (pactid, spnumber, workgroupgrade, personstatus, personclass, hrspaid, leave, sickspecial, hrsavail,
                 makeavailable, timerecorder, fpsyear)
            VALUES
                ('{staffId}', '{spNumber}', '{wgGrade}', 'A', 'P', 37, 0, 0, 37, 1, 0, {harness.FpsYear});

            INSERT INTO fps.tblstaffjob (staffid, jobcode, plannedhours, fpsyear)
            VALUES ('{staffId}', '{project}', 1, {harness.FpsYear});

            INSERT INTO fps.testorproduct (itemcode, owner, jobstatus, defraunitprice, fpsyear)
            VALUES ('{testCode}', 'PA', 'AC', 1::money, {harness.FpsYear});

            INSERT INTO fps.tlkptestreqmt (testcode, buyer, unitprice, norequired, projectbuyercode, active, fpsyear)
            VALUES ('{testCode}', '{project}', 4::money, 1, '{project}', 1, {harness.FpsYear});
        ");

        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), 2026);
        var deleteStep = new DeleteFpsTotalsStep();
        var deleteResult = await deleteStep.ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        var step = new CreateFpsTotalsStep();

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        Assert.Equal("CreateFpsTotals", result.StepName);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await db.RsFpsYearTotals.AsNoTracking()
            .SingleAsync(x => x.ParentProject == project && x.FpsYear == harness.FpsYear);
        Assert.Equal(project, row.ParentProject);
        Assert.Equal(program, row.Program);
        Assert.Equal(1m, row.TotalAdditionalCosts);
        Assert.Equal(2d, row.TotalAnimalCosts);
        Assert.Equal(3d, row.TotalStaffCosts);
        Assert.Equal(4d, row.TotalTestCosts); // tlkptestreqmt: 1 x 4
        Assert.Equal(20d, row.TotalCosts); // additional 1 + animal 2 + staff 3 + test 4 + plancaseworkdebit 10
        Assert.Equal(300m, row.TotalIncome);
        Assert.Equal(7d, row.TotalPayCosts);
        Assert.Equal(harness.FpsYear, row.FpsYear);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_YearScopedJoinsPreventCrossYearFanout()
    {
        // Validation: CreateFpsTotals uses composite (ParentProject, FpsYear) joins, not jobcode-only.
        // This test ensures multi-year data does not cause row multiplication.

        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var year2 = harness.FpsYear - 1;

        var project = harness.Id("PRJ_SHARED");
        var program = $"P{harness.Prefix[2..6]}A";

        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.tlkpprogram (programno, fpsyear, sector_name)
            VALUES ('{program}', {harness.FpsYear}, 'charge'), ('{program}', {year2}, 'charge');

            -- Same project exists in BOTH years
            INSERT INTO fps.tlkpproject
                (parentproject, projecttitle, program, customer, transferincome, custincome, projectstatus, disease,
                 contract, plancaseworkdebit, pvsincome, budget_cvl, profit, isdefraproject, incomeaccountcode, fpsyear)
            VALUES
                ('{project}', 'Project Y1', '{program}', 'Cust', 200::money, 100::money, 'Active', 'General',
                 'Contract', 10::money, 5::money, 50::money, 20::money, 0, 'IA1', {harness.FpsYear}),
                ('{project}', 'Project Y2', '{program}', 'Cust', 300::money, 150::money, 'Active', 'General',
                 'Contract', 15::money, 7::money, 60::money, 25::money, 0, 'IA1', {year2});

            -- Costs only for year2 (different year from test execution)
            INSERT INTO fps.tbladditionalcosts (jobcode, account, description, itemcost, fpsyear)
            VALUES ('{project}', 'A1', 'Additional Y2', 5::money, {year2});
        ");

        // Delete any existing totals
        var deleteStep = new DeleteFpsTotalsStep();
        var deleteResult = await deleteStep.ExecuteAsync(
            new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), 2026),
            CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        // Execute CreateFpsTotals for current year (harness.FpsYear)
        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), 2026);
        var step = new CreateFpsTotalsStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert: Execution succeeds
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        // Assert: Only execution-year row is created (year-scoped run)
        var currentYearRow = await db.RsFpsYearTotals.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ParentProject == project && x.FpsYear == harness.FpsYear);
        
        var year2Row = await db.RsFpsYearTotals.AsNoTracking()
            .FirstOrDefaultAsync(x => x.ParentProject == project && x.FpsYear == year2);
        
        Assert.NotNull(currentYearRow);
        Assert.Null(year2Row);
        
        // Assert: Year 2026 totals are isolated from year2 costs (composite join prevents cross-year fanout)
        Assert.Equal(0m, currentYearRow.TotalAdditionalCosts);

        // Assert: Exactly 1 row for this project (current execution year only)
        var totalRowsForProject = await db.RsFpsYearTotals.AsNoTracking()
            .CountAsync(x => x.ParentProject == project);
        
        Assert.Equal(1, totalRowsForProject);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_NullHandling_FollowsBaselineExceptNotNullColumns()
    {
        // Baseline: the four view totals, pvsincome, plancaseworkdebit and totalpaycosts default to 0; the other
        // tlkpproject columns pass through. D2.1: custincome, transferincome and totalincome are NOT NULL in
        // fpsyeartotals, so they default to 0.
        // Source columns that allow NULL get NULL; the others get a value, so the test runs on any schema.
        // Where neither income allows NULL (as in dev), the income fallback cannot occur and is not tested.
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;

        async Task<bool> AllowsNullAsync(string column) =>
            await harness.ScalarStringAsync($@"
                SELECT is_nullable FROM information_schema.columns
                WHERE table_schema = 'fps' AND table_name = 'tlkpproject' AND column_name = '{column}'") == "YES";

        Skip.IfNot(await AllowsNullAsync("budget_cvl") && await AllowsNullAsync("profit"),
            "tlkpproject.budget_cvl or profit does not allow NULL in the test database.");

        var custIncomeNull = await AllowsNullAsync("custincome");
        var transferIncomeNull = await AllowsNullAsync("transferincome");
        var pvsIncomeNull = await AllowsNullAsync("pvsincome");
        var caseworkNull = await AllowsNullAsync("plancaseworkdebit");
        var managerNull = await AllowsNullAsync("manager");

        // Project 1: custincome NULL where allowed, transferincome 200.
        // Project 2, only where transferincome allows NULL: custincome 100, transferincome NULL.
        var project = harness.Id("PRJ_NULLS");
        var transferProject = harness.Id("PRJ_NULLT");
        var program = $"P{harness.Prefix[2..6]}N";

        var transferProjectRow = transferIncomeNull
            ? $@",
                ('{transferProject}', 'Project', '{program}', 'Cust', NULL, 100::money, 'Active', 'General', 'Contract',
                 10::money, 5::money, NULL, NULL, 'Mgr', 0, 'IA1', {harness.FpsYear})"
            : string.Empty;

        // No cost rows for these projects, so all four views return nothing for them.
        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.tlkpprogram (programno, fpsyear, sector_name)
            VALUES ('{program}', {harness.FpsYear}, 'charge');

            INSERT INTO fps.tlkpproject
                (parentproject, projecttitle, program, customer, transferincome, custincome, projectstatus, disease,
                 contract, plancaseworkdebit, pvsincome, budget_cvl, profit, manager, isdefraproject,
                 incomeaccountcode, fpsyear)
            VALUES
                ('{project}', 'Project', '{program}', 'Cust', 200::money,
                 {(custIncomeNull ? "NULL" : "100::money")}, 'Active', 'General', 'Contract',
                 {(caseworkNull ? "NULL" : "10::money")}, {(pvsIncomeNull ? "NULL" : "5::money")},
                 NULL, NULL, {(managerNull ? "NULL" : "'Mgr'")}, 0, 'IA1', {harness.FpsYear}){transferProjectRow};
        ");

        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), harness.FpsYear);
        var deleteResult = await new DeleteFpsTotalsStep().ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        var result = await new CreateFpsTotalsStep().ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await db.RsFpsYearTotals.AsNoTracking()
            .SingleAsync(x => x.ParentProject == project && x.FpsYear == harness.FpsYear);

        // Zero defaults, as in the baseline
        Assert.Equal(0m, row.TotalAdditionalCosts);
        Assert.Equal(0d, row.TotalAnimalCosts);
        Assert.Equal(0d, row.TotalStaffCosts);
        Assert.Equal(0d, row.TotalTestCosts);
        Assert.Equal(caseworkNull ? 0d : 10d, row.TotalCosts);
        Assert.Equal(pvsIncomeNull ? 0m : 5m, row.PvsIncome);
        Assert.Equal(caseworkNull ? 0m : 10m, row.PlanCaseworkDebit);
        Assert.Equal(0d, row.TotalPayCosts);

        // NOT NULL columns (D2.1)
        Assert.Equal(program, row.Program);
        Assert.Equal(custIncomeNull ? 0m : 100m, row.CustIncome);
        Assert.Equal(200m, row.TransferIncome);
        Assert.Equal(custIncomeNull ? 200m : 300m, row.TotalIncome);

        // Nullable columns keep NULL, as in the baseline
        Assert.Null(row.BudgetCvl);
        Assert.Null(row.RequiredProfit);
        Assert.Equal(managerNull ? null : "Mgr", row.Manager);

        if (transferIncomeNull)
        {
            var transferRow = await db.RsFpsYearTotals.AsNoTracking()
                .SingleAsync(x => x.ParentProject == transferProject && x.FpsYear == harness.FpsYear);
            Assert.Equal(100m, transferRow.CustIncome);
            Assert.Equal(0m, transferRow.TransferIncome);
            Assert.Equal(100m, transferRow.TotalIncome);
        }
    }
}
