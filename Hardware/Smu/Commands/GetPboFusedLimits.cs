namespace ZenStates.Core.Hardware.Smu.Commands
{
    internal class GetPboFusedLimits : BaseSMUCommand
    {
        public GetPboFusedLimits(SMU smu) : base(smu) { }

        public Cpu.PboFusedLimits Limits { get; private set; }
        public override CmdResult Execute()
        {
            if (CanExecute())
            {
                bool olderSmu = smu.SMU_TYPE == SMU.SmuType.TYPE_APU0;

                Cpu.PboFusedLimits limits = new Cpu.PboFusedLimits();
                bool anyRead = false;

                if (smu.Rsmu.SMU_MSG_GetPboFusedPowerLimit > 0)
                {
                    result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetPboFusedPowerLimit, ref result.args);
                    anyRead |= result.Success;
                    limits.PowerLimit = (int)result.args[0];
                }
                if (smu.Rsmu.SMU_MSG_GetPboFusedSlowLimit > 0)
                {
                    ResetArgs();
                    result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetPboFusedSlowLimit, ref result.args);
                    anyRead |= result.Success;
                    limits.SlowLimit = (int)result.args[0];
                }
                if (smu.Rsmu.SMU_MSG_GetPboFusedFastLimit > 0)
                {
                    ResetArgs();
                    result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetPboFusedFastLimit, ref result.args);
                    anyRead |= result.Success;
                    limits.FastLimit = (int)result.args[0];
                }
                if (smu.Rsmu.SMU_MSG_GetPboFusedApuSlowLimit > 0)
                {
                    ResetArgs();
                    result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetPboFusedApuSlowLimit, ref result.args);
                    anyRead |= result.Success;
                    limits.ApuSlowLimit = (int)result.args[0];
                }
                if (smu.Rsmu.SMU_MSG_GetPboFusedVrmVddTdcCurrent > 0)
                {
                    ResetArgs();

                    if (olderSmu)
                        result.args[0] = 4;

                    result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetPboFusedVrmVddTdcCurrent, ref result.args);
                    anyRead |= result.Success;
                    limits.VrmVddTdcCurrent = (int)result.args[0];
                }
                if (smu.Rsmu.SMU_MSG_GetPboFusedVrmSocTdcCurrent > 0)
                {
                    ResetArgs();

                    if (olderSmu)
                        result.args[0] = 6;

                    result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetPboFusedVrmSocTdcCurrent, ref result.args);
                    anyRead |= result.Success;
                    limits.VrmSocTdcCurrent = (int)result.args[0];
                }

                if (smu.Rsmu.SMU_MSG_GetPboFusedEdcCurrent > 0)
                {
                    ResetArgs();
                    result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetPboFusedEdcCurrent, ref result.args);
                    anyRead |= result.Success;
                    limits.EdcCurrent = (int)result.args[0];
                }

                Limits = limits;

                // A value that could not be read stays 0
                if (anyRead)
                    result.status = SMU.Status.OK;
            }

            return base.Execute();
        }
    }
}
