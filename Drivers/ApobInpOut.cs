using System;
using ZenStates.Core.Hardware.Apob;

namespace ZenStates.Core.Drivers
{
    /// <summary>
    /// The APOB through physical memory reads with the InpOut driver. The table is located the same way as the
    /// AMDAPOB PawnIO module does it (the address recorded in the firmware image; the known addresses are not probed),
    /// so it works where the module can't be loaded, for example with Secure Boot.
    /// </summary>
    public sealed class ApobInpOut : ApobDriverBase
    {
        private readonly ulong _topMemMsr;

        /// <param name="topMemMsr">
        /// The TOP_MEM MSR (0xC001001A), which limits the probes to DRAM. 0 when it could not be read: TOP_MEM is
        /// then taken from the data fabric, or a fixed limit is used.
        /// </param>
        public ApobInpOut(ulong topMemMsr = 0)
        {
            _topMemMsr = topMemMsr;
        }

        private static IODriver Io => IODriver.Instance;

        public override ApobDriverType Type => ApobDriverType.InpOut;

        public override string Name => "InpOut";

        public override bool IsAvailable => Io != null;

        protected override ApobLocation LocateTable()
        {
            // The driver can still be opening right after start; no physical read is made before it is open
            if (!WaitForDriver())
            {
                Trace.Add("InpOut driver not open, the APOB is not looked for");
                return null;
            }

            // TOP_MEM from the MSR, else from the data fabric (through ECAM), else the locator's fallback
            ulong topMem = ApobInpOutLocator.TopMemFromMsr(_topMemMsr);
            if (topMem == 0)
            {
                Trace.Add("TOP_MEM MSR not readable, trying the data fabric");
                byte[] mcfg = OHWM.FirmwareTable.GetTable(OHWM.FirmwareTable.Provider.ACPI, "MCFG");
                topMem = ApobInpOutLocator.TopMemFromDataFabric(ReadPhysicalDword, mcfg, Trace);
            }

            ApobInpOutLocator.Result result = ApobInpOutLocator.Locate(ReadPhysicalDword, topMem, Trace);
            if (result == null)
                return null;

            return new ApobLocation
            {
                Address = result.Address,
                Version = result.Version,
                TableSize = result.TableSize,
                HeaderSize = result.HeaderSize,
                Description = result.Describe(),
            };
        }

        protected override byte[] ReadTable(ApobLocation location)
        {
            return Io?.ReadMemory(new IntPtr(location.Address), unchecked((int)location.TableSize));
        }

        private const int DriverOpenTimeoutMs = 3000;

        private static bool WaitForDriver()
        {
            IODriver io = Io;
            if (io == null)
                return false;

            for (int waited = 0; !io.IsInpOutDriverOpen(); waited += 50)
            {
                if (waited >= DriverOpenTimeoutMs)
                    return false;

                System.Threading.Thread.Sleep(50);
            }

            return true;
        }

        // Physical address width of the CPU (CPUID 0x80000008 EAX[7:0]); 0 until read, 36 when CPUID does not tell
        private int _physicalAddressBits;
        private bool _loggedBeyondWidth;

        private int PhysicalAddressBits()
        {
            if (_physicalAddressBits == 0)
            {
                int bits = 0;
                try
                {
                    if (OHWM.Opcode.Cpuid(0x80000008, 0, out uint eax, out _, out _, out _))
                        bits = (int)(eax & 0xFF);
                }
                catch
                {
                    bits = 0;
                }

                // Older CPUs (and a failed CPUID) are limited to 36 bits at the lowest; 48 is the most x86-64 has here
                _physicalAddressBits = bits >= 32 && bits <= 52 ? bits : 36;
            }

            return _physicalAddressBits;
        }

        private bool ReadPhysicalDword(ulong address, out uint value)
        {
            value = 0;
            IODriver io = Io;
            if (io == null || (address > uint.MaxValue && !Utils.Is64BitProcess))
                return false;

            // Mapping an address the CPU can't have (the ROM3 flash window above 4 GiB on a CPU with a narrower physical
            // address) makes a page table entry with reserved bits set, which stops Windows with a
            // MEMORY_MANAGEMENT / PAGE_TABLE_RESERVED_BITS_SET bugcheck as soon as it is read.
            int bits = PhysicalAddressBits();
            if (address + 4 > (1UL << bits))
            {
                if (!_loggedBeyondWidth)
                {
                    _loggedBeyondWidth = true;
                    Trace.Add(string.Format("0x{0:X} is beyond the CPU's {1}-bit physical address range, not read", address, bits));
                }

                return false;
            }

            return io.GetPhysLong(new UIntPtr(address), out value);
        }
    }
}
