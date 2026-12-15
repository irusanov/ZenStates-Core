namespace ZenStates.Core.Hardware.Smu.Commands
{
    internal class GetFusedTempLimit : BaseSMUCommand
    {
        public GetFusedTempLimit(SMU smu) : base(smu) { }
        public override CmdResult Execute()
        {
            if (CanExecute() && smu.Rsmu.SMU_MSG_GetFusedTempLimit > 0)
                result.status = smu.SendRsmuCommand(smu.Rsmu.SMU_MSG_GetFusedTempLimit, ref result.args);

            return base.Execute();
        }
    }
}
