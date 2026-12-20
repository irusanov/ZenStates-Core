namespace ZenStates.Core.Hardware.Smu.Commands
{
    internal class GetLclkLimits : BaseSMUCommand
    {
        public GetLclkLimits(SMU smu) : base(smu) { }
        public override CmdResult Execute()
        {
            if (CanExecute() && smu.Rsmu.SMU_MSG_GetLclkLimits > 0)
                result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetLclkLimits, ref result.args);

            return base.Execute();
        }
    }
}
