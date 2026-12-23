using System;
using System.Collections.Generic;
using System.Globalization;

namespace ZenStates.Core.Hardware.Apob
{
    /// <summary>
    /// Locates the APOB through physical memory reads (the InpOut driver), the same way the AMDAPOB PawnIO module
    /// does: the address recorded in the firmware image (the known addresses are not probed). Used when the module is not
    /// loaded, for example on a system with Secure Boot where the unsigned module cannot be loaded.
    /// </summary>
    internal static class ApobInpOutLocator
    {
        public const int SOURCE_FIRMWARE = 1;
        public const int SOURCE_KNOWN_ADDRESS = 2;

        private const uint APOB_SIGNATURE = 0x424F5041; // "APOB"

        private const uint APOB_HDR_VERSION = 0x04;
        private const uint APOB_HDR_TABLE_SIZE = 0x08;
        private const uint APOB_HDR_HEADER_SIZE = 0x0C;
        private const uint APOB_HDR_MIN_SIZE = 0x10;
        private const uint APOB_ENTRY_SIZE = 0x0C;
        private const uint APOB_ENTRY_MIN_SIZE = 0x10;

        // Sanity limit for the table size read from the header
        private const uint APOB_MAX_TABLE_SIZE = 0x100000; // 1 MiB

        private const uint PAGE_SIZE = 0x1000;

        /// <summary>TOP_MEM: below it is DRAM, from there to 4 GiB is MMIO.</summary>
        public const uint MSR_TOP_MEM = 0xC001001A;
        private const ulong TOP_MEM_ADDR_MASK = 0x0000FFFFFF800000;
        // Limit used when TOP_MEM cannot be read. The signed AMDFamily17 module does not allow
        // reading this MSR, so the InpOut path normally runs with this value. TOP_MEM is deliberately not
        // taken from the data fabric (D18F0x104 / D18F7x104): that needs the PCI config space (ECAM) to be mapped
        // as physical memory, which Windows with secure PCI config space access stops with a
        // SECURE_PCI_CONFIG_SPACE_ACCESS_VIOLATION bugcheck (seen on Dragon Range laptops). DRAM below the
        // PCI hole reaches past 2 GiB on any supported system, and the header checks still
        // guard each probe
        private const ulong TOP_MEM_FALLBACK = 0x80000000; // 2 GiB

        // The windows of the module: ROM2 below 4 GiB, ROM3 at its default base
        private static readonly ApobLocator.FlashWindow[] Windows =
        {
            new ApobLocator.FlashWindow("ROM2", ApobLocator.ROM2_DEFAULT_BASE, ApobLocator.ROM2_MAX_SIZE),
            new ApobLocator.FlashWindow("ROM3", ApobLocator.ROM3_DEFAULT_BASE, ApobLocator.ROM3_MAX_SIZE),
        };

        // The known addresses of the module, in the order they are probed
        // Not used
        //private static readonly uint[] KnownAddresses =
        //{
        //    0x0A200000, // AM4 and AM5 desktop firmware
        //    0x09F00000, // Mobile and Phoenix firmware; openSIL Phoenix Mayan CRB
        //    0x04000000, // openSIL Genoa Onyx CRB
        //    0x76B00000, // openSIL Turin Purico CRB
        //    0x75BA0000, // openSIL default (Kconfig.Plat)
        //};

        internal sealed class Result
        {
            public uint Address;
            public uint Version;
            public uint TableSize;
            public uint HeaderSize;
            public int Source;
            public int FirmwareAddresses;
            public ulong EfsAddress;

            public string Describe()
            {
                string from = Source == SOURCE_FIRMWARE ? "firmware image" : "known address list";
                return string.Format(CultureInfo.InvariantCulture, "{0}; firmware addresses: {1}, EFS: 0x{2:X}",
                    from, FirmwareAddresses, EfsAddress);
            }
        }

        /// <summary>The TOP_MEM limit from the raw MSR value; 0 when it is not known.</summary>
        public static ulong TopMemFromMsr(ulong msr)
        {
            return msr & TOP_MEM_ADDR_MASK;
        }

        // ACPI MCFG: 36-byte table header and 8 reserved bytes, then 16-byte allocation entries
        // (base address, PCI segment, start bus, end bus)
        private const int MCFG_ENTRIES_OFFSET = 44;
        private const int MCFG_ENTRY_SIZE = 16;
        private const ulong ECAM_ALIGNMENT_MASK = 0xFFFFF; // 1 MiB

        /// <summary>The ECAM base of PCI segment 0, bus 0 from the ACPI MCFG table; 0 when not found.
        /// Do not read it as physical memory for the APOB lookup: see <see cref="TOP_MEM_FALLBACK"/>.</summary>
        internal static ulong EcamBaseFromMcfg(byte[] mcfg, List<string> trace)
        {
            if (mcfg == null || mcfg.Length < MCFG_ENTRIES_OFFSET + MCFG_ENTRY_SIZE
                || mcfg[0] != (byte)'M' || mcfg[1] != (byte)'C' || mcfg[2] != (byte)'F' || mcfg[3] != (byte)'G')
            {
                Log(trace, "DF: no ACPI MCFG table");
                return 0;
            }

            int length = (int)Math.Min(BitConverter.ToUInt32(mcfg, 4), (uint)mcfg.Length);
            for (int offset = MCFG_ENTRIES_OFFSET; offset + MCFG_ENTRY_SIZE <= length; offset += MCFG_ENTRY_SIZE)
            {
                ulong address = BitConverter.ToUInt64(mcfg, offset);
                ushort segment = BitConverter.ToUInt16(mcfg, offset + 8);
                byte startBus = mcfg[offset + 10];

                // The base address is that of bus 0 even when the range starts at a later bus
                if (segment == 0 && startBus == 0 && address != 0 && (address & ECAM_ALIGNMENT_MASK) == 0)
                {
                    Log(trace, "DF: ECAM base 0x{0:X} (MCFG)", address);
                    return address;
                }
            }

            Log(trace, "DF: MCFG has no range for segment 0, bus 0");
            return 0;
        }

        /// <summary>Locates the table. Null when it is not found.</summary>
        /// <param name="topMem">TOP_MEM (<see cref="TopMemFromMsr"/>); only DRAM below it is probed. 0 uses the fallback.</param>
        public static Result Locate(ApobLocator.PhysicalDwordReader read, ulong topMem, List<string> trace)
        {
            if (topMem == 0)
            {
                topMem = TOP_MEM_FALLBACK;
                Log(trace, "TOP_MEM not readable, using fallback 0x{0:X}", topMem);
            }
            else
            {
                Log(trace, "TOP_MEM 0x{0:X}", topMem);
            }

            List<uint> firmware = ApobLocator.FindApobDestinations(read, Windows, out ulong efs, trace);
            var result = new Result { FirmwareAddresses = firmware.Count, EfsAddress = efs };

            foreach (uint address in firmware)
            {
                Log(trace, "address in the firmware image: 0x{0:X8}", address);
                if (Probe(read, address, topMem, result, trace))
                {
                    result.Source = SOURCE_FIRMWARE;
                    return result;
                }
            }

            Log(trace, "known addresses are not probed");
            //foreach (uint address in KnownAddresses)
            //{
            //    if (Probe(read, address, topMem, result, trace))
            //    {
            //        result.Source = SOURCE_KNOWN_ADDRESS;
            //        return result;
            //    }
            //}

            Log(trace, "not found");
            return null;
        }

        /// <summary>Reads and checks the header, and the header of the first entry, at <paramref name="address"/>.</summary>
        public static bool ReadHeader(ApobLocator.PhysicalDwordReader read, ulong address, out uint version, out uint tableSize,
            out uint headerSize)
        {
            version = tableSize = headerSize = 0;

            if (!Read(read, address, out uint signature) || signature != APOB_SIGNATURE)
                return false;

            if (!Read(read, address + APOB_HDR_VERSION, out version) ||
                !Read(read, address + APOB_HDR_TABLE_SIZE, out tableSize) ||
                !Read(read, address + APOB_HDR_HEADER_SIZE, out headerSize))
                return false;

            // The header and the header of the first entry are within the first page
            if (headerSize < APOB_HDR_MIN_SIZE || headerSize > PAGE_SIZE - APOB_ENTRY_MIN_SIZE || (headerSize & 0x3) != 0)
                return false;

            if (tableSize < headerSize + APOB_ENTRY_MIN_SIZE || tableSize > APOB_MAX_TABLE_SIZE)
                return false;

            // The first entry starts right after the header and has to fit in the table
            if (!Read(read, address + headerSize + APOB_ENTRY_SIZE, out uint entrySize))
                return false;

            return entrySize >= APOB_ENTRY_MIN_SIZE && entrySize <= tableSize - headerSize;
        }

        private static bool Probe(ApobLocator.PhysicalDwordReader read, uint address, ulong topMem, Result result, List<string> trace)
        {
            // Only DRAM is probed
            if ((ulong)address + PAGE_SIZE > topMem)
            {
                Log(trace, "0x{0:X8}: above TOP_MEM", address);
                return false;
            }

            if (!ReadHeader(read, address, out uint version, out uint tableSize, out uint headerSize))
            {
                Log(trace, "0x{0:X8}: no APOB header", address);
                return false;
            }

            // The whole table has to be in DRAM
            if ((ulong)address + tableSize > topMem)
            {
                Log(trace, "0x{0:X8}: table of 0x{1:X} bytes ends above TOP_MEM", address, tableSize);
                return false;
            }

            Log(trace, "found at 0x{0:X8}, version 0x{1:X}, size 0x{2:X}, header size 0x{3:X}", address, version, tableSize, headerSize);
            result.Address = address;
            result.Version = version;
            result.TableSize = tableSize;
            result.HeaderSize = headerSize;
            return true;
        }

        private static bool Read(ApobLocator.PhysicalDwordReader read, ulong address, out uint value)
        {
            value = 0;
            try
            {
                return read(address, out value);
            }
            catch
            {
                return false;
            }
        }

        private static void Log(List<string> trace, string format, params object[] args)
        {
            if (trace != null && trace.Count < 250)
                trace.Add(string.Format(CultureInfo.InvariantCulture, format, args));
        }
    }
}
