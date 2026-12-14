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
public sealed class CreateTimeCostCalcsStepTests
{
    [SkippableFact]
    public async Task ExecuteCoreAsync_SuccessPath()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var expectedDivision = (await harness.ScalarStringAsync("SELECT divname::text FROM fps.tlkpdivision LIMIT 1")) ?? string.Empty;

        var (project, jobCode, pactId, workGroup) = await SeedOneTimeEntryAsync(harness, hours: "8", chargeRate: "10", payRate: "5", npr: "2", ohr: "1");

        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), 2026);
        var deleteStep = new DeleteTimeCostCalcsStep();
        var deleteResult = await deleteStep.ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        var step = new CreateTimeCostCalcsStep();
        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);
        // Assert
        Assert.Equal("CreateTimeCostCalcs", result.StepName);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        // Validate output in RsTimeCostCalcs
        var row = await db.RsTimeCostCalcs.AsNoTracking()
            .SingleAsync(x => x.Project == project && x.JobCode == jobCode && x.StaffId == pactId);
        Assert.Equal(workGroup, row.WorkGroup);
        Assert.Equal(jobCode, row.JobCode);
        Assert.Equal(project, row.Project);
        Assert.Equal(1, row.Month);
        Assert.Equal(pactId, row.StaffId);
        Assert.Equal("GC1", row.GradeCode);
        Assert.Equal("One, Staff", row.Name);
        Assert.Equal(10m, row.ChargeRate); // IsDefraProject = 0
        Assert.Equal("Charge", row.Class);
        Assert.Equal(8d, row.Time);
        Assert.Equal(8d * 10d, row.Cost ?? 0d);
        Assert.Equal(expectedDivision, row.Division);
        Assert.Equal(8m * 5m, row.Pay);
        Assert.Equal(8m * 2m, row.NonPay);
        Assert.Equal(8m * 1m, row.Overhead);
        Assert.Equal(harness.FpsYear, row.FpsYear);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_KeepsFourDecimalPlaces_DoesNotRoundToPence()
    {
        // Baseline SQL Server money kept 4 decimal places. The step used to cast to PostgreSQL money, which
        // rounds to 2 (DBA check A13). 7.5 hours at 23.45, 2.35 and 1.15 give values with a third decimal place.
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;

        var payType = await harness.ScalarStringAsync(@"
            SELECT data_type FROM information_schema.columns
            WHERE table_schema = 'fps' AND table_name = 'timecostcalcs' AND column_name = 'pay'");
        Skip.If(payType != "numeric", $"timecostcalcs.pay is {payType ?? "missing"} in the test database, not numeric.");

        var (project, jobCode, pactId, _) = await SeedOneTimeEntryAsync(harness, hours: "7.5", chargeRate: "10", payRate: "23.45", npr: "2.35", ohr: "1.15");

        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), harness.FpsYear);
        var deleteResult = await new DeleteTimeCostCalcsStep().ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        var result = await new CreateTimeCostCalcsStep().ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await db.RsTimeCostCalcs.AsNoTracking()
            .SingleAsync(x => x.Project == project && x.JobCode == jobCode && x.StaffId == pactId);
        Assert.Equal(175.875m, row.Pay);      // not 175.88
        Assert.Equal(17.625m, row.NonPay);    // not 17.63
        Assert.Equal(8.625m, row.Overhead);   // not 8.63
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_NullNonPayRate_StaysNullAsInBaseline()
    {
        // D5.4: the step used to store 0 where the baseline stores NULL.
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var (project, jobCode, pactId, workGroup) = await SeedOneTimeEntryAsync(harness, hours: "8", chargeRate: "10", payRate: "5", npr: "2", ohr: "1");

        await SetNullOrSkipAsync(harness, "profitcentregrade.npr", $@"
            UPDATE fps.profitcentregrade SET npr = NULL
            WHERE pcgrade IN (SELECT profitcentregrade FROM fps.workgroupgrade
                              WHERE workgroup = '{workGroup}' AND fpsyear = {harness.FpsYear})
              AND fpsyear = {harness.FpsYear};");

        var row = await RunDeleteThenStepAsync(harness, project, jobCode, pactId);
        Assert.Null(row.NonPay);          // not 0
        Assert.Equal(8m * 5m, row.Pay);   // other rates unaffected
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_NullGradeCode_StaysNullAsInBaseline()
    {
        // D5.4: the step used to store '' where the baseline stores NULL.
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var (project, jobCode, pactId, workGroup) = await SeedOneTimeEntryAsync(harness, hours: "8", chargeRate: "10", payRate: "5", npr: "2", ohr: "1");

        await SetNullOrSkipAsync(harness, "workgroupgrade.gradecode", $@"
            UPDATE fps.workgroupgrade SET gradecode = NULL
            WHERE workgroup = '{workGroup}' AND fpsyear = {harness.FpsYear};");

        var row = await RunDeleteThenStepAsync(harness, project, jobCode, pactId);
        Assert.Null(row.GradeCode);       // not ''
    }

    private static async Task SetNullOrSkipAsync(RecreateSummariesPostgresTestHarness harness, string column, string sql)
    {
        try
        {
            await harness.ExecuteSqlAsync(sql);
        }
        catch (PostgresException ex) when (ex.SqlState == "23502")
        {
            Skip.If(true, $"{column} is NOT NULL in the test database.");
        }
    }

    private static async Task<RsTimeCostCalcsTable> RunDeleteThenStepAsync(
        RecreateSummariesPostgresTestHarness harness, string project, string jobCode, string pactId)
    {
        var db = harness.DbContext;
        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), harness.FpsYear);

        var deleteResult = await new DeleteTimeCostCalcsStep().ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        var result = await new CreateTimeCostCalcsStep().ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        return await db.RsTimeCostCalcs.AsNoTracking()
            .SingleAsync(x => x.Project == project && x.JobCode == jobCode && x.StaffId == pactId);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_NullDefraFlag_UsesDefraRateAsInBaseline()
    {
        // D5.2: the baseline's CASE isdefraproject WHEN 0 ... ELSE DefraChargeRate charges the Defra rate when
        // the flag is NULL, as steps 15-17 now do.
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;

        var (project, jobCode, pactId, _) = await SeedOneTimeEntryAsync(harness, hours: "8", chargeRate: "10", payRate: "5", npr: "2", ohr: "1");

        try
        {
            await harness.ExecuteSqlAsync($@"
                UPDATE fps.tlkpproject SET isdefraproject = NULL
                WHERE parentproject = '{project}' AND fpsyear = {harness.FpsYear};");
        }
        catch (PostgresException ex) when (ex.SqlState == "23502")
        {
            Skip.If(true, "tlkpproject.isdefraproject is NOT NULL in the test database.");
        }

        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), harness.FpsYear);
        var deleteResult = await new DeleteTimeCostCalcsStep().ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        var result = await new CreateTimeCostCalcsStep().ExecuteAsync(context, CancellationToken.None);
        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await db.RsTimeCostCalcs.AsNoTracking()
            .SingleAsync(x => x.Project == project && x.JobCode == jobCode && x.StaffId == pactId);
        Assert.Equal(12m, row.ChargeRate);    // Defra rate, not 10
        Assert.Equal(8d * 12d, row.Cost ?? 0d);
    }

    /// <summary>
    /// Seeds one Charge project with one staff member who booked <paramref name="hours"/> in month 1 of the
    /// harness year, against a profit centre grade with the given rates (SQL literals; the Defra rate is 12).
    /// </summary>
    private static async Task<(string Project, string JobCode, string PactId, string WorkGroup)> SeedOneTimeEntryAsync(
        RecreateSummariesPostgresTestHarness harness, string hours, string chargeRate, string payRate, string npr, string ohr)
    {
        var project = harness.Id("P1");
        var program = $"P{harness.Prefix[2..6]}B";
        var workGroup = harness.Id("WG");
        var jobCode = harness.Id("JC1");
        var pactId = harness.Id("S1");
        var spNumber = harness.Id("SP1");
        var wgGrade = harness.Id("WG1");
        var pcGrade = harness.Id("PCG1");
        var profitCentre = harness.Id("PC1");
        var costCentre = Random.Shared.Next(700001, 799999);

        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.tlkpprogram (programno, fpsyear, sector_name)
            VALUES ('{program}', {harness.FpsYear}, 'Charge');

            INSERT INTO fps.tlkpproject
                (parentproject, projecttitle, program, customer, transferincome, custincome, projectstatus, disease,
                 contract, isdefraproject, incomeaccountcode, fpsyear)
            SELECT
                '{project}',
                'Project',
                '{program}',
                p.customer,
                0::money,
                0::money,
                p.projectstatus,
                p.disease,
                p.contract,
                0,
                p.incomeaccountcode,
                {harness.FpsYear}
            FROM fps.tlkpproject p
            WHERE p.fpsyear = {harness.FpsYear}
            LIMIT 1;

            INSERT INTO fps.tblkpprofitcentre (profitcentre, profitcentrename, division, fpsyear)
            VALUES ('{profitCentre}', 'Profit Centre', (SELECT divname FROM fps.tlkpdivision LIMIT 1), {harness.FpsYear});

            INSERT INTO fps.profitcentregrade
                (pcgrade, divisiongrade, gradecode, profitcentre, chargerate, payrate, npr, ohr, defrachargerate, fpsyear)
            VALUES
                ('{pcGrade}', 'D1', 'GC1', '{profitCentre}', {chargeRate}::money, {payRate}::money, {npr}::money, {ohr}::money, 12::money, {harness.FpsYear});

            INSERT INTO fps.costcentre (costcentre, profitcentre, fpsyear)
            VALUES ({costCentre}, '{profitCentre}', {harness.FpsYear});

            INSERT INTO fps.workgroup (workgroup, profitcentre, costcentre, fpsyear)
            VALUES ('{workGroup}', '{profitCentre}', {costCentre}, {harness.FpsYear});

            INSERT INTO fps.workgroupgrade
                (wggrade, profitcentregrade, gradecode, workgroup, fpsyear)
            VALUES
                ('{wgGrade}', '{pcGrade}', 'GC1', '{workGroup}', {harness.FpsYear});

            INSERT INTO fps.tblemployee (spnumber, firstname, lastname, fpsyear)
            VALUES ('{spNumber}', 'Staff', 'One', {harness.FpsYear});

            INSERT INTO fps.tblwgemployee
                (pactid, spnumber, workgroupgrade, personstatus, personclass, hrspaid, leave, sickspecial, hrsavail,
                 makeavailable, timerecorder, fpsyear)
            VALUES
                ('{pactId}', '{spNumber}', '{wgGrade}', 'A', 'P', 37, 0, 0, 37, 1, 0, {harness.FpsYear});

            INSERT INTO fps.timecodevalid (timecode, workgroup, parentproject, active, fpsyear)
            VALUES ('{jobCode}', '{workGroup}', '{project}', true, {harness.FpsYear});

            INSERT INTO fps.monthlytime
                (pactstaffid, timecode, month, parentproject, workgroup, hours, fpsyear)
            VALUES
                ('{pactId}', '{jobCode}', 1, '{project}', '{workGroup}', {hours}, {harness.FpsYear});
        ");

        return (project, jobCode, pactId, workGroup);
    }

    [SkippableFact]
    public async Task ExecuteCoreAsync_WhenProfitCentreExistsInSeveralYears_UsesOnlyTheRunYearsProfitCentre()
    {
        await using var harness = await RecreateSummariesPostgresTestHarness.CreateAsync();
        var db = harness.DbContext;
        var currentDivision = await harness.ScalarStringAsync("SELECT divname::text FROM fps.tlkpdivision ORDER BY divname LIMIT 1");
        var priorDivision = await harness.ScalarStringAsync("SELECT divname::text FROM fps.tlkpdivision ORDER BY divname OFFSET 1 LIMIT 1");
        Skip.If(currentDivision is null || priorDivision is null, "Needs at least two fps.tlkpdivision rows.");

        var project = harness.Id("P1");
        var program = $"P{harness.Prefix[2..6]}B";
        var workGroup = harness.Id("WG");
        var jobCode = harness.Id("JC1");
        var pactId = harness.Id("S1");
        var spNumber = harness.Id("SP1");
        var wgGrade = harness.Id("WG1");
        var pcGrade = harness.Id("PCG1");
        var profitCentre = harness.Id("PC1");
        var costCentre = Random.Shared.Next(700001, 799999);

        await harness.ExecuteSqlAsync($@"
            INSERT INTO fps.tlkpprogram (programno, fpsyear, sector_name)
            VALUES ('{program}', {harness.FpsYear}, 'Charge');

            INSERT INTO fps.tlkpproject
                (parentproject, projecttitle, program, customer, transferincome, custincome, projectstatus, disease,
                 contract, isdefraproject, incomeaccountcode, fpsyear)
            SELECT
                '{project}',
                'Project',
                '{program}',
                p.customer,
                0::money,
                0::money,
                p.projectstatus,
                p.disease,
                p.contract,
                0,
                p.incomeaccountcode,
                {harness.FpsYear}
            FROM fps.tlkpproject p
            WHERE p.fpsyear = {harness.FpsYear}
            LIMIT 1;

            INSERT INTO fps.tblkpprofitcentre (profitcentre, profitcentrename, division, fpsyear)
            VALUES ('{profitCentre}', 'Profit Centre Current', '{currentDivision}', {harness.FpsYear}),
                   ('{profitCentre}', 'Profit Centre Prior', '{priorDivision}', {harness.FpsYear - 1});

            INSERT INTO fps.profitcentregrade
                (pcgrade, divisiongrade, gradecode, profitcentre, chargerate, payrate, npr, ohr, defrachargerate, fpsyear)
            VALUES
                ('{pcGrade}', 'D1', 'GC1', '{profitCentre}', 10::money, 5::money, 2::money, 1::money, 12::money, {harness.FpsYear});

            INSERT INTO fps.costcentre (costcentre, profitcentre, fpsyear)
            VALUES ({costCentre}, '{profitCentre}', {harness.FpsYear});

            INSERT INTO fps.workgroup (workgroup, profitcentre, costcentre, fpsyear)
            VALUES ('{workGroup}', '{profitCentre}', {costCentre}, {harness.FpsYear});

            INSERT INTO fps.workgroupgrade
                (wggrade, profitcentregrade, gradecode, workgroup, fpsyear)
            VALUES
                ('{wgGrade}', '{pcGrade}', 'GC1', '{workGroup}', {harness.FpsYear});

            INSERT INTO fps.tblemployee (spnumber, firstname, lastname, fpsyear)
            VALUES ('{spNumber}', 'Staff', 'One', {harness.FpsYear});

            INSERT INTO fps.tblwgemployee
                (pactid, spnumber, workgroupgrade, personstatus, personclass, hrspaid, leave, sickspecial, hrsavail,
                 makeavailable, timerecorder, fpsyear)
            VALUES
                ('{pactId}', '{spNumber}', '{wgGrade}', 'A', 'P', 37, 0, 0, 37, 1, 0, {harness.FpsYear});

            INSERT INTO fps.timecodevalid (timecode, workgroup, parentproject, active, fpsyear)
            VALUES ('{jobCode}', '{workGroup}', '{project}', true, {harness.FpsYear});

            INSERT INTO fps.monthlytime
                (pactstaffid, timecode, month, parentproject, workgroup, hours, fpsyear)
            VALUES
                ('{pactId}', '{jobCode}', 1, '{project}', '{workGroup}', 8, {harness.FpsYear});
        ");

        var context = new RecreateSummariesExecutionContext(db, new NpgsqlConnection(), harness.FpsYear);
        var deleteStep = new DeleteTimeCostCalcsStep();
        var deleteResult = await deleteStep.ExecuteAsync(context, CancellationToken.None);
        Assert.True(deleteResult.Status == StepStatus.Success, deleteResult.ErrorMessage);

        var step = new CreateTimeCostCalcsStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Status == StepStatus.Success, result.ErrorMessage);

        var row = await db.RsTimeCostCalcs.AsNoTracking()
            .SingleAsync(x => x.Project == project && x.JobCode == jobCode && x.StaffId == pactId);
        Assert.Equal(currentDivision, row.Division);
        Assert.Equal(harness.FpsYear, row.FpsYear);
    }
}
