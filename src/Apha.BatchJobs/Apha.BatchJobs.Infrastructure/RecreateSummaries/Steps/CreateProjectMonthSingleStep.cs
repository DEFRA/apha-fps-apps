using Apha.BatchJobs.Application.Jobs.ManualJobs.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Apha.BatchJobs.Infrastructure.RecreateSummaries.Steps;

/// <summary>
/// Rebuilds fps.projectmonth2 for one FPS year. Equivalent of the SQL Server sp_qryJobMonth_Single:
/// the same LEFT JOINs and null-to-zero defaults, with fpsyear added to every join because all years
/// share the same tables and views in PostgreSQL. Runs as a single INSERT ... SELECT so source values
/// are never read into .NET (unconstrained numeric values can exceed System.Decimal).
/// </summary>
internal sealed class CreateProjectMonthSingleStep : RecreateSummariesExecutionStepBase
{
    public override string StepName => "CreateProjectMonthSingle";

    protected override async Task<int> ExecuteCoreAsync(RecreateSummariesExecutionContext context, CancellationToken cancellationToken)
    {
        var db = context.DbContext;
        var fpsYear = context.FpsYear;

        // Every view join carries fpsyear: without it a project/month matches the same project/month in every year.
        // Coalesced values are cast to numeric first so the statement works whether the source column is money or numeric.
        // projectmonth columns (costprofile) and nullable columns (milestones, sumofcostprofile) pass through unchanged.
        return await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO fps.projectmonth2
    (project, monthno, fpsyear, costprofile, subcontracts, animals, nonanimal,
     timecosts, transfercosts, totalcost, invoices, coiw, sumofcostprofile,
     portsales, mstonedue, due__done, ontime, totalhours, paycosts)
SELECT
    pm.project,
    pm.monthno,
    pm.fpsyear,
    pm.costprofile,
    COALESCE(sc.total::numeric, 0),
    COALESCE(sc.animals::numeric, 0),
    COALESCE(sc.other::numeric, 0),
    COALESCE(tm.sumofcost::numeric, 0),
    COALESCE(tr.sumoftransfercost::numeric, 0),
    COALESCE(sc.total::numeric, 0) + COALESCE(tm.sumofcost::numeric, 0) + COALESCE(tr.sumoftransfercost::numeric, 0),
    COALESCE(iv.sumofamount1::numeric, 0),
    COALESCE(iv.workcost::numeric, 0),
    tp.sumofcostprofile,
    COALESCE(ps.fee::numeric, 0),
    ms.mstonedue,
    ms.due__done,
    ms.ontime,
    COALESCE(tm.sumofhours::numeric, 0),
    COALESCE(tm.sumofpayrate::numeric, 0)
FROM fps.projectmonth pm
LEFT JOIN fps.qryjobmonth_subcontracts sc
    ON sc.project = pm.project AND sc.month = pm.monthno AND sc.fpsyear = pm.fpsyear
LEFT JOIN fps.qryjobmonth_time tm
    ON tm.project = pm.project AND tm.month = pm.monthno AND tm.fpsyear = pm.fpsyear
LEFT JOIN fps.qryjobmonthmilestone ms
    ON ms.project = pm.project AND ms.duemonth = pm.monthno AND ms.fpsyear = pm.fpsyear
LEFT JOIN fps.qryjobmonth_transferstotal tr
    ON tr.project = pm.project AND tr.month = pm.monthno AND tr.fpsyear = pm.fpsyear
LEFT JOIN fps.qryjobmonth_invoices iv
    ON iv.projectparent = pm.project AND iv.month = pm.monthno AND iv.fpsyear = pm.fpsyear
LEFT JOIN fps.qryjobmonthportfoliosales ps
    ON ps.planportfolio = pm.project AND ps.month = pm.monthno AND ps.fpsyear = pm.fpsyear
LEFT JOIN fps.qryjobmonth_totprofile tp
    ON tp.project = pm.project AND tp.fpsyear = pm.fpsyear
WHERE pm.fpsyear = {fpsYear};", cancellationToken);
    }
}
