namespace ZenStates.Core.Hardware.Smu.Commands
{
    internal class GetVddgVoltage : BaseSMUCommand
    {
        public GetVddgVoltage(SMU smu) : base(smu) { }
        public CmdResult Execute(uint physicalCcd)
        {
            if (CanExecute() && smu.Rsmu.SMU_MSG_GetVddgVoltage > 0)
            {
                result.args[0] = physicalCcd;
                result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetVddgVoltage, ref result.args);
            }

            return base.Execute();
        }
    }
}
