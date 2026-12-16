using Apha.BatchJobs.Application.Jobs.ManualJobs.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.RecreateSummaries;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Apha.BatchJobs.Infrastructure.RecreateSummaries.Steps;

/// <summary>
/// Rebuilds fps.fpsyeartotals for one FPS year, as sp_createFPSTotals does.
/// </summary>
internal sealed class CreateFpsTotalsStep : RecreateSummariesExecutionStepBase
{
    private readonly ILogger<CreateFpsTotalsStep> _logger;

    public CreateFpsTotalsStep()
        : this(NullLogger<CreateFpsTotalsStep>.Instance)
    {
    }

    public CreateFpsTotalsStep(ILogger<CreateFpsTotalsStep> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public override string StepName => "CreateFpsTotals";

    protected override async Task<int> ExecuteCoreAsync(RecreateSummariesExecutionContext context, CancellationToken cancellationToken)
    {
        var db = context.DbContext;
        var fpsYear = context.FpsYear;

        // NULL handling follows the baseline, except program, custincome, transferincome and totalincome:
        // these are NOT NULL in fpsyeartotals, so they default to '' or 0 (accepted difference D2.1).
        // Values are cast to numeric so the SQL works with money or numeric columns.
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO fps.fpsyeartotals
                (parentproject, program, totaladditionalcosts, totalanimalcosts, totalstaffcosts, totaltestcosts,
                 totalcosts, custincome, transferincome, totalincome, budget_cvl, requiredprofit, manager,
                 customer, projectstatus, pvsincome, plancaseworkdebit, totalpaycosts, fpsyear)
            SELECT DISTINCT
                p.parentproject,
                COALESCE(p.program, ''),
                COALESCE(ad.totaladditionalcosts::numeric, 0),
                COALESCE(an.totalanimalcosts::numeric, 0),
                COALESCE(st.totalstaffcosts::numeric, 0),
                COALESCE(ts.totaltestcosts::numeric, 0),
                COALESCE(ad.totaladditionalcosts::numeric, 0)
                    + COALESCE(an.totalanimalcosts::numeric, 0)
                    + COALESCE(st.totalstaffcosts::numeric, 0)
                    + COALESCE(ts.totaltestcosts::numeric, 0)
                    + COALESCE(p.plancaseworkdebit::numeric, 0),
                COALESCE(p.custincome::numeric, 0),
                COALESCE(p.transferincome::numeric, 0),
                COALESCE(p.custincome::numeric, 0) + COALESCE(p.transferincome::numeric, 0),
                p.budget_cvl,
                p.profit,
                p.manager,
                p.customer,
                p.projectstatus,
                COALESCE(p.pvsincome::numeric, 0),
                COALESCE(p.plancaseworkdebit::numeric, 0),
                COALESCE(st.totalpaycosts::numeric, 0),
                p.fpsyear
            FROM fps.tlkpproject p
            LEFT JOIN fps.qrytotaladditionalcosts ad
                ON ad.jobcode = p.parentproject AND ad.fpsyear = p.fpsyear
            LEFT JOIN fps.qrytotalanimalcosts an
                ON an.jobcode = p.parentproject AND an.fpsyear = p.fpsyear
            LEFT JOIN fps.qrytotalstaffcosts st
                ON st.jobcode = p.parentproject AND st.fpsyear = p.fpsyear
            LEFT JOIN fps.qrytotaltestcosts ts
                ON ts.jobcode = p.parentproject AND ts.fpsyear = p.fpsyear
            WHERE p.fpsyear = {fpsYear};", cancellationToken);

        _logger.LogInformation("CreateFpsTotals inserted {RowCount} rows for year {FpsYear}", inserted, fpsYear);
        return inserted;
    }
}
