using Apha.BatchJobs.Application.Jobs.ManualJobs.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.RecreateSummaries;
using Apha.BatchJobs.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Apha.BatchJobs.Infrastructure.RecreateSummaries.Steps;

internal sealed class CreateTimeCostCalcsStep : RecreateSummariesExecutionStepBase
{
    public override string StepName => "CreateTimeCostCalcs";

    protected override async Task<int> ExecuteCoreAsync(RecreateSummariesExecutionContext context, CancellationToken cancellationToken)
    {
        var db = context.DbContext;

        // NULLs follow the baseline, except workgroup: it is part of the key and NOT NULL, so it defaults to ''.
        // ChargeRate, Pay, NonPay and OverHead are cast to numeric(19,4), not money: PostgreSQL money keeps
        // 2 decimal places, while SQL Server money and the target columns keep 4 (DBA check A13, D5.3).
        return await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO fps.timecostcalcs
                (workgroup, jobcode, project, month, staffid, gradecode, name, chargerate, class, time, cost, division, pay, nonpay, overhead, fpsyear)
            SELECT DISTINCT
                COALESCE(wgg.workgroup, ''),
                mt.timecode,
                tcv.parentproject,
                mt.month,
                vps.pactid,
                wgg.gradecode,
                vps.name,
                (
                    CASE p.isdefraproject
                        WHEN 0 THEN pcg.chargerate::numeric
                        ELSE pcg.defrachargerate::numeric
                    END
                )::numeric(19,4),
                CASE WHEN prg.sector_name = 'Charge' THEN 'Charge' ELSE 'Free' END,
                mt.hours,
                (
                    CASE WHEN prg.sector_name = 'Charge' THEN mt.hours ELSE 0 END::numeric *
                    CASE p.isdefraproject
                        WHEN 0 THEN pcg.chargerate::numeric
                        ELSE pcg.defrachargerate::numeric
                    END
                )::double precision,
                pc.division,
                (mt.hours::numeric * pcg.payrate::numeric)::numeric(19,4),
                (mt.hours::numeric * pcg.npr::numeric)::numeric(19,4),
                (mt.hours::numeric * pcg.ohr::numeric)::numeric(19,4),
                p.fpsyear
            FROM fps.tblkpprofitcentre pc
            JOIN fps.profitcentregrade pcg
                ON pc.profitcentre = pcg.profitcentre
                AND pcg.fpsyear = pc.fpsyear
            JOIN fps.workgroupgrade wgg
                ON pcg.pcgrade = wgg.profitcentregrade
                AND wgg.fpsyear = pcg.fpsyear
            JOIN fps.vpacttblstaff vps
                ON wgg.wggrade = vps.workgroupgrade
                AND vps.fpsyear = wgg.fpsyear
            JOIN fps.monthlytime mt
                ON vps.pactid = mt.pactstaffid
                AND mt.fpsyear = vps.fpsyear
            JOIN fps.timecodevalid tcv
                ON mt.workgroup = tcv.workgroup
                AND mt.timecode = tcv.timecode
                AND mt.parentproject = tcv.parentproject
                AND tcv.fpsyear = mt.fpsyear
            JOIN fps.tlkpproject p
                ON tcv.parentproject = p.parentproject
                AND p.fpsyear = tcv.fpsyear
            JOIN fps.tlkpprogram prg
                ON p.program = prg.programno
                AND prg.fpsyear = p.fpsyear
            WHERE p.fpsyear = {context.FpsYear};", cancellationToken);
    }
}
