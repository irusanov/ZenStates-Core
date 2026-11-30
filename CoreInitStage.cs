namespace ZenStates.Core
{
    /// <summary>
    /// The initialization stages <see cref="Cpu"/> reports through <see cref="CoreOptions.InitProgress"/>, in the order
    /// they run. The names are a contract: applications look up their text by name (e.g. "CoreStage.Smu").
    /// </summary>
    public enum CoreInitStage
    {
        Cpuid,
        PawnIoModules,
        Smu,
        CpuTopology,
        MemoryConfiguration,
        Bclk,
        Aod,
        Apob,
        SystemInfo,
        AsusWmi,
        PowerTable,
        SmuTest,
    }

    /// <summary>
    /// Called by <see cref="Cpu"/> as it starts an initialization stage.
    /// </summary>
    /// <param name="stage">The stage being started.</param>
    /// <param name="detail">
    /// Extra English text for the stage, shown as is (the BCLK stage uses it for the measurement method); null for none.
    /// </param>
    public delegate void InitProgressHandler(CoreInitStage stage, string detail);
}
