using ZenStates.Core.Drivers;

namespace ZenStates.Core
{
    public class CoreOptions
    {
        public static CoreOptions Current { get; internal set; } = new CoreOptions();

        public struct ModuleSettings
        {
            public bool? Enabled { get; set; }
            public bool? Autorefresh { get; set; }
            public int? AutorefreshInterval { get; set; }
        }

        public const int DefaultAutorefreshIntervalMs = 1000;

        public bool PrintSerialNumbers { get; set; }

        /// <summary>
        /// Load the InpOut driver (<see cref="Drivers.IODriver"/>). On by default. When off, the driver is not loaded or
        /// installed at all and <see cref="Cpu.io"/> is null; what needs it (AOD, the BCLK clock registers and
        /// measurement, the legacy BIOS region read for the AGESA version, the InpOut APOB reader) is unavailable, and
        /// the rest of the core works through the PawnIO modules.
        /// </summary>
        public bool LoadInpOutDriver { get; set; } = true;

        /// <summary>
        /// Read the SPD, the hub / PMIC telemetry and the DDR4 thermal sensors on a background thread, so
        /// <see cref="Cpu"/> starts without waiting for hundreds of ms of SMBus traffic. Off by default: then
        /// <see cref="Hardware.DRAM.MemoryConfig.SpdInfo"/>, <see cref="Hardware.DRAM.MemoryConfig.Ddr4Spd"/>,
        /// <see cref="Hardware.DRAM.MemoryConfig.Ddr4ThermalSensors"/> and the module manufacturers are complete
        /// when the constructor returns. When on, they are empty until <see cref="Hardware.DRAM.MemoryConfig.SpdInfoLoaded"/>
        /// is raised (or <see cref="Hardware.DRAM.MemoryConfig.WaitForSpdInfo"/> returns true), and the consumer must
        /// handle that.
        /// </summary>
        public bool SpdLoadInBackground { get; set; } = true;
        public ModuleSettings IoModule { get; set; }
        public ModuleSettings Timings { get; set; }
        public ModuleSettings Aod { get; set; }
        public ModuleSettings Wmi { get; set; }
        public ModuleSettings Sensors { get; set; }

        /// <summary>
        /// The driver that reads the APOB: <see cref="ApobDriverType.Auto"/> (default) takes the PawnIO AMDAPOB
        /// module when it loads and InpOut otherwise; <see cref="ApobDriverType.PawnIo"/> or
        /// <see cref="ApobDriverType.InpOut"/> use only that one.
        /// </summary>
        public ApobDriverType ApobDriver { get; set; } = ApobDriverType.Auto;

        /// <summary>
        /// Measure the reference clock of the memory side on a background thread after start
        /// (<see cref="Hardware.Bclk.RefreshMemoryBclk"/>), so MEMCLK, UCLK, FCLK and the timings in ns follow the real clock.
        /// Off by default; needs InpOut. When off, or until the measurement is done, the PLL register is used.
        /// <para>
        /// This switch also controls every access to the PCI configuration space (ECAM / MCFG range) through InpOut
        /// (<see cref="Cpu.IoWriteSmn"/>, <see cref="Cpu.IoReadSmn"/>): the measurement starts the UMC clock counter that way,
        /// and with Secure PCI enabled Windows can stop with SECURE_PCI_CONFIG_SPACE_ACCESS_VIOLATION (0x1EA) when that range
        /// is mapped directly. With it off those calls fail without touching the range.
        /// </para>
        /// </summary>
        public bool MeasureMemoryBclk { get; set; } = false;

        /// <summary>
        /// How often the memory side reference clock is measured again after start, in ms, as some boards let tools change
        /// it while running. 0 measures only at start and after <see cref="Hardware.Bclk.SetBclk"/>. A measurement takes about 0.4 s
        /// and holds the PCI bus lock only for a few short reads.
        /// </summary>
        public int MemoryBclkRefreshIntervalMs { get; set; } = DefaultMemoryBclkRefreshIntervalMs;

        public const int DefaultMemoryBclkRefreshIntervalMs = 10000;

        /// <summary>
        /// Called with each initialization stage as <see cref="Cpu"/> starts it, e.g. to show progress on a splash
        /// screen. Runs on the constructing thread; exceptions are ignored.
        /// </summary>
        public InitProgressHandler InitProgress { get; set; }

        /// <summary>
        /// Report each initialization stage to <see cref="InitProgress"/>. On by default; when off, the callback is not
        /// called at all.
        /// </summary>
        public bool VerboseProgress { get; set; } = true;

        public CoreOptions()
        {
            IoModule = new ModuleSettings
            {
                Enabled = true
            };
            Timings = new ModuleSettings
            {
                Enabled = true,
                Autorefresh = true,
                AutorefreshInterval = DefaultAutorefreshIntervalMs
            };
            Aod = new ModuleSettings
            {
                Enabled = true
            };
            Wmi = new ModuleSettings
            {
                Enabled = true
            };
            Sensors = new ModuleSettings
            {
                Enabled = true,
                Autorefresh = true,
                AutorefreshInterval = DefaultAutorefreshIntervalMs
            };
        }
    }
}