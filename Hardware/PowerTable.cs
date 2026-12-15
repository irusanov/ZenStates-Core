using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using ZenStates.Core.Common;
using ZenStates.Core.Hardware;
using ZenStates.Core.Hardware.Mock;
using ZenStates.Core.PawnIo;

namespace ZenStates.Core
{
    public class PowerTable : INotifyPropertyChanged
    {
        private readonly Cpu.CodeName _codeName = Cpu.CodeName.Unsupported;
        private readonly RyzenSmu smu;
        private PTDef tableDef;
        public long DramBaseAddress { get; private set; }
        public int TableSize { get; private set; }
        private const int NUM_ELEMENTS_TO_COMPARE = 20;
        private const int MAX_REFRESH_RETRIES = 5;
        // Only the first attempt waits the full default bus lock timeout; retries use a short
        // timeout plus a small backoff so a busy bus can't stall one refresh for 25 s.
        private const int RETRY_LOCK_TIMEOUT_MS = 500;
        private const int RETRY_BACKOFF_MS = 20;
        private const int STALE_AFTER_UNCHANGED = 3;

        private readonly object _refreshLock = new object();
        private float _smuVddgCcd;
        private float _smuVddgIod;

        private int _unchangedRefreshes;
        private float[] _resumeReference;

        private enum RefreshResult
        {
            Failed,     // nothing usable was read, or the SMU did not transfer and the table did not change
            Unchanged,  // the transfer was done but the table is identical to the last one
            Fresh,      // the table differs from the last one
        }

        private static PowerTable _instance;
        public static PowerTable Instance => _instance;

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged(PropertyChangedEventArgs eventArgs)
        {
            PropertyChanged?.Invoke(this, eventArgs);
        }

        private bool SetProperty<T>(ref T storage, T value, PropertyChangedEventArgs args)
        {
            // Do not update if value is equal to the cached one
            if (Equals(storage, value))
                return false;

            // Cache the new value and notify the change
            storage = value;
            OnPropertyChanged(args);

            return true;
        }

        // Power table definition
        private struct PTDef
        {
            public uint tableVersion;
            public int tableSize; // in bytes
            public int offsetFclk;
            public int offsetUclk;
            public int offsetMclk;
            public int offsetVddcrSoc;
            public int offsetCldoVddp;
            public int offsetCldoVddgIod;
            public int offsetCldoVddgCcd;
            public int offsetCoresPower;
            public int offsetVddMisc;
            // SVI3 telemetry block (Zen4/Zen5): consecutive rails of VID, measured voltage,
            // current, second current and VRM temperature. -1 when not mapped.
            public int offsetSvi3Block;
            public int svi3RailStride; // 0x14 (5 floats), 0x10 on tables without the VRM temperature
            public Svi3Rails svi3Rails;
        }

        // Rail order inside the SVI3 telemetry block.
        private enum Svi3Rails
        {
            None,
            VddSocMisc,        // desktop / mobile HX
            VddVdd1SocMisc,    // Threadripper: two core rails
            VddSoc,            // APU
        }

        private const int SVI3_RAIL = 0x14;
        private const int SVI3_RAIL_NO_TEMP = 0x10;

        // @TODO: Rework to use struct or Dictionaries, this is not flexible at all
        private class PowerTableDef : List<PTDef>
        {
            public void Add
            (
                uint tableVersion,
                int tableSize,
                int offsetFclk,
                int offsetUclk,
                int offsetMclk,
                int offsetVddcrSoc,
                int offsetCldoVddp,
                int offsetCldoVddgIod,
                int offsetCldoVddgCcd,
                int offsetCoresPower,
                int offsetVddMisc
            )
            {
                Add(new PTDef
                {
                    tableVersion = tableVersion,
                    tableSize = tableSize,
                    offsetFclk = offsetFclk,
                    offsetUclk = offsetUclk,
                    offsetMclk = offsetMclk,
                    offsetVddcrSoc = offsetVddcrSoc,
                    offsetCldoVddp = offsetCldoVddp,
                    offsetCldoVddgIod = offsetCldoVddgIod,
                    offsetCldoVddgCcd = offsetCldoVddgCcd,
                    offsetCoresPower = offsetCoresPower,
                    offsetVddMisc = offsetVddMisc,
                    offsetSvi3Block = -1,
                });
            }

            public void Add
            (
                uint tableVersion,
                int tableSize,
                int offsetFclk,
                int offsetUclk,
                int offsetMclk,
                int offsetVddcrSoc,
                int offsetCldoVddp,
                int offsetCldoVddgIod,
                int offsetCldoVddgCcd,
                int offsetCoresPower,
                int offsetVddMisc,
                int offsetSvi3Block,
                int svi3RailStride,
                Svi3Rails svi3Rails
            )
            {
                Add(new PTDef
                {
                    tableVersion = tableVersion,
                    tableSize = tableSize,
                    offsetFclk = offsetFclk,
                    offsetUclk = offsetUclk,
                    offsetMclk = offsetMclk,
                    offsetVddcrSoc = offsetVddcrSoc,
                    offsetCldoVddp = offsetCldoVddp,
                    offsetCldoVddgIod = offsetCldoVddgIod,
                    offsetCldoVddgCcd = offsetCldoVddgCcd,
                    offsetCoresPower = offsetCoresPower,
                    offsetVddMisc = offsetVddMisc,
                    offsetSvi3Block = offsetSvi3Block,
                    svi3RailStride = svi3RailStride,
                    svi3Rails = svi3Rails,
                });
            }
        }


        /// <summary>
        /// List of power table definitions for the different table versions found.
        /// If the specific detected version isn't found in the list, a generic one
        /// (usually the newest known) is selected.
        /// 
        /// Generic tables are defined with a faux version.
        /// APU faux versions start from 0x10
        /// CPU faux versions:
        /// Zen : 0x100
        /// Zen+: 0x101
        /// Zen2: 0x200
        /// Zen3: 0x300
        /// </summary>
        // Zen4/Zen5 VDDCR_SOC and MISC point at the measured rail voltage from the SVI3 telemetry block,
        // not at the VID. Each rail is VID, measured V, current, second current, VRM temp (stride 0x14);
        // Hawk Point (0x4C0008) omits the temperature (stride 0x10).
        // version, size, FCLK, UCLK, MCLK, VDDCR_SOC, CLDO_VDDP, CLDO_VDDG_IOD, CLDO_VDDG_CCD, Cores Power Offset, MISC
        private static readonly PowerTableDef PowerTables = new PowerTableDef
        {
            // Pre-Ryzen
            { 0x2, 720, 0x204, -1, -1, 0x8C, -1, -1, -1, -1, -1 },
            { 0x4, 720, 0x204, -1, -1, 0x8C, -1, -1, -1, -1, -1 },
            { 0xC8, 720, 0x210, -1, -1, 0x98, -1, -1, -1, -1, -1 },
            
            // Zen and Zen+ APU
            { 0x1E0001, 0x570, 0x460, 0x464, 0x468, 0x10C, 0xF8, -1, -1, -1, -1 },
            { 0x1E0002, 0x580, 0x474, 0x478, 0x47C, 0x10C, 0xF8, -1, -1, -1, -1 },
            { 0x1E0003, 0x608, 0x298, 0x29C, 0x2A0, 0x104, 0xF0, -1, -1, -1, -1 },
            { 0x1E0004, 0x608, 0x298, 0x29C, 0x2A0, 0x104, 0xF0, -1, -1, -1, -1 },
            { 0x1E0005, 0x608, 0x298, 0x29C, 0x2A0, 0x104, 0xF0, -1, -1, -1, -1 },
            { 0x1E000A, 0x608, 0x298, 0x29C, 0x2A0, 0x104, 0xF0, -1, -1, -1, -1 },
            { 0x1E0101, 0x608, 0x298, 0x29C, 0x2A0, 0x104, 0xF0, -1, -1, -1, -1 },
            // Generic (latest known)
            { 0x000010, 0x608, 0x298, 0x29C, 0x2A0, 0x104, 0xF0, -1, -1, -1, -1 },

            // FireFlight
            { 0x260001, 0x608, 0x28, 0x2C, 0x30, 0x10, -1, -1, -1, -1, -1 },

            // Zen2 APU (Renoir)
            { 0x370000, 0x884, 0x4B4, 0x4B8, 0x4BC, 0x190, 0x72C, -1, -1, -1, -1 },
            { 0x370001, 0x88C, 0x5A4, 0x5A8, 0x5AC, 0x190, 0x81C, -1, -1, -1, -1 },
            { 0x370002, 0x8AC, 0x5AC, 0x5B0, 0x5B4, 0x198, 0x824, -1, -1, -1, -1 },
            { 0x370003, 0x8C8, 0x5CC, 0x5D0, 0x5D4, 0x198, 0x844, -1, -1, -1, -1 },
            { 0x370004, 0x8C8, 0x5CC, 0x5D0, 0x5D4, 0x198, 0x844, -1, -1, -1, -1 },
            { 0x370005, 0x8C8, 0x5E8, 0x5EC, 0x5F0, 0x198, 0x86C, -1, -1, -1, -1 }, // size from RyzenAdj
            // Generic Zen2 APU (latest known)
            { 0x000011, 0x8C0, 0x5E8, 0x5EC, 0x5F0, 0x198, 0x86C, -1, -1, -1, -1 },

            // Zen2 APU (Van Gogh)
            // From RyzenAdj (lib/api.c, LGPL-3.0): size 0x7AC, mem_clk 0x3C4, soc_volt 0x1A0, not confirmed
            { 0x3F0000, 0x7AC, 0x3BC, 0x3C0, 0x3C4, 0x1A0, -1, -1, -1, -1, -1 },

            // Zen3 APU (Cezanne)
            { 0x400001, 0x910, 0x624, 0x628, 0x62C, 0x19C, 0x89C, -1, -1, -1, -1 },
            { 0x400002, 0x928, 0x63C, 0x640, 0x644, 0x19C, 0x8B4, -1, -1, -1, -1 },
            { 0x400003, 0x94C, 0x660, 0x664, 0x668, 0x19C, 0x8D0, -1, -1, -1, -1 },
            { 0x400004, 0x944, 0x664, 0x668, 0x66C, 0x19C, 0x8D4, -1, -1, -1, -1 },
            { 0x400005, 0x944, 0x664, 0x668, 0x66C, 0x19C, 0x8D4, -1, -1, -1, -1 },
            // Rembrandt
            { 0x450004, 0xAA4, 0x664, 0x668, 0x66C, 0x19C, 0x8D4, -1, -1, -1, -1 },
            { 0x450005, 0xAB0, 0x6B0, 0x6B4, 0x6B8, 0x1C8, 0x8D4, -1, -1, -1, -1 },
            // Generic Zen3 APU
            { 0x000012, 0x948, 0x664, 0x668, 0x66C, 0x19C, 0x8D4, -1, -1, -1, -1 },

            // KrackanPoint
            // CANDIDATE offsets, not confirmed yet. Derived from a single 0x650005 dump
            // (Ryzen AI 7 350, DDR5-5600, AGESA StrixKrackanPI-FP8 1.1.0.0c):
            //   0x4C8 = 1413.26  -> FCLK, sits between the 1400 and 1500 DPM steps at 0x22C
            //   0x4CC = 1069.50  -> UCLK, inside the 500..1400 DPM range at 0x244
            //   0x4D0 = 2139.00  -> MCLK, exactly 2 x UCLK, i.e. the 1:2 UCLK:MCLK lock
            //   0x074 = 1.046026 -> VDDCR_SOC, same offset Phoenix (0x4C000x) uses
            // These are time averaged values, which is why they are not equal to a DPM step.
            // CLDO_VDDP / VDD_MISC have no plausible candidate in the dump, left unmapped.
            { 0x650004, 0xB74, 0x4C8, 0x4CC, 0x4D0, 0x74, -1, -1, -1, -1, -1 },
            { 0x650005, 0xB78, 0x4C8, 0x4CC, 0x4D0, 0x74, -1, -1, -1, -1, -1 },
            { 0x650006, 0xB80, 0x4C8, 0x4CC, 0x4D0, 0x74, -1, -1, -1, -1, -1 },
            // size is not confirmed
            { 0x650007, 0xB80, 0x4C8, 0x4CC, 0x4D0, 0x74, -1, -1, -1, -1, -1 },
            // 0x650008 is in SMU 101.72.0 (AGESA ComboAm5PI 1.3.0.1d). Placeholder: size and offsets copied
            // from 0x650007, unverified. TODO: real offsets.
            { 0x650008, 0xB80, 0x4C8, 0x4CC, 0x4D0, 0x74, -1, -1, -1, -1, -1 },
            { 0x000650, 0xB80, 0x4C8, 0x4CC, 0x4D0, 0x74, -1, -1, -1, -1, -1 },

            // StrixPoint
            // offsets updated from https://github.com/FlyGoat/RyzenAdj/blob/master/lib/api.c
            { 0x5D0008, 0xD54, 0x4E0, 0x4E4, 0x4EC, -1, -1, -1, -1, -1, -1 },
            { 0x5D0009, 0xD58, 0x4E0, 0x4E4, 0x4EC, -1, -1, -1, -1, -1, -1 },
            { 0x5D000A, 0xD60, 0x4E0, 0x4E4, 0x4EC, -1, -1, -1, -1, -1, -1 },
            { 0x5D000B, 0xD60, 0x4E0, 0x4E4, 0x4EC, -1, -1, -1, -1, -1, -1 },
            { 0x0005D0, 0xD60, 0x4E0, 0x4E4, 0x4EC, -1, -1, -1, -1, -1, -1 },

            // StrixHalo
            { 0x640107, 0xDC0, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x640108, 0xDC4, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x640109, 0xDD4, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x64010A, 0xDD4, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x64010C, 0xDDC, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x640207, 0x100C, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x640208, 0x1010, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x640209, 0x1020, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x64020A, 0x1020, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x64020C, 0x1028, -1, -1, -1, -1, -1, -1, -1, -1, -1 },
            { 0x000640, 0x1028, -1, -1, -1, -1, -1, -1, -1, -1, -1 },

            // Zen CPU
            { 0x000100, 0x7E4, 0x84, 0x84, 0x84, 0x68, 0x44, -1, -1, -1, -1 },

            // Zen+ CPU
            { 0x000101, 0x7E4, 0x84, 0x84, 0x84, 0x60, 0x3C, -1, -1, -1, -1 },

            // Zen2 CPU combined versions
            // version from 0x240000 to 0x240900 ?
            { 0x000200, 0x7E4, 0xB0, 0xB8, 0xBC, 0xA4, 0x1E4, 0x1E8, -1, -1, -1 }, // generic
            // version from 0x240001 to 0x240901 ?
            // version from 0x240002 to 0x240902 ?
            // version from 0x240004 to 0x240904 ?
            { 0x240802, 0x7E0, 0xBC, 0xC4, 0xC8, 0xB0, 0x1F0, 0x1F4, -1, -1, -1 },
            { 0x240902, 0x514, 0xBC, 0xC4, 0xC8, 0xB0, 0x1F0, 0x1F4, -1, -1, -1 },
            { 0x000202, 0x7E4, 0xBC, 0xC4, 0xC8, 0xB0, 0x1F0, 0x1F4, -1, -1, -1 }, // generic
            // version from 0x240003 to 0x240903 ?
            { 0x240003, 0x18AC, 0xB0, 0xB8, 0xBC, 0xA4, 0x1E4, 0x1E8, -1, -1, -1 },
            { 0x240503, 0xD7C, 0xC0, 0xC8, 0xCC, 0xB4, 0x1F4, 0x1F8, -1, 0x24C, -1 },
            { 0x240603, 0xAB0, 0xC0, 0xC8, 0xCC, 0xB4, 0x1F4, 0x1F8, -1, 0x24C, -1 },
            { 0x240703, 0x7E4, 0xC0, 0xC8, 0xCC, 0xB4, 0x1F4, 0x1F8, -1, 0x24C, -1 },
            { 0x240803, 0x7E4, 0xC0, 0xC8, 0xCC, 0xB4, 0x1F4, 0x1F8, -1, 0x24C, -1 },
            { 0x240903, 0x518, 0xC0, 0xC8, 0xCC, 0xB4, 0x1F4, 0x1F8, -1, 0x24C, -1 },
            // Generic Zen2 CPU (latest known)
            { 0x000203, 0x7E4, 0xC0, 0xC8, 0xCC, 0xB4, 0x1F4, 0x1F8, -1, 0x24C, -1 },

            // Zen3 CPU
            { 0x2D0008, 0x1AB0, 0xBC, 0xC4, 0xC8, 0xB0, 0x220, 0x224, -1, -1, -1 },
            { 0x2D0803, 0x894, 0xBC, 0xC4, 0xC8, 0xB0, 0x220, 0x224, -1, -1, -1 },
            { 0x2D0903, 0x7E4, 0xBC, 0xC4, 0xC8, 0xB0, 0x220, 0x224, -1, -1, -1 },
            { 0x380005, 0x1BB0, 0xC0, 0xC8, 0xCC, 0xB4, 0x224, 0x228, 0x22C, -1, -1 },
            { 0x380505, 0xF30, 0xC0, 0xC8, 0xCC, 0xB4, 0x224, 0x228, 0x22C, -1, -1 },
            { 0x380605, 0xC10, 0xC0, 0xC8, 0xCC, 0xB4, 0x224, 0x228, 0x22C, -1, -1 },
            { 0x380705, 0x8F0, 0xC0, 0xC8, 0xCC, 0xB4, 0x224, 0x228, 0x22C, -1, -1 },
            { 0x380804, 0x8A4, 0xC0, 0xC8, 0xCC, 0xB4, 0x224, 0x228, 0x22C, 0x24C, -1 },
            { 0x380805, 0x8F0, 0xC0, 0xC8, 0xCC, 0xB4, 0x224, 0x228, 0x22C, 0x2B0, -1 },
            { 0x380904, 0x5A4, 0xC0, 0xC8, 0xCC, 0xB4, 0x224, 0x228, 0x22C, 0x2A4, -1 },
            { 0x380905, 0x5D0, 0xC0, 0xC8, 0xCC, 0xB4, 0x224, 0x228, 0x22C, 0x2B0, -1 },
            // Generic Zen 3 CPU
            { 0x000300, 0x948, 0xC0, 0xC8, 0xCC, 0xB4, 0x224, 0x228, 0x22C, -1, -1 },

            // Zen4 (unverified): size should be correct, offsets are not verified yet
            { 0x540100, 0x618, 0xCC,  0xDC,  0xEC,  0x84, 0x3C4, -1, -1, -1, 0x98, 0x6C, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540101, 0x61C, 0xCC,  0xDC,  0xEC,  0x84, 0x3C4, -1, -1, -1, 0x98, 0x6C, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540102, 0x66C, 0x100, 0x110, 0x120, 0xB8, 0x3F8, -1, -1, -1, 0xCC, 0xA0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540103, 0x68C, 0x100, 0x110, 0x120, 0xB8, 0x3F8, -1, -1, -1, 0xCC, 0xA0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540104, 0x6A8, 0x118, 0x128, 0x138, 0xD0, 0x430, -1, -1, -1, 0xE4, 0xB8, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540105, 0x6B4, 0x118, 0x128, 0x138, 0xD0, 0x430, -1, -1, -1, 0xE4, 0xB8, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540108, 0x6BC, 0x118, 0x128, 0x138, 0xD0, 0x430, -1, -1, -1, 0xE4, 0xB8, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540000, 0x828, 0xCC,  0xDC,  0xEC,  0x84, 0x3C4, -1, -1, -1, 0x98, 0x6C, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540001, 0x82C, 0xCC,  0xDC,  0xEC,  0x84, 0x3C4, -1, -1, -1, 0x98, 0x6C, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540002, 0x87C, 0x100, 0x110, 0x120, 0xB8, 0x3F8, -1, -1, -1, 0xCC, 0xA0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540003, 0x89C, 0x100, 0x110, 0x120, 0xB8, 0x3F8, -1, -1, -1, 0xCC, 0xA0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540004, 0x8BC, 0x118, 0x128, 0x138, 0xD0, 0x430, -1, -1, -1, 0xE4, 0xB8, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540005, 0x8C8, 0x118, 0x128, 0x138, 0xD0, 0x430, -1, -1, -1, 0xE4, 0xB8, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x540208, 0x8D0, 0x11C, 0x12C, 0x13C, 0xD4, 0x434, -1, -1, -1, 0xE8, 0xBC, SVI3_RAIL, Svi3Rails.VddSocMisc },
            
            // Storm Peak, cpuid 00A10F81
            { 0x5C0002, 0x1E3C, 0x194, 0x1A8, 0x1BC, 0x120, -1, -1, -1, -1, 0x134, 0xF4, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x5C0003, 0x1E48, 0x194, 0x1A8, 0x1BC, 0x120, -1, -1, -1, -1, 0x134, 0xF4, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x5C0102, 0x1A14, 0x194, 0x1A8, 0x1BC, 0x120, -1, -1, -1, -1, 0x134, 0xF4, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x5C0103, 0x1A20, 0x194, 0x1A8, 0x1BC, 0x120, -1, -1, -1, -1, 0x134, 0xF4, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x5C0202, 0x15EC, 0x194, 0x1A8, 0x1BC, 0x120, -1, -1, -1, -1, 0x134, 0xF4, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x5C0203, 0x15F8, 0x19C, 0x1B0, 0x1C4, 0x128, -1, -1, -1, -1, 0x13C, 0xFC, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc }, // x03 layout (+8), verified on a 7985WX report
            { 0x5C0302, 0xD9C, 0x194, 0x1A8, 0x1BC, 0x120, -1, -1, -1, -1, 0x134, 0xF4, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x5C0303, 0xDA8, 0x19C, 0x1B0, 0x1C4, 0x128, -1, -1, -1, -1, 0x13C, 0xFC, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x5C0402, 0x974, 0x19C, 0x1B0, 0x1C4, 0x128, -1, -1, -1, -1, 0x13C, 0xFC, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x5C0403, 0x980, 0x19C, 0x1B0, 0x1C4, 0x128, -1, -1, -1, -1, 0x13C, 0xFC, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },

            // version, size, FCLK, UCLK, MCLK,     VDDCR_SOC, CLDO_VDDP, CLDO_VDDG_IOD, CLDO_VDDG_CCD, Cores Power Offset, MISC
            // Phoenix SMU 4.76.15.205
            // Unverified (no reports): the clocks sit 0x10 above 0x4C0008, so the SVI3 block is assumed to
            // move by the same 0x10 (VDD at 0x1B4) with 4-float rails like 0x4C0008. 0x1C8 is then the
            // measured SOC voltage, or the SOC VID if these tables turn out to use 5-float rails.
            // 0x4C0001 is in SMU 76.103.0 (AGESA ComboAm5PI 1.3.0.1d) next to 0x4C0009. Placeholder: size and
            // offsets copied from 0x4C0003, unverified. TODO: real offsets.
            { 0x4C0001, 0xB18, 0x174, 0x184, 0x194, 0x1C8, 0x768, -1, -1, -1, -1, 0x1B4, SVI3_RAIL_NO_TEMP, Svi3Rails.VddSoc },
            { 0x4C0003, 0xB18, 0x174, 0x184, 0x194, 0x1C8, 0x768, -1, -1, -1, -1, 0x1B4, SVI3_RAIL_NO_TEMP, Svi3Rails.VddSoc },
            { 0x4C0004, 0xB1C, 0x174, 0x184, 0x194, 0x1C8, 0x768, -1, -1, -1, -1, 0x1B4, SVI3_RAIL_NO_TEMP, Svi3Rails.VddSoc },
            { 0x4C0005, 0xAF8, 0x174, 0x184, 0x194, 0x1C8, 0x768, -1, -1, -1, -1, 0x1B4, SVI3_RAIL_NO_TEMP, Svi3Rails.VddSoc },
            { 0x4C0006, 0xAFC, 0x174, 0x184, 0x194, 0x1C8, 0x768, -1, -1, -1, -1, 0x1B4, SVI3_RAIL_NO_TEMP, Svi3Rails.VddSoc },
            { 0x4C0007, 0xB00, 0x174, 0x184, 0x194, 0x1C8, 0x768, -1, -1, -1, -1, 0x1B4, SVI3_RAIL_NO_TEMP, Svi3Rails.VddSoc },
            // Phoenix Desktop SMU 76.80.0
            { 0x4C0008, 0xAF0, 0x164, 0x174, 0x184, 0x1B8, 0x768, -1, -1, -1, -1, 0x1A4, SVI3_RAIL_NO_TEMP, Svi3Rails.VddSoc }, // 4-float rails (no VRM temp): SOC at 0x1B4
            { 0x4C0009, 0xB00, 0x164, 0x174, 0x184, 0x1BC, 0x774, -1, -1, -1, -1, 0x1A4, SVI3_RAIL, Svi3Rails.VddSoc },

            // Generic Zen4 Threadripper
            { 0x0005C0, 0xD9C, 0x19C, 0x1B0, 0x1C4, 0x128, -1, -1, -1, -1, 0x13C, 0xFC, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            // Generic Zen4 Desktop
            { 0x000400, 0x948, 0x118, 0x128, 0x138, 0xD0, 0x430, -1, -1, -1, 0xE4, 0xB8, SVI3_RAIL, Svi3Rails.VddSocMisc },
            // Generic Zen4 Phoenix
            { 0x0004C0, 0xAFC, 0x164, 0x174, 0x184, 0x1BC, 0x774, -1, -1, -1, -1, 0x1A4, SVI3_RAIL, Svi3Rails.VddSoc },
            
            // Zen5
            // GraniteRidge
            // version, size,  FCLK,  UCLK,  MCLK, VDDCR_SOC, CLDO_VDDP, CLDO_VDDG_IOD, CLDO_VDDG_CCD, Cores Power Offset, MISC
            { 0x621102, 0x724, 0x11C, 0x12C, 0x13C, 0xD8, 0x434, 0x40C, 0x414, -1, 0xEC, 0xC0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x621202, 0x994, 0x11C, 0x12C, 0x13C, 0xD8, 0x434, 0x40C, 0x414, -1, 0xEC, 0xC0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            // 0x621101 / 0x621201 are the versions SMU 98.84.0 (AGESA ComboAm5PI 1.3.0.1d) carries next to
            // 0x620105 / 0x620205, with the 0x994 size literal. Unverified (no reports yet): size and offsets
            // are copied from 0x621102 / 0x621202.  The middle byte is most likely the CCD count.
            { 0x621101, 0x724, 0x11C, 0x12C, 0x13C, 0xD8, 0x434, 0x40C, 0x414, -1, 0xEC, 0xC0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x621201, 0x994, 0x11C, 0x12C, 0x13C, 0xD8, 0x434, 0x40C, 0x414, -1, 0xEC, 0xC0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x620205, 0x994, 0x11C, 0x12C, 0x13C, 0xD8, 0x434, 0x40C, 0x414, -1, 0xEC, 0xC0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            { 0x620105, 0x724, 0x11C, 0x12C, 0x13C, 0xD8, 0x434, 0x40C, 0x414, -1, 0xEC, 0xC0, SVI3_RAIL, Svi3Rails.VddSocMisc },
            // Generic Zen5
            { 0x000620, 0x994, 0x11C, 0x12C, 0x13C, 0xD8, 0x434, -1, -1, -1, 0xEC, 0xC0, SVI3_RAIL, Svi3Rails.VddSocMisc },

            // ShimadaPeak
            { 0x730204, 0xB1C, 0x20C, 0x21C, 0x22C, 0x1A4, 0x5CC, 0x714, 0x71C, -1, 0x1B8, 0x178, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x730404, 0x1004, 0x20C, 0x21C, 0x22C, 0x1A4, 0x5CC, 0x714, 0x71C, -1, 0x1B8, 0x178, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x730604, 0x14EC, 0x20C, 0x21C, 0x22C, 0x1A4, 0x5CC, 0x714, 0x71C, -1, 0x1B8, 0x178, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x730804, 0x19D4, 0x20C, 0x21C, 0x22C, 0x1A4, 0x5CC, 0x714, 0x71C, -1, 0x1B8, 0x178, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x730A04, 0x1EBC, 0x20C, 0x21C, 0x22C, 0x1A4, 0x5CC, 0x714, 0x71C, -1, 0x1B8, 0x178, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x730C04, 0x23A4, 0x20C, 0x21C, 0x22C, 0x1A4, 0x5CC, 0x714, 0x71C, -1, 0x1B8, 0x178, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x730E04, 0x288C, 0x20C, 0x21C, 0x22C, 0x1A4, 0x5CC, 0x714, 0x71C, -1, 0x1B8, 0x178, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            { 0x731004, 0x2D74, 0x20C, 0x21C, 0x22C, 0x1A4, 0x5CC, 0x714, 0x71C, -1, 0x1B8, 0x178, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
            // Generic ShimadaPeak
            { 0x000730, 0xAFC, 0x20C, 0x21C, 0x22C, 0x1A4, 0x5CC, -1, -1, -1, 0x1B8, 0x178, SVI3_RAIL, Svi3Rails.VddVdd1SocMisc },
        };

        private static PTDef GetDefByVersion(uint version)
        {
            return PowerTables.Find(x => x.tableVersion == version);
        }

        // Temporary restore method for default tables, but modify to match code name instead of smu type
        private PTDef? GetDefaultTableDef(uint tableVersion)
        {
            if (_codeName == Cpu.CodeName.Unsupported)
                return null;

            uint version = 0;

            switch (_codeName)
            {
                case Cpu.CodeName.SummitRidge:
                case Cpu.CodeName.Naples:
                case Cpu.CodeName.Whitehaven:
                    version = 0x100;
                    break;

                case Cpu.CodeName.PinnacleRidge:
                case Cpu.CodeName.Colfax:
                    version = 0x101;
                    break;

                case Cpu.CodeName.Matisse:
                case Cpu.CodeName.CastlePeak:
                case Cpu.CodeName.Rome:
                    uint temp = tableVersion & 0x7;
                    if (temp == 0)
                        version = 0x200;
                    else if (temp == 1 || temp == 2 || temp == 4)
                        version = 0x202;
                    else
                        version = 0x203;
                    break;

                case Cpu.CodeName.Vermeer:
                case Cpu.CodeName.Chagall:
                case Cpu.CodeName.Milan:
                    version = 0x300;
                    break;

                case Cpu.CodeName.Raphael:
                case Cpu.CodeName.Genoa:
                case Cpu.CodeName.StormPeak:
                case Cpu.CodeName.DragonRange:
                case Cpu.CodeName.GraniteRidge:
                case Cpu.CodeName.Bergamo:
                case Cpu.CodeName.Turin:
                case Cpu.CodeName.TurinD:
                case Cpu.CodeName.ShimadaPeak:
                    if ((tableVersion >> 16) == 0x5c)
                        version = 0x5c0;
                    else if ((tableVersion >> 16) == 0x62)
                        version = 0x620;
                    else if ((tableVersion >> 16) == 0x73)
                        version = 0x730;
                    else
                        version = 0x400;
                    break;

                case Cpu.CodeName.RavenRidge:
                case Cpu.CodeName.FireFlight:
                case Cpu.CodeName.Dali:
                case Cpu.CodeName.Picasso:
                    version = 0x10;
                    break;

                case Cpu.CodeName.Renoir:
                case Cpu.CodeName.Lucienne:
                case Cpu.CodeName.Cezanne:
                case Cpu.CodeName.Mero:
                case Cpu.CodeName.VanGogh:
                case Cpu.CodeName.Rembrandt:
                case Cpu.CodeName.Phoenix:
                case Cpu.CodeName.Phoenix2:
                case Cpu.CodeName.HawkPoint:
                case Cpu.CodeName.Mendocino:
                case Cpu.CodeName.StrixPoint:
                case Cpu.CodeName.KrackanPoint:
                case Cpu.CodeName.KrackanPoint2:
                case Cpu.CodeName.StrixHalo:
                    if ((tableVersion >> 16) == 0x37)
                        version = 0x11;
                    else if ((tableVersion >> 16) == 0x4c)
                        version = 0x4c0;
                    else if ((tableVersion >> 16) == 0x5d)
                        version = 0x5d0;
                    else if ((tableVersion >> 16) == 0x65)
                        version = 0x650;
                    else if ((tableVersion >> 16) == 0x64)
                        version = 0x640;
                    else
                        version = 0x12;
                    break;
            }

            return GetDefByVersion(version);
        }

        private PTDef? GetPowerTableDef(uint tableVersion)
        {
            PTDef temp = GetDefByVersion(tableVersion);
            if (temp.tableSize != 0)
                return temp;
            return GetDefaultTableDef(tableVersion);
        }

        public PowerTable(RyzenSmu smuInstance, Cpu.CodeName? codeName)
        {
            this._codeName = codeName ?? Cpu.CodeName.Unsupported;
            this.smu = smuInstance ?? throw new ArgumentNullException(nameof(smuInstance));
            _instance = this;

            // Startup resolution may have been deferred by a PCI bus lock timeout; give it
            // another chance before the table layout is chosen from the version.
            if (smu.IsPmTableResolvePending)
                smu.TryResolvePmTable();

            InitFromSmu();

            this.Refresh();
        }

        /// <summary>
        /// Clears <see cref="Instance"/> if it still points here, so nothing reaches the SMU through it once
        /// <see cref="Cpu"/> has disposed it. Callers of <see cref="Instance"/> already null-check it.
        /// </summary>
        internal void Close()
        {
            if (ReferenceEquals(_instance, this))
                _instance = null;
        }

        private void InitFromSmu()
        {
            PTDef def = GetPowerTableDef(smu.PmTableVersion) ?? new PTDef();
            if (def.tableSize <= 0)
                throw new CoreException(CoreStatus.PowerTableInvalidSize, "Invalid table size.");

            tableDef = def;
            TableSize = def.tableSize;
            // TODO: Move definitions to RyzenSMU.
            // Temporary update the table size in RyzenSMU as it only has very few defined table sizes
            if (TableSize > smu.PmTableSize)
            {
                smu.PmTableSize = (uint)TableSize;
            }

            DramBaseAddress = smu.DramBaseAddress;
        }

        // Retries a PM table resolution that RyzenSmu deferred because of a lock timeout.
        private bool TryLateResolve()
        {
            if (!smu.IsPmTableResolvePending)
                return false;

            try
            {
                if (!smu.TryResolvePmTable(RETRY_LOCK_TIMEOUT_MS))
                    return false;

                InitFromSmu();
                return DramBaseAddress != 0;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PowerTable: late PM table resolution failed: {ex.Message}");
                return false;
            }
        }

        private PowerTable()
        {
        }

        public static PowerTable CreateFromDebugReport(string debugReportText)
        {
            if (debugReportText == null)
                throw new ArgumentNullException(nameof(debugReportText));

            string text = debugReportText.Replace("\r\n", "\n").Replace("\r", "\n");
            var pt = new PowerTable();

            string[] lines = text.Split('\n');
            int start = DebugReportParser.FindSectionContentStart(lines, "SMU: Power Table Detected Values");
            if (start < 0)
                return pt;

            int end = DebugReportParser.FindNextHeadingLine(lines, start);
            var lineRegex = new Regex(@"^(?<name>[A-Za-z0-9_]+):\s*(?<value>.*)$");

            for (int i = start; i < end; i++)
            {
                string line = lines[i].TrimEnd();
                if (line.Trim().Length == 0)
                    continue;

                Match m = lineRegex.Match(line);
                if (!m.Success)
                    continue;

                string name = m.Groups["name"].Value;
                string rawValue = m.Groups["value"].Value.Trim();

                // Comma-decimal aware: the values are printed in the capturing machine's culture.
                if (!DebugReportParser.TryParseReportFloat(rawValue, out float value))
                    continue; // e.g. "Instance:" (a type name, not a number) - intentionally skipped

                switch (name)
                {
                    case "ConfiguredClockSpeed": pt.ConfiguredClockSpeed = value; break;
                    case "MemRatio": pt.MemRatio = value; break;
                    case "FCLK": pt.FCLK = value; break;
                    case "MCLK": pt.MCLK = value; break;
                    case "UCLK": pt.UCLK = value; break;
                    case "VDDCR_SOC": pt.VDDCR_SOC = value; break;
                    case "CLDO_VDDP": pt.CLDO_VDDP = value; break;
                    case "CLDO_VDDG_IOD": pt.CLDO_VDDG_IOD = value; break;
                    case "CLDO_VDDG_CCD": pt.CLDO_VDDG_CCD = value; break;
                    case "VDD_MISC": pt.VDD_MISC = value; break;
                    case "VDDCR_VDD_VID": pt.VDDCR_VDD_VID = value; break;
                    case "VDDCR_VDD_VOLTAGE": pt.VDDCR_VDD_VOLTAGE = value; break;
                    case "VDDCR_VDD_CURRENT": pt.VDDCR_VDD_CURRENT = value; break;
                    case "VDDCR_VDD_VRM_TEMP": pt.VDDCR_VDD_VRM_TEMP = value; break;
                    case "VDDCR_VDD1_VID": pt.VDDCR_VDD1_VID = value; break;
                    case "VDDCR_VDD1_VOLTAGE": pt.VDDCR_VDD1_VOLTAGE = value; break;
                    case "VDDCR_VDD1_CURRENT": pt.VDDCR_VDD1_CURRENT = value; break;
                    case "VDDCR_VDD1_VRM_TEMP": pt.VDDCR_VDD1_VRM_TEMP = value; break;
                    case "VDDCR_SOC_VID": pt.VDDCR_SOC_VID = value; break;
                    case "VDDCR_SOC_VOLTAGE": pt.VDDCR_SOC_VOLTAGE = value; break;
                    case "VDDCR_SOC_CURRENT": pt.VDDCR_SOC_CURRENT = value; break;
                    case "VDDCR_SOC_VRM_TEMP": pt.VDDCR_SOC_VRM_TEMP = value; break;
                    case "VDD_MISC_VID": pt.VDD_MISC_VID = value; break;
                    case "VDD_MISC_VOLTAGE": pt.VDD_MISC_VOLTAGE = value; break;
                    case "VDD_MISC_CURRENT": pt.VDD_MISC_CURRENT = value; break;
                    case "VDD_MISC_VRM_TEMP": pt.VDD_MISC_VRM_TEMP = value; break;
                }
            }

            pt.IsStale = false;
            return pt;
        }

        // True when the table has no VDDG values, so they have to be asked from the SMU
        internal bool NeedsSmuVddg => tableDef.offsetCldoVddgIod < 0 && tableDef.offsetCldoVddgCcd < 0;

        // VDDG voltages read from the SMU, used for the values the table does not have
        internal void SetSmuVddg(float vddgCcd, float vddgIod)
        {
            lock (_refreshLock)
            {
                _smuVddgCcd = vddgCcd;
                _smuVddgIod = vddgIod;

                if (tableDef.offsetCldoVddgCcd < 0)
                    CLDO_VDDG_CCD = vddgCcd;
                if (tableDef.offsetCldoVddgIod < 0)
                    CLDO_VDDG_IOD = vddgIod;
            }
        }

        private float GetDiscreteValue(float[] pt, int byteIndex)
        {
            if (byteIndex > -1 && byteIndex < TableSize)
                return pt[byteIndex / 4];
            return 0;
        }

        // MCLK, FCLK and UCLK of a table, corrected for the memory side reference clock
        private void ParseClocks(float[] pt)
        {
            float bclkCorrection = 1.0f;
            // MCLK, FCLK and UCLK are reported for a 100 MHz reference; the memory side one also covers
            // asynchronous eCLK mode, where the cores have their own
            Bclk clock = Bclk.Instance;
            double? bclk = clock != null ? clock.GetMemoryBclk() : null;

            if (bclk != null)
                bclkCorrection = (float)bclk / 100.0f;

            // Compensate for lack of BCLK detection, based on configuredClockSpeed
            /*if (ConfiguredClockSpeed > 0 && MemRatio > 0)
                bclkCorrection = ConfiguredClockSpeed / (MemRatio * 200);*/

            MCLK = GetDiscreteValue(pt, tableDef.offsetMclk) * bclkCorrection;
            FCLK = GetDiscreteValue(pt, tableDef.offsetFclk) * bclkCorrection;
            UCLK = GetDiscreteValue(pt, tableDef.offsetUclk) * bclkCorrection;
        }

        /// <summary>
        /// Corrects MCLK, FCLK and UCLK of the last table read for the current memory side reference clock
        /// (<see cref="Bclk.GetMemoryBclk"/>), without reading the table again. Called by <see cref="Bclk"/> when its
        /// measured value changes, as the first measurement now ends after the first table read during start.
        /// </summary>
        public void ReapplyBclk()
        {
            lock (_refreshLock)
            {
                float[] table = Table;
                if (table != null)
                    ParseClocks(table);
            }
        }

        private void ParseTable(float[] pt)
        {
            if (pt == null)
                return;

            ParseClocks(pt);
            VDDCR_SOC = GetDiscreteValue(pt, tableDef.offsetVddcrSoc);
            CLDO_VDDP = GetDiscreteValue(pt, tableDef.offsetCldoVddp);
            CLDO_VDDG_IOD = tableDef.offsetCldoVddgIod > -1 ? GetDiscreteValue(pt, tableDef.offsetCldoVddgIod) : _smuVddgIod;
            CLDO_VDDG_CCD = tableDef.offsetCldoVddgCcd > -1 ? GetDiscreteValue(pt, tableDef.offsetCldoVddgCcd) : _smuVddgCcd;
            VDD_MISC = GetDiscreteValue(pt, tableDef.offsetVddMisc);

            ParseSvi3Telemetry(pt);

            // Test
            /*if (tableDef.offsetCoresPower > 0)
            {
                Console.WriteLine();
                for (int i = 0; i < 16; i++)
                {
                    bytes = BitConverter.GetBytes(GetDiscreteValue(pt, tableDef.offsetCoresPower + i * 4));
                    float power = BitConverter.ToSingle(bytes, 0);
                    string status = power > 0 ? "Enabled" : "Disabled";
                    Console.WriteLine($"Core{i}: {power} -> {status}");
                }
            }*/
        }

        // Byte offset of a rail inside the SVI3 block for the current table, or -1 if the table
        // has no such rail.
        private int GetSvi3RailOffset(Svi3Rail rail)
        {
            if (tableDef.offsetSvi3Block < 0 || tableDef.svi3Rails == Svi3Rails.None)
                return -1;

            int index;
            switch (tableDef.svi3Rails)
            {
                case Svi3Rails.VddSocMisc:
                    index = rail == Svi3Rail.Vdd ? 0 : rail == Svi3Rail.Soc ? 1 : rail == Svi3Rail.Misc ? 2 : -1;
                    break;
                case Svi3Rails.VddVdd1SocMisc:
                    index = rail == Svi3Rail.Vdd ? 0 : rail == Svi3Rail.Vdd1 ? 1 : rail == Svi3Rail.Soc ? 2 : 3;
                    break;
                case Svi3Rails.VddSoc:
                    index = rail == Svi3Rail.Vdd ? 0 : rail == Svi3Rail.Soc ? 1 : -1;
                    break;
                default:
                    index = -1;
                    break;
            }

            return index < 0 ? -1 : tableDef.offsetSvi3Block + index * tableDef.svi3RailStride;
        }

        // field: 0x0 VID, 0x4 measured voltage, 0x8 current, 0x10 VRM temperature.
        private float GetSvi3Value(float[] pt, Svi3Rail rail, int field)
        {
            int railOffset = GetSvi3RailOffset(rail);
            if (railOffset < 0 || field >= tableDef.svi3RailStride)
                return 0;

            return GetDiscreteValue(pt, railOffset + field);
        }

        private static int GetSvi3ReadingOffset(Svi3Reading reading)
        {
            switch (reading)
            {
                case Svi3Reading.Vid: return 0x0;
                case Svi3Reading.Voltage: return 0x4;
                case Svi3Reading.Current: return 0x8;
                default: return 0x10;
            }
        }

        /// <summary>
        /// Whether the table carries <paramref name="reading"/> for <paramref name="rail"/>. A live
        /// table knows from its layout; one read back from a debug report has no layout, so there a
        /// reading counts when it is non-zero.
        /// </summary>
        public bool HasSvi3Reading(Svi3Rail rail, Svi3Reading reading)
        {
            if (smu == null)
                return GetSvi3Reading(rail, reading) != 0;

            return GetSvi3RailOffset(rail) >= 0 && GetSvi3ReadingOffset(reading) < tableDef.svi3RailStride;
        }

        /// <summary>The last value of an SVI3 reading; 0 when the table doesn't carry it.</summary>
        public float GetSvi3Reading(Svi3Rail rail, Svi3Reading reading)
        {
            switch (rail)
            {
                case Svi3Rail.Vdd:
                    return reading == Svi3Reading.Vid ? VDDCR_VDD_VID
                        : reading == Svi3Reading.Voltage ? VDDCR_VDD_VOLTAGE
                        : reading == Svi3Reading.Current ? VDDCR_VDD_CURRENT
                        : VDDCR_VDD_VRM_TEMP;
                case Svi3Rail.Vdd1:
                    return reading == Svi3Reading.Vid ? VDDCR_VDD1_VID
                        : reading == Svi3Reading.Voltage ? VDDCR_VDD1_VOLTAGE
                        : reading == Svi3Reading.Current ? VDDCR_VDD1_CURRENT
                        : VDDCR_VDD1_VRM_TEMP;
                case Svi3Rail.Soc:
                    return reading == Svi3Reading.Vid ? VDDCR_SOC_VID
                        : reading == Svi3Reading.Voltage ? VDDCR_SOC_VOLTAGE
                        : reading == Svi3Reading.Current ? VDDCR_SOC_CURRENT
                        : VDDCR_SOC_VRM_TEMP;
                case Svi3Rail.Misc:
                    return reading == Svi3Reading.Vid ? VDD_MISC_VID
                        : reading == Svi3Reading.Voltage ? VDD_MISC_VOLTAGE
                        : reading == Svi3Reading.Current ? VDD_MISC_CURRENT
                        : VDD_MISC_VRM_TEMP;
                default:
                    return 0;
            }
        }

        private void ParseSvi3Telemetry(float[] pt)
        {
            VDDCR_VDD_VID = GetSvi3Value(pt, Svi3Rail.Vdd, 0x0);
            VDDCR_VDD_VOLTAGE = GetSvi3Value(pt, Svi3Rail.Vdd, 0x4);
            VDDCR_VDD_CURRENT = GetSvi3Value(pt, Svi3Rail.Vdd, 0x8);
            VDDCR_VDD_VRM_TEMP = GetSvi3Value(pt, Svi3Rail.Vdd, 0x10);
            VDDCR_VDD1_VID = GetSvi3Value(pt, Svi3Rail.Vdd1, 0x0);
            VDDCR_VDD1_VOLTAGE = GetSvi3Value(pt, Svi3Rail.Vdd1, 0x4);
            VDDCR_VDD1_CURRENT = GetSvi3Value(pt, Svi3Rail.Vdd1, 0x8);
            VDDCR_VDD1_VRM_TEMP = GetSvi3Value(pt, Svi3Rail.Vdd1, 0x10);
            VDDCR_SOC_VID = GetSvi3Value(pt, Svi3Rail.Soc, 0x0);
            VDDCR_SOC_VOLTAGE = GetSvi3Value(pt, Svi3Rail.Soc, 0x4);
            VDDCR_SOC_CURRENT = GetSvi3Value(pt, Svi3Rail.Soc, 0x8);
            VDDCR_SOC_VRM_TEMP = GetSvi3Value(pt, Svi3Rail.Soc, 0x10);
            VDD_MISC_VID = GetSvi3Value(pt, Svi3Rail.Misc, 0x0);
            VDD_MISC_VOLTAGE = GetSvi3Value(pt, Svi3Rail.Misc, 0x4);
            VDD_MISC_CURRENT = GetSvi3Value(pt, Svi3Rail.Misc, 0x8);
            VDD_MISC_VRM_TEMP = GetSvi3Value(pt, Svi3Rail.Misc, 0x10);
        }

        public bool IsStale { get; private set; } = true;

        /// <summary>UTC time of the last refresh that read a new table; <see cref="DateTime.MinValue"/> when none did.</summary>
        public DateTime LastFreshUtc { get; private set; } = DateTime.MinValue;

        /// <summary>
        /// The SMU did not confirm the last transfer request. A refresh can still succeed in that case when the table in
        /// DRAM changed anyway (another tool requested a transfer).
        /// </summary>
        public bool LastTransferFailed { get; private set; }

        public void InvalidateAfterResume()
        {
            lock (_refreshLock)
            {
                _resumeReference = Table;
                _unchangedRefreshes = 0;
                IsStale = true;
            }
        }

        public SMU.Status Refresh()
        {
            lock (_refreshLock)
            {
                SMU.Status status = RefreshNoLock();
                if (status != SMU.Status.OK)
                    IsStale = true;

                return status;
            }
        }

        private SMU.Status RefreshNoLock()
        {
            if (DramBaseAddress == 0 && !TryLateResolve())
                return SMU.Status.FAILED;

            for (int attempt = 0; attempt < MAX_REFRESH_RETRIES; attempt++)
            {
                int lockTimeoutMs = 5000;

                if (attempt > 0)
                {
                    System.Threading.Thread.Sleep(RETRY_BACKOFF_MS * attempt);
                    lockTimeoutMs = RETRY_LOCK_TIMEOUT_MS;
                }

                try
                {
                    switch (TryRefreshOnce(lockTimeoutMs))
                    {
                        case RefreshResult.Fresh:
                            _unchangedRefreshes = 0;
                            LastFreshUtc = DateTime.UtcNow;
                            IsStale = false;
                            return SMU.Status.OK;

                        case RefreshResult.Unchanged:
                            // The SMU took the request; the values are the latest it has
                            if (_unchangedRefreshes < int.MaxValue)
                                _unchangedRefreshes++;
                            IsStale = _unchangedRefreshes >= STALE_AFTER_UNCHANGED;
                            return SMU.Status.OK;
                    }
                }
                catch (Exception ex) when (CoreException.IsTimeoutException(ex))
                {
                    // Another process holds the bus; retrying right away won't help.
                    // The next periodic refresh will try again.
                    Debug.WriteLine($"Refresh skipped: {ex.Message}");
                    return SMU.Status.TIMEOUT_MUTEX_LOCK;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Refresh attempt failed: {ex.Message}");
                }
            }

            return SMU.Status.FAILED;
        }

        private RefreshResult TryRefreshOnce(int lockTimeoutMs)
        {
            uint tableBytes = smu.PmTableSize;
            float[] current = Table;

            // PmTableSize has a public setter, so the cached buffer can be the wrong size by the
            // time we get here. Reallocate whenever it no longer matches.
            int wantedLength = (int)((tableBytes + 3) / 4);

            if (current == null || current.Length != wantedLength)
                current = new float[wantedLength];

            long[] rawTempTable = smu.ReadPmTable(NUM_ELEMENTS_TO_COMPARE / 2);
            float[] tempTable = new float[NUM_ELEMENTS_TO_COMPARE];

            RyzenSmu.CopyClamped(rawTempTable, tempTable, NUM_ELEMENTS_TO_COMPARE * 4);

            int fullLongs = ((int)tableBytes + 7) / 8;
            long[] fullTable;
            bool transferFailed = false;

            if (Utils.AllZero(current) ||
                Utils.AllZero(tempTable) ||
                Utils.ArrayMembersEqual(current, tempTable, tempTable.Length) ||
                tempTable[0] < 0 || tempTable[1] < 0 || tempTable[2] < 0 || tempTable[3] < 0)
            {
                transferFailed = !smu.UpdatePmTable(lockTimeoutMs);
                LastTransferFailed = transferFailed;
                fullTable = smu.ReadPmTable(fullLongs);
            }
            else
            {
                // The start of the table already differs from the last copy: the SMU transferred a newer table for
                // another tool, so it is read as is
                fullTable = smu.ReadPmTable(fullLongs);
            }

            float[] next = new float[wantedLength];

            if (RyzenSmu.CopyClamped(fullTable, next, tableBytes) == 0)
                return RefreshResult.Failed;

            if (Utils.AllZero(next))
                return RefreshResult.Failed;

            // After a resume the DRAM copy can still hold the table from before the sleep
            bool sameAsBeforeSleep = _resumeReference != null && TablesEqual(next, _resumeReference);
            if (_resumeReference != null && !sameAsBeforeSleep)
                _resumeReference = null;

            if (!sameAsBeforeSleep && !TablesEqual(next, Table))
            {
                Table = next;
                ParseTable(next);
                return RefreshResult.Fresh;
            }

            // Same table as before: only a transfer the SMU confirmed makes it the current one
            return transferFailed || sameAsBeforeSleep ? RefreshResult.Failed : RefreshResult.Unchanged;
        }

        // Exact comparison, NaN equal to NaN (float.Equals)
        private static bool TablesEqual(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;

            for (int i = 0; i < a.Length; i++)
            {
                if (!a[i].Equals(b[i]))
                    return false;
            }

            return true;
        }

        // Static one-time properties
        public float ConfiguredClockSpeed { get; set; } = 0;
        public float MemRatio { get; set; } = 0;

        // Dynamic properties
        public float[] Table { get; private set; }

        float fclk;
        public float FCLK
        {
            get => fclk;
            set => SetProperty(ref fclk, value, InternalEventArgsCache.FCLK);
        }

        float mclk;
        public float MCLK
        {
            get => mclk;
            set => SetProperty(ref mclk, value, InternalEventArgsCache.MCLK);
        }

        float uclk;
        public float UCLK
        {
            get => uclk;
            set => SetProperty(ref uclk, value, InternalEventArgsCache.UCLK);
        }

        float vddcr_soc;
        public float VDDCR_SOC
        {
            get => vddcr_soc;
            set => SetProperty(ref vddcr_soc, value, InternalEventArgsCache.VDDCR_SOC);
        }

        float cldo_vddp;
        public float CLDO_VDDP
        {
            get => cldo_vddp;
            set => SetProperty(ref cldo_vddp, value, InternalEventArgsCache.CLDO_VDDP);
        }

        float cldo_vddg_iod;
        public float CLDO_VDDG_IOD
        {
            get => cldo_vddg_iod;
            set => SetProperty(ref cldo_vddg_iod, value, InternalEventArgsCache.CLDO_VDDG_IOD);
        }

        float cldo_vddg_ccd;

        public float CLDO_VDDG_CCD
        {
            get => cldo_vddg_ccd;
            set => SetProperty(ref cldo_vddg_ccd, value, InternalEventArgsCache.CLDO_VDDG_CCD);
        }

        float vdd_misc;

        public float VDD_MISC
        {
            get => vdd_misc;
            set => SetProperty(ref vdd_misc, value, InternalEventArgsCache.VDD_MISC);
        }

        // SVI3 telemetry (Zen4/Zen5), 0 where the table has no mapping.
        // VDDCR_SOC / VDD_MISC above keep their own offsets; on mapped tables they equal *_VOLTAGE.

        float svi3_vddcr_vdd_vid;
        /// <summary>Core rail (VDD0 on Threadripper): VID requested by the SMU (V).</summary>
        public float VDDCR_VDD_VID
        {
            get => svi3_vddcr_vdd_vid;
            set => SetProperty(ref svi3_vddcr_vdd_vid, value, InternalEventArgsCache.VDDCR_VDD_VID);
        }

        float svi3_vddcr_vdd_voltage;
        /// <summary>Core rail (VDD0 on Threadripper): Voltage measured by the VRM, "SVI3 TFN" (V).</summary>
        public float VDDCR_VDD_VOLTAGE
        {
            get => svi3_vddcr_vdd_voltage;
            set => SetProperty(ref svi3_vddcr_vdd_voltage, value, InternalEventArgsCache.VDDCR_VDD_VOLTAGE);
        }

        float svi3_vddcr_vdd_current;
        /// <summary>Core rail (VDD0 on Threadripper): Current measured by the VRM, "SVI3 TFN" (A).</summary>
        public float VDDCR_VDD_CURRENT
        {
            get => svi3_vddcr_vdd_current;
            set => SetProperty(ref svi3_vddcr_vdd_current, value, InternalEventArgsCache.VDDCR_VDD_CURRENT);
        }

        float svi3_vddcr_vdd_vrm_temp;
        /// <summary>Core rail (VDD0 on Threadripper): VRM temperature (°C).</summary>
        public float VDDCR_VDD_VRM_TEMP
        {
            get => svi3_vddcr_vdd_vrm_temp;
            set => SetProperty(ref svi3_vddcr_vdd_vrm_temp, value, InternalEventArgsCache.VDDCR_VDD_VRM_TEMP);
        }

        float svi3_vddcr_vdd1_vid;
        /// <summary>Second core rail (Threadripper only): VID requested by the SMU (V).</summary>
        public float VDDCR_VDD1_VID
        {
            get => svi3_vddcr_vdd1_vid;
            set => SetProperty(ref svi3_vddcr_vdd1_vid, value, InternalEventArgsCache.VDDCR_VDD1_VID);
        }

        float svi3_vddcr_vdd1_voltage;
        /// <summary>Second core rail (Threadripper only): Voltage measured by the VRM, "SVI3 TFN" (V).</summary>
        public float VDDCR_VDD1_VOLTAGE
        {
            get => svi3_vddcr_vdd1_voltage;
            set => SetProperty(ref svi3_vddcr_vdd1_voltage, value, InternalEventArgsCache.VDDCR_VDD1_VOLTAGE);
        }

        float svi3_vddcr_vdd1_current;
        /// <summary>Second core rail (Threadripper only): Current measured by the VRM, "SVI3 TFN" (A).</summary>
        public float VDDCR_VDD1_CURRENT
        {
            get => svi3_vddcr_vdd1_current;
            set => SetProperty(ref svi3_vddcr_vdd1_current, value, InternalEventArgsCache.VDDCR_VDD1_CURRENT);
        }

        float svi3_vddcr_vdd1_vrm_temp;
        /// <summary>Second core rail (Threadripper only): VRM temperature (°C).</summary>
        public float VDDCR_VDD1_VRM_TEMP
        {
            get => svi3_vddcr_vdd1_vrm_temp;
            set => SetProperty(ref svi3_vddcr_vdd1_vrm_temp, value, InternalEventArgsCache.VDDCR_VDD1_VRM_TEMP);
        }

        float svi3_vddcr_soc_vid;
        /// <summary>SoC rail: VID requested by the SMU (V).</summary>
        public float VDDCR_SOC_VID
        {
            get => svi3_vddcr_soc_vid;
            set => SetProperty(ref svi3_vddcr_soc_vid, value, InternalEventArgsCache.VDDCR_SOC_VID);
        }

        float svi3_vddcr_soc_voltage;
        /// <summary>SoC rail: Voltage measured by the VRM, "SVI3 TFN" (V).</summary>
        public float VDDCR_SOC_VOLTAGE
        {
            get => svi3_vddcr_soc_voltage;
            set => SetProperty(ref svi3_vddcr_soc_voltage, value, InternalEventArgsCache.VDDCR_SOC_VOLTAGE);
        }

        float svi3_vddcr_soc_current;
        /// <summary>SoC rail: Current measured by the VRM, "SVI3 TFN" (A).</summary>
        public float VDDCR_SOC_CURRENT
        {
            get => svi3_vddcr_soc_current;
            set => SetProperty(ref svi3_vddcr_soc_current, value, InternalEventArgsCache.VDDCR_SOC_CURRENT);
        }

        float svi3_vddcr_soc_vrm_temp;
        /// <summary>SoC rail: VRM temperature (°C).</summary>
        public float VDDCR_SOC_VRM_TEMP
        {
            get => svi3_vddcr_soc_vrm_temp;
            set => SetProperty(ref svi3_vddcr_soc_vrm_temp, value, InternalEventArgsCache.VDDCR_SOC_VRM_TEMP);
        }

        float svi3_vdd_misc_vid;
        /// <summary>MISC rail: VID requested by the SMU (V).</summary>
        public float VDD_MISC_VID
        {
            get => svi3_vdd_misc_vid;
            set => SetProperty(ref svi3_vdd_misc_vid, value, InternalEventArgsCache.VDD_MISC_VID);
        }

        float svi3_vdd_misc_voltage;
        /// <summary>MISC rail: Voltage measured by the VRM, "SVI3 TFN" (V).</summary>
        public float VDD_MISC_VOLTAGE
        {
            get => svi3_vdd_misc_voltage;
            set => SetProperty(ref svi3_vdd_misc_voltage, value, InternalEventArgsCache.VDD_MISC_VOLTAGE);
        }

        float svi3_vdd_misc_current;
        /// <summary>MISC rail: Current measured by the VRM, "SVI3 TFN" (A).</summary>
        public float VDD_MISC_CURRENT
        {
            get => svi3_vdd_misc_current;
            set => SetProperty(ref svi3_vdd_misc_current, value, InternalEventArgsCache.VDD_MISC_CURRENT);
        }

        float svi3_vdd_misc_vrm_temp;
        /// <summary>MISC rail: VRM temperature (°C).</summary>
        public float VDD_MISC_VRM_TEMP
        {
            get => svi3_vdd_misc_vrm_temp;
            set => SetProperty(ref svi3_vdd_misc_vrm_temp, value, InternalEventArgsCache.VDD_MISC_VRM_TEMP);
        }

        /// <summary>Label column width of the detected values, which CreateFromDebugReport reads back.</summary>
        private const int ValueLabelWidth = 25;

        public string GetReport()
        {
            ReportBuilder report = new ReportBuilder();
            report.AppendHeading("SMU: Power Table");

            // Null for an instance built by CreateFromDebugReport: it has the decoded values but
            // neither the raw table nor an SMU to ask about it.
            if (Table == null)
            {
                report.AppendLine("<raw power table not available>");
            }
            else
            {
                try
                {
                    for (int i = 0; i < Table.Length; i++)
                    {
                        byte[] temp = BitConverter.GetBytes(Table[i]);
                        report.AppendLine($"Offset {i * 0x4:X3}: {BitConverter.ToSingle(temp, 0):F8}");
                    }
                }
                catch (Exception ex)
                {
                    report.AppendFailure(ex);
                }
            }

            report.AppendLine();
            report.AppendHeading("SMU: Power Table Detected Values");

            // Only the live path has an SMU behind it; the values below come from this instance
            // either way, so a report-built table still prints everything it knows.
            if (smu != null)
            {
                report.AppendHexValue("TableVersion", smu.PmTableVersion, 1, ValueLabelWidth);
                report.AppendHexValue("TableSize", smu.PmTableSize, 1, ValueLabelWidth);
            }

            report.AppendValue("ConfiguredClockSpeed", ConfiguredClockSpeed, ValueLabelWidth);
            report.AppendValue("MemRatio", MemRatio, ValueLabelWidth);
            report.AppendValue("FCLK", FCLK, ValueLabelWidth);
            report.AppendValue("MCLK", MCLK, ValueLabelWidth);
            report.AppendValue("UCLK", UCLK, ValueLabelWidth);
            report.AppendValue("VDDCR_SOC", VDDCR_SOC, ValueLabelWidth);
            report.AppendValue("CLDO_VDDP", CLDO_VDDP, ValueLabelWidth);
            report.AppendValue("CLDO_VDDG_IOD", CLDO_VDDG_IOD, ValueLabelWidth);
            report.AppendValue("CLDO_VDDG_CCD", CLDO_VDDG_CCD, ValueLabelWidth);
            report.AppendValue("VDD_MISC", VDD_MISC, ValueLabelWidth);
            report.AppendValue("VDDCR_VDD_VID", VDDCR_VDD_VID, ValueLabelWidth);
            report.AppendValue("VDDCR_VDD_VOLTAGE", VDDCR_VDD_VOLTAGE, ValueLabelWidth);
            report.AppendValue("VDDCR_VDD_CURRENT", VDDCR_VDD_CURRENT, ValueLabelWidth);
            report.AppendValue("VDDCR_VDD_VRM_TEMP", VDDCR_VDD_VRM_TEMP, ValueLabelWidth);
            report.AppendValue("VDDCR_VDD1_VID", VDDCR_VDD1_VID, ValueLabelWidth);
            report.AppendValue("VDDCR_VDD1_VOLTAGE", VDDCR_VDD1_VOLTAGE, ValueLabelWidth);
            report.AppendValue("VDDCR_VDD1_CURRENT", VDDCR_VDD1_CURRENT, ValueLabelWidth);
            report.AppendValue("VDDCR_VDD1_VRM_TEMP", VDDCR_VDD1_VRM_TEMP, ValueLabelWidth);
            report.AppendValue("VDDCR_SOC_VID", VDDCR_SOC_VID, ValueLabelWidth);
            report.AppendValue("VDDCR_SOC_VOLTAGE", VDDCR_SOC_VOLTAGE, ValueLabelWidth);
            report.AppendValue("VDDCR_SOC_CURRENT", VDDCR_SOC_CURRENT, ValueLabelWidth);
            report.AppendValue("VDDCR_SOC_VRM_TEMP", VDDCR_SOC_VRM_TEMP, ValueLabelWidth);
            report.AppendValue("VDD_MISC_VID", VDD_MISC_VID, ValueLabelWidth);
            report.AppendValue("VDD_MISC_VOLTAGE", VDD_MISC_VOLTAGE, ValueLabelWidth);
            report.AppendValue("VDD_MISC_CURRENT", VDD_MISC_CURRENT, ValueLabelWidth);
            report.AppendValue("VDD_MISC_VRM_TEMP", VDD_MISC_VRM_TEMP, ValueLabelWidth);

            return report.ToString();
        }
    }

    internal static class InternalEventArgsCache
    {
        internal static PropertyChangedEventArgs FCLK = new PropertyChangedEventArgs("FCLK");
        internal static PropertyChangedEventArgs MCLK = new PropertyChangedEventArgs("MCLK");
        internal static PropertyChangedEventArgs UCLK = new PropertyChangedEventArgs("UCLK");

        internal static PropertyChangedEventArgs VDDCR_SOC = new PropertyChangedEventArgs("VDDCR_SOC");
        internal static PropertyChangedEventArgs CLDO_VDDP = new PropertyChangedEventArgs("CLDO_VDDP");
        internal static PropertyChangedEventArgs CLDO_VDDG_IOD = new PropertyChangedEventArgs("CLDO_VDDG_IOD");
        internal static PropertyChangedEventArgs CLDO_VDDG_CCD = new PropertyChangedEventArgs("CLDO_VDDG_CCD");
        internal static PropertyChangedEventArgs VDD_MISC = new PropertyChangedEventArgs("VDD_MISC");

        internal static PropertyChangedEventArgs VDDCR_VDD_VID = new PropertyChangedEventArgs("VDDCR_VDD_VID");
        internal static PropertyChangedEventArgs VDDCR_VDD_VOLTAGE = new PropertyChangedEventArgs("VDDCR_VDD_VOLTAGE");
        internal static PropertyChangedEventArgs VDDCR_VDD_CURRENT = new PropertyChangedEventArgs("VDDCR_VDD_CURRENT");
        internal static PropertyChangedEventArgs VDDCR_VDD_VRM_TEMP = new PropertyChangedEventArgs("VDDCR_VDD_VRM_TEMP");
        internal static PropertyChangedEventArgs VDDCR_VDD1_VID = new PropertyChangedEventArgs("VDDCR_VDD1_VID");
        internal static PropertyChangedEventArgs VDDCR_VDD1_VOLTAGE = new PropertyChangedEventArgs("VDDCR_VDD1_VOLTAGE");
        internal static PropertyChangedEventArgs VDDCR_VDD1_CURRENT = new PropertyChangedEventArgs("VDDCR_VDD1_CURRENT");
        internal static PropertyChangedEventArgs VDDCR_VDD1_VRM_TEMP = new PropertyChangedEventArgs("VDDCR_VDD1_VRM_TEMP");
        internal static PropertyChangedEventArgs VDDCR_SOC_VID = new PropertyChangedEventArgs("VDDCR_SOC_VID");
        internal static PropertyChangedEventArgs VDDCR_SOC_VOLTAGE = new PropertyChangedEventArgs("VDDCR_SOC_VOLTAGE");
        internal static PropertyChangedEventArgs VDDCR_SOC_CURRENT = new PropertyChangedEventArgs("VDDCR_SOC_CURRENT");
        internal static PropertyChangedEventArgs VDDCR_SOC_VRM_TEMP = new PropertyChangedEventArgs("VDDCR_SOC_VRM_TEMP");
        internal static PropertyChangedEventArgs VDD_MISC_VID = new PropertyChangedEventArgs("VDD_MISC_VID");
        internal static PropertyChangedEventArgs VDD_MISC_VOLTAGE = new PropertyChangedEventArgs("VDD_MISC_VOLTAGE");
        internal static PropertyChangedEventArgs VDD_MISC_CURRENT = new PropertyChangedEventArgs("VDD_MISC_CURRENT");
        internal static PropertyChangedEventArgs VDD_MISC_VRM_TEMP = new PropertyChangedEventArgs("VDD_MISC_VRM_TEMP");
    }
}
