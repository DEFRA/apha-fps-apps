using Apha.BatchJobs.Application.Jobs.ManualJobs.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.RecreateSummaries;
using Microsoft.EntityFrameworkCore;

namespace Apha.BatchJobs.Infrastructure.RecreateSummaries.Steps;

/// <summary>
/// Rebuilds fps.projectmonth3 for one FPS year, as sp_qryJobMonthCum does.
/// </summary>
internal sealed class CreateProjectMonthCumulativeStep : RecreateSummariesExecutionStepBase
{
    public override string StepName => "CreateProjectMonthCumulative";

    protected override async Task<int> ExecuteCoreAsync(RecreateSummariesExecutionContext context, CancellationToken cancellationToken)
    {
        var db = context.DbContext;
        var fpsYear = context.FpsYear;

        // Plain SUMs as in the baseline: a sum is NULL when every month is NULL.
        // sumofcostprofile is a GROUP BY column, stored as is.
        // Values are cast to numeric so the SQL works with money, numeric or double precision columns.
        return await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO fps.projectmonth3
                (endperiod, periodname, project, fpsyear, cumcost, cuminvoices, cumcoiw, cumportsales, cumprofile,
                 sumofcostprofile, sumofmstonedue, sumofdue__done, sumofontime, cumcwdebit, cumcwcredit,
                 cumtotalhours, cumsubcontracts, cumtestcosts, cumpaycosts)
            SELECT DISTINCT
                tp.endperiod,
                tp.periodname,
                pm2.project,
                pm2.fpsyear,
                SUM(pm2.totalcost::numeric),
                SUM(pm2.invoices::numeric),
                SUM(pm2.coiw::numeric),
                SUM(pm2.portsales::numeric),
                SUM(pm2.costprofile::numeric),
                pm2.sumofcostprofile,
                SUM(pm2.mstonedue::numeric),
                SUM(pm2.due__done::numeric),
                SUM(pm2.ontime::numeric),
                SUM(pmcw.cwdebit::numeric),
                SUM(pmcw.cwcredit::numeric),
                SUM(pm2.totalhours::numeric),
                SUM(pm2.subcontracts::numeric),
                SUM(pm2.transfercosts::numeric),
                SUM(pm2.paycosts::numeric)
            FROM fps.tblperiod tp
            INNER JOIN fps.tblkperiodmonth tpm
                ON tpm.periodname = tp.periodname AND tpm.fpsyear = tp.fpsyear
            INNER JOIN fps.projectmonth2 pm2
                ON pm2.monthno = tpm.monthno AND pm2.fpsyear = tp.fpsyear
            INNER JOIN fps.projectmonthcasework pmcw
                ON pmcw.monthno = pm2.monthno AND pmcw.project = pm2.project AND pmcw.fpsyear = pm2.fpsyear
            WHERE tp.fpsyear = {fpsYear}
            GROUP BY tp.endperiod, tp.periodname, pm2.project, pm2.fpsyear, pm2.sumofcostprofile;", cancellationToken);
    }
}
