using Apha.BatchJobs.Application.Jobs.ManualJobs.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Apha.BatchJobs.Infrastructure.RecreateSummaries.Steps;

internal sealed class CreateProjectMonthCaseworkStep : RecreateSummariesExecutionStepBase
{
    public override string StepName => "CreateProjectMonthCasework";

    protected override async Task<int> ExecuteCoreAsync(RecreateSummariesExecutionContext context, CancellationToken cancellationToken)
    {
        var db = context.DbContext;

        // As sp_CreateProjectMonthCasework: NULL debit or credit stays NULL. Cast through numeric so the SQL
        // works whether the view gives money, numeric or double precision.
        return await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO fps.projectmonthcasework (project, monthno, fpsyear, cwdebit, cwcredit)
            SELECT DISTINCT
                q.project,
                q.monthno,
                q.fpsyear,
                q.cwdebit::numeric::double precision,
                q.cwcredit::numeric::double precision
            FROM fps.qryprojectmonthcw q
            WHERE q.fpsyear = {context.FpsYear};", cancellationToken);
    }
}
