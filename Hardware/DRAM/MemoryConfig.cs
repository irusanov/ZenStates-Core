using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using ZenStates.Core.Drivers;
using ZenStates.Core.Hardware.DRAM.DDR4.Spd;
using ZenStates.Core.Hardware.DRAM.DDR4.Thermal;
using ZenStates.Core.Hardware.DRAM.DDR5.Hub;
using ZenStates.Core.Hardware.DRAM.DDR5.Pmic;
using ZenStates.Core.Hardware.DRAM.DDR5.Spd;
using ZenStates.Core.Hardware.DRAM.DDR5.Thermal;
using ZenStates.Core.Hardware.Smu.Commands;
using ZenStates.Core.OHWM;

namespace ZenStates.Core.Hardware.DRAM
{
    public class MemoryConfig : IDisposable
    {
        private readonly SmbusDriverBase smbusDriver = SmbusProvider.Instance;

        private const int DRAM_TYPE_BIT_MASK = 0x3;

        private const uint DRAM_TYPE_REG_ADDR = 0x50100;

        private const int MAX_CHANNELS = 12;

        private readonly uint ChannelsPerDimm;

        private readonly Cpu cpu;

        public struct Channel
        {
            public bool Enabled;

            public uint Offset;
        }

        public struct TimingDef
        {
            public string Name;

            public int HiBit;

            public int LoBit;
        }

        public enum CapacityUnit
        {
            B = 0,
            KB = 1,
            MB = 2,
            GB = 3,
            TB = 4,
        }

        public MemType Type { get; protected set; } = MemType.UNKNOWN;

        public Capacity TotalCapacity { get; protected set; }

        public List<KeyValuePair<uint, BaseDramTimings>> Timings { get; protected set; }

        public List<Channel> Channels { get; protected set; }

        public List<MemoryModule> Modules { get; protected set; }

        // Dictionary membership is copy-on-write. Public accessors copy the dictionary, while
        // SPD and telemetry objects remain shared so live updates are visible to consumers.
        private volatile Dictionary<byte, Ddr5SpdInfo> spdInfo;

        // Serializes writers of spdInfo (RefreshSpdInfo) so concurrent merges don't lose updates.
        private readonly object spdInfoLock = new object();

        public Dictionary<byte, Ddr5SpdInfo> SpdInfo
        {
            get { return CopySnapshot(spdInfo); }
            protected set { spdInfo = CopySnapshot(value); }
        }

        // Same copy-on-write rule as spdInfo, guarded by the same lock.
        private volatile Dictionary<byte, Ddr4SpdInfo> ddr4Spd;

        /// <summary>
        /// DDR4 SPD of each module, keyed by the SPD address in module order. Null when the memory is not DDR4.
        /// The entries read at startup are partial (<see cref="Ddr4SpdInfo.IsPartial"/>); <see cref="RefreshSpdInfo"/>
        /// reads the whole SPD.
        /// </summary>
        public Dictionary<byte, Ddr4SpdInfo> Ddr4Spd
        {
            get { return CopySnapshot(ddr4Spd); }
            protected set { ddr4Spd = CopySnapshot(value); }
        }

        private bool IsSpdSupported
        {
            get { return Type == MemType.DDR5 || Type == MemType.LPDDR5; }
        }

        /// <summary>
        /// DDR4 module thermal sensors: one entry per module SPD found, keyed by the SPD address and in the order
        /// of the modules. The value is null for a module without a sensor. Null when the memory is not DDR4.
        /// The entries are read at startup and updated in place by <see cref="RefreshTelemetry"/>.
        /// </summary>
        private volatile Dictionary<byte, Ddr4ThermalData> ddr4ThermalSensors;

        public Dictionary<byte, Ddr4ThermalData> Ddr4ThermalSensors
        {
            get { return CopySnapshot(ddr4ThermalSensors); }
            protected set { ddr4ThermalSensors = CopySnapshot(value); }
        }

        private static Dictionary<byte, T> CopySnapshot<T>(Dictionary<byte, T> source)
        {
            return source == null ? null : new Dictionary<byte, T>(source, source.Comparer);
        }

        /// <summary>Whether any module reports live data (DDR5 SPD hub and PMIC, or a DDR4 thermal sensor).</summary>
        public bool HasDimmTelemetry
        {
            get
            {
                Dictionary<byte, Ddr5SpdInfo> spd = spdInfo;
                if (IsSpdSupported && spd != null)
                {
                    foreach (Ddr5SpdInfo info in spd.Values)
                    {
                        if (HasDdr5Telemetry(info))
                            return true;
                    }
                }

                Dictionary<byte, Ddr4ThermalData> ddr4td = ddr4ThermalSensors;

                if (ddr4td != null && Type == MemType.DDR4)
                {
                    foreach (Ddr4ThermalData td in ddr4td.Values)
                    {
                        if (td != null && td.IsValid)
                            return true;
                    }
                }

                return false;
            }
        }

        private long LastTelemetryRefreshTick;
        private readonly object telemetryThrottleLock = new object();

        private static bool HasDdr5Telemetry(Ddr5SpdInfo info)
        {
            return info != null && info.IsValid && !info.FromApob &&
                ((info.Pmic != null && info.Pmic.IsValid) ||
                 (info.ThermalData != null && info.ThermalData.IsValid && info.ThermalData.TempSensorEnabled));
        }

        public MemoryConfig(Cpu cpuInstance)
        {
            cpu = cpuInstance;
            ChannelsPerDimm = 1; // Type == MemType.DDR5 ? 2u : 1u;
            Channels = new List<Channel>();
            Modules = new List<MemoryModule>();
            Timings = new List<KeyValuePair<uint, BaseDramTimings>>();

            ReadModulesInfo();

            if (!Mutexes.WaitPciBus(5000))
            {
                throw new CoreException(CoreStatus.PciBusTimeout, "MemoryConfig: Timeout waiting for PCI bus mutex.", 5000);
            }

            //var offset = Modules.Count > 0 ? Modules[0].DctOffset : 0;
            //Type = (MemType)(cpu.ReadDword(offset | DRAM_TYPE_REG_ADDR) & DRAM_TYPE_BIT_MASK);

            try
            {
                ReadChannelsNoLock();

                foreach (MemoryModule module in Modules)
                {
                    if (Type == MemType.DDR4 || Type == MemType.LPDDR4)
                        Timings.Add(new KeyValuePair<uint, BaseDramTimings>(module.DctOffset, new Ddr4Timings(cpu)));
                    else if (Type == MemType.DDR5 || Type == MemType.LPDDR5)
                        Timings.Add(new KeyValuePair<uint, BaseDramTimings>(module.DctOffset, new Ddr5Timings(cpu)));

                    ReadTimingsInternal(module.DctOffset);
                }
            }
            finally
            {
                Mutexes.ReleasePciBus();
            }

            // The SPD, the hub / PMIC telemetry and the DDR4 thermal sensors take hundreds of ms of SMBus traffic.
            // By default they are read here, so SpdInfo / Ddr4Spd / Ddr4ThermalSensors and the module manufacturers
            // are complete when the constructor returns. With CoreOptions.SpdLoadInBackground the read runs on a
            // background thread instead and startup only waits for the UMC registers above; consumers then get
            // SpdInfoLoaded when the data is in, or wait for it with WaitForSpdInfo.
            if (Type == MemType.DDR4 || IsSpdSupported)
            {
                if (CoreOptions.Current.SpdLoadInBackground)
                    StartSpdLoad();
                else
                    LoadSpdInfo();
            }
            else
            {
                MarkSpdLoaded();
            }
        }

        // ---------------------------------------------------------------- background SPD load

        // Set once the background SPD load has finished (or there is nothing to load).
        private readonly ManualResetEvent spdLoaded = new ManualResetEvent(false);

        private readonly object spdEventLock = new object();
        private EventHandler spdInfoLoadedHandlers;

        // Set by Dispose under spdEventLock: spdLoaded is neither signalled nor subscribed to after that.
        private bool spdDisposed;

        /// <summary>
        /// Raised once the startup SPD read is done: <see cref="SpdInfo"/> / <see cref="Ddr4Spd"/>, the DDR4 thermal
        /// sensors and the module manufacturers from the SPD are then available. Also raised when it failed (the data is
        /// then empty). With <see cref="CoreOptions.SpdLoadInBackground"/> it is raised on the loading thread, so handlers
        /// must not block and must marshal to the UI thread as needed. Subscribing does not replay an event that has
        /// already been raised, so a subscriber that may be late checks <see cref="IsSpdInfoLoaded"/> itself.
        /// </summary>
        public event EventHandler SpdInfoLoaded
        {
            add
            {
                if (value == null)
                    return;

                lock (spdEventLock)
                {
                    if (spdDisposed)
                        return;

                    spdInfoLoadedHandlers += value;
                }
            }
            remove
            {
                lock (spdEventLock)
                {
                    spdInfoLoadedHandlers -= value;
                }
            }
        }

        // Marks the startup SPD read as done and calls the handlers added so far. Later ones are called when added.
        private void MarkSpdLoaded()
        {
            EventHandler handlers;
            lock (spdEventLock)
            {
                if (spdDisposed)
                    return;

                spdLoaded.Set();
                handlers = spdInfoLoadedHandlers;
                spdInfoLoadedHandlers = null;
            }

            RaiseSpdInfoLoaded(handlers);
        }

        private void RaiseSpdInfoLoaded(EventHandler handlers)
        {
            if (handlers == null)
                return;

            try
            {
                handlers(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"MemoryConfig: SpdInfoLoaded handler failed: {ex.Message}");
            }
        }

        /// <summary>True once the startup SPD read is done, or this instance was disposed.</summary>
        public bool IsSpdInfoLoaded
        {
            get
            {
                try
                {
                    return spdLoaded.WaitOne(0, false);
                }
                catch (ObjectDisposedException)
                {
                    return true;
                }
            }
        }

        /// <summary>
        /// Waits for the startup SPD read. True when it is done. Returns at once unless
        /// <see cref="CoreOptions.SpdLoadInBackground"/> is set; do not wait on the UI thread.
        /// </summary>
        public bool WaitForSpdInfo(int millisecondsTimeout)
        {
            try
            {
                return spdLoaded.WaitOne(millisecondsTimeout, false);
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        /// <summary>
        /// Drops what this instance owns: the subscribers of <see cref="SpdInfoLoaded"/>, the event the startup
        /// SPD read signals, and the per-module timings. The SMBus driver is shared and outlives this object, so
        /// it is left alone. Safe to call while the background SPD read is still running.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing || disposedValue)
                return;

            disposedValue = true;

            bool loadFinished;
            lock (spdEventLock)
            {
                // Handlers go first: nothing more is raised, and subscribers are no longer kept alive by this
                spdInfoLoadedHandlers = null;
                spdDisposed = true;
                loadFinished = spdLoaded.WaitOne(0, false);
            }

            // Only close the handle once the loader can no longer signal it. While a load is still in flight the
            // handle is left to its finalizer rather than risking a throw on that thread, which would be unhandled.
            if (loadFinished)
            {
                try
                {
                    spdLoaded.Close();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"MemoryConfig: could not close the SPD event: {ex.Message}");
                }
            }

            List<KeyValuePair<uint, BaseDramTimings>> timings = Timings;
            if (timings != null)
            {
                foreach (KeyValuePair<uint, BaseDramTimings> entry in timings)
                {
                    try
                    {
                        if (entry.Value != null)
                            entry.Value.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"MemoryConfig: disposing timings failed: {ex.Message}");
                    }
                }
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        private bool disposedValue;

        private void StartSpdLoad()
        {
            try
            {
                var thread = new Thread(LoadSpdInfo)
                {
                    IsBackground = true,
                    Name = "ZenStates SPD",
                };
                thread.Start();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"MemoryConfig: could not start the SPD thread: {ex.Message}");
                MarkSpdLoaded();
            }
        }

        private void LoadSpdInfo()
        {
            try
            {
                if (Type == MemType.DDR4)
                {
                    // Module thermal sensors (TSOD); read-only, modules without one are simply listed without data.
                    Dictionary<byte, Ddr4ThermalData> sensors = Ddr4ThermalSensor.ReadAll(smbusDriver);
                    Ddr4ThermalSensors = sensors;

                    // Only the SPD bytes needed at startup; the SPD window reads the rest
                    Dictionary<byte, Ddr4SpdInfo> ddr4Info = Ddr4SpdReader.ReadInitInfoAll();
                    LinkDdr4ThermalSensors(ddr4Info);
                    Ddr4Spd = ddr4Info;

                    var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Ddr4SpdInfo entry in ddr4Info.Values)
                    {
                        if (entry != null && entry.IsValid)
                            AddModuleManufacturer(names, entry.ModulePartNumber, entry.ModuleManufacturer);
                    }
                    UpdateModuleManufacturers(names);
                }
                else
                {
                    // Only read partial info needed for initialization as reading whole SPD data is expensive
                    Dictionary<byte, Ddr5SpdInfo> ddr5Info = Ddr5SpdReader.ReadInitInfoAll();

                    lock (spdInfoLock)
                    {
                        Dictionary<byte, Ddr5SpdInfo> current = spdInfo;
                        if (ddr5Info.Count > 0 || current == null)
                            spdInfo = CopySnapshot(ddr5Info);
                    }

                    var ddr5Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var spdEntry in ddr5Info.Values)
                    {
                        if (spdEntry != null && spdEntry.IsValid)
                            AddModuleManufacturer(ddr5Names, spdEntry.ModulePartNumber, spdEntry.ModuleManufacturer);
                    }
                    UpdateModuleManufacturers(ddr5Names);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"MemoryConfig: background SPD read failed: {ex.Message}");
            }
            finally
            {
                MarkSpdLoaded();
            }
        }

        // Sparse SPD reads cannot be matched by position. Only unambiguous part numbers update SMBIOS names.
        private static void AddModuleManufacturer(Dictionary<string, string> names, string partNumber, string name)
        {
            partNumber = SafeTrim(partNumber);
            name = SafeTrim(name);
            if (partNumber.Length == 0 || name.Length == 0)
                return;

            if (names.TryGetValue(partNumber, out string previous))
            {
                if (previous == null || string.Equals(previous, name, StringComparison.OrdinalIgnoreCase))
                    return;
                bool previousUnknown = previous.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase);
                bool currentUnknown = name.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase);
                if (previousUnknown && !currentUnknown)
                    names[partNumber] = name;
                else if (previousUnknown == currentUnknown)
                    names[partNumber] = null;
                return;
            }

            names.Add(partNumber, name);
        }

        private void UpdateModuleManufacturers(Dictionary<string, string> spdNames)
        {
            try
            {
                foreach (MemoryModule module in Modules)
                {
                    if (module == null || !spdNames.TryGetValue(SafeTrim(module.PartNumber), out string name) ||
                        string.IsNullOrEmpty(name))
                        continue;

                    if (string.IsNullOrEmpty(module.Manufacturer) ||
                        module.Manufacturer.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase) ||
                        !name.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        module.Manufacturer = name;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"MemoryConfig: Failed to update manufacturer info from SPD: {ex.Message}");
            }
        }

        // Attaches the thermal sensor of each module (found at startup) to its SPD entry.
        private void LinkDdr4ThermalSensors(Dictionary<byte, Ddr4SpdInfo> spd)
        {
            Dictionary<byte, Ddr4ThermalData> sensors = ddr4ThermalSensors;
            if (spd == null || sensors == null)
                return;

            foreach (KeyValuePair<byte, Ddr4SpdInfo> entry in spd)
            {
                if (entry.Value != null && sensors.TryGetValue(entry.Key, out Ddr4ThermalData sensor))
                    entry.Value.ThermalData = sensor;
            }
        }

        /// <summary>Reads and decodes the whole SPD of all DDR4 modules (not cached; see <see cref="RefreshSpdInfo"/>).</summary>
        public Dictionary<byte, Ddr4SpdInfo> ReadAndDecodeAllDdr4()
        {
            if (Type != MemType.DDR4)
                return null;

            Dictionary<byte, Ddr4SpdInfo> info = Ddr4SpdReader.ReadAll();
            LinkDdr4ThermalSensors(info);
            return info;
        }

        internal static MemType SMBiosDramTypeToMemType(MemoryType type)
        {
            switch (type)
            {
                case MemoryType.DDR4:
                    return MemType.DDR4;
                case MemoryType.LPDDR4:
                    return MemType.LPDDR4;
                case MemoryType.DDR5:
                    return MemType.DDR5;
                case MemoryType.LPDDR5:
                    return MemType.LPDDR5;
                default:
                    return MemType.UNKNOWN;
            }
        }

        internal void ReadTimingsInternal(uint offset = 0)
        {
            foreach (var item in Timings)
            {
                if (item.Key == offset)
                {
                    item.Value.Read(offset);
                    break;
                }
            }
        }

        public BaseDramTimings ReadTimings(uint offset = 0)
        {
            if (!Mutexes.WaitPciBus(5000))
            {
                throw new CoreException(CoreStatus.PciBusTimeout, "ReadTimings: Timeout waiting for PCI bus mutex.", 5000);
            }

            try
            {
                ReadTimingsInternal(offset);

                // A plain scan: Find would allocate a closure and a delegate on every refresh
                foreach (KeyValuePair<uint, BaseDramTimings> entry in Timings)
                {
                    if (entry.Key == offset)
                        return entry.Value;
                }

                return null;
            }
            finally
            {
                Mutexes.ReleasePciBus();
            }
        }

        /// <summary>
        /// Uses the SPD copies of the APOB when no module SPD could be read (soldered LPDDR5 has no SPD device). Called
        /// once the APOB is read; does nothing for DDR4 or when SPDs were read from the bus.
        /// </summary>
        internal void UseApobSpd(IList<Hardware.Apob.ApobDimmSpd> slots)
        {
            if (!IsSpdSupported || slots == null || slots.Count == 0)
                return;

            lock (spdInfoLock)
            {
                Dictionary<byte, Ddr5SpdInfo> current = spdInfo;
                if (current != null && current.Count > 0)
                    return;

                Dictionary<byte, Ddr5SpdInfo> fromApob = Ddr5SpdReader.DecodeApobSpd(slots);
                if (fromApob.Count > 0)
                    spdInfo = fromApob;
            }
        }

        public Dictionary<byte, Ddr5SpdInfo> ReadAndDecodeAll()
        {
            if (!IsSpdSupported)
                return null;

            return Ddr5SpdReader.ReadAll();
        }

        public bool RefreshSpdInfo()
        {
            // The startup read is still running (background load only): let it finish, then this read can merge over it.
            // Blocks up to 10 s then, so call this from a worker thread.
            WaitForSpdInfo(10000);

            if (Type == MemType.DDR4)
                return RefreshDdr4SpdInfo();

            if (!IsSpdSupported)
                return false;

            // @TODO: Extract common spd properties in base class
            Dictionary<byte, Ddr5SpdInfo> cached = spdInfo;
            if (IsDdr5SpdCacheComplete(cached))
                return true;

            try
            {
                Dictionary<byte, Ddr5SpdInfo> info = ReadAndDecodeAll();
                if (info == null || info.Count == 0)
                    return false;

                lock (spdInfoLock)
                {
                    // Build a new dictionary and publish it with a single reference swap, so
                    // readers iterating the previous snapshot never see it mutated.
                    Dictionary<byte, Ddr5SpdInfo> current = spdInfo;
                    Dictionary<byte, Ddr5SpdInfo> merged = current != null
                        ? new Dictionary<byte, Ddr5SpdInfo>(current)
                        : new Dictionary<byte, Ddr5SpdInfo>();

                    bool updated = false;
                    foreach (var entry in info)
                    {
                        if (entry.Value != null && entry.Value.IsValid)
                        {
                            merged[entry.Key] = entry.Value;
                            updated = true;
                        }
                    }

                    if (!updated)
                        return false;
                    spdInfo = merged;
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"RefreshSpdInfo: {ex.Message}");
                return false;
            }
        }

        private static bool IsDdr5SpdCacheComplete(Dictionary<byte, Ddr5SpdInfo> cached)
        {
            if (cached == null || cached.Count == 0)
                return false;
            foreach (Ddr5SpdInfo entry in cached.Values)
            {
                if (entry == null || entry.IsPartial || !entry.IsValid)
                    return false;
            }
            return true;
        }

        private bool RefreshDdr4SpdInfo()
        {
            Dictionary<byte, Ddr4SpdInfo> cached = ddr4Spd;
            if (cached != null && cached.Count > 0)
            {
                bool anyPartial = false;
                foreach (Ddr4SpdInfo entry in cached.Values)
                {
                    if (entry == null || entry.IsPartial || !entry.IsValid)
                    {
                        anyPartial = true;
                        break;
                    }
                }
                if (!anyPartial)
                    return true;
            }

            try
            {
                Dictionary<byte, Ddr4SpdInfo> info = ReadAndDecodeAllDdr4();
                if (info == null || info.Count == 0)
                    return false;

                lock (spdInfoLock)
                {
                    Dictionary<byte, Ddr4SpdInfo> current = ddr4Spd;
                    Dictionary<byte, Ddr4SpdInfo> merged = current != null
                        ? new Dictionary<byte, Ddr4SpdInfo>(current)
                        : new Dictionary<byte, Ddr4SpdInfo>();

                    foreach (var entry in info)
                    {
                        // Keep what was read at startup if this read came back worse
                        if (entry.Value != null && entry.Value.IsValid)
                            merged[entry.Key] = entry.Value;
                    }

                    ddr4Spd = merged;
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"RefreshDdr4SpdInfo: {ex.Message}");
                return false;
            }
        }

        public bool RefreshTelemetry(int uiRefreshIntervalMs = 2000)
        {
            // Work on snapshots; RefreshSpdInfo may swap SpdInfo concurrently.
            Dictionary<byte, Ddr5SpdInfo> snapshot = null;
            Dictionary<byte, Ddr4ThermalData> ddr4Sensors = null;

            if (Type == MemType.DDR4)
            {
                ddr4Sensors = ddr4ThermalSensors;
                if (ddr4Sensors == null || ddr4Sensors.Count == 0)
                    return false;
            }
            else
            {
                if (!IsSpdSupported)
                    return false;

                snapshot = spdInfo;
                if (snapshot == null || snapshot.Count == 0)
                    return false;
                bool hasTelemetry = false;
                foreach (Ddr5SpdInfo info in snapshot.Values)
                {
                    if (HasDdr5Telemetry(info))
                    {
                        hasTelemetry = true;
                        break;
                    }
                }
                if (!hasTelemetry)
                    return false;
            }

            // Mask off the sign bit to handle TickCount wrap-around safely.
            long now = Environment.TickCount & int.MaxValue;
            long previousTick;

            // Reserve this refresh before any I/O: a second caller that arrives while this one waits for
            // or holds the SMBus sees the new tick and skips, instead of queueing the same reads again.
            lock (telemetryThrottleLock)
            {
                previousTick = LastTelemetryRefreshTick;
                long elapsed = now - previousTick;

                if (elapsed >= 0 && elapsed < uiRefreshIntervalMs)
                    return false;

                LastTelemetryRefreshTick = now;
            }

            bool updated = false;

            if (!Mutexes.WaitSmbus(5000))
            {
                Debug.WriteLine("RefreshTelemetry: Timeout waiting for SMBus bus mutex.");
                ReleaseTelemetryReservation(now, previousTick);
                return false;
            }

            try
            {
                updated = ddr4Sensors != null
                    ? Ddr4ThermalSensor.RefreshAllNoLock(smbusDriver, ddr4Sensors)
                    : RefreshDdr5TelemetryNoLock(snapshot);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"RefreshTelemetry: {ex.Message}");
            }
            finally
            {
                Mutexes.ReleaseSmbus();
            }

            // Nothing was read: let the next call try again right away, as before.
            if (!updated)
                ReleaseTelemetryReservation(now, previousTick);

            return updated;
        }

        // Reads the PMIC and SPD hub temperature of every DDR5 module; the SMBus mutex must be held.
        private bool RefreshDdr5TelemetryNoLock(Dictionary<byte, Ddr5SpdInfo> snapshot)
        {
            bool updated = false;

            if (smbusDriver == null || !smbusDriver.ChangePortNoLock(-1, out int savedPort))
                return false;

            try
            {
                if (!Spd5118Hub.SelectHubPortNoLock(smbusDriver, false))
                    return false;

                foreach (var info in snapshot)
                {
                    if (!HasDdr5Telemetry(info.Value))
                        continue;

                    Ddr5Pmic pmic = info.Value?.Pmic;
                    if (pmic != null && pmic.IsValid && pmic.RefreshNoLock(smbusDriver))
                        updated = true;

                    // Updated in place, so the limits read with the SPD are kept. The key is the hub address.
                    Ddr5ThermalData td = info.Value?.ThermalData;
                    if (td != null && td.IsValid && td.TempSensorEnabled &&
                        Ddr5ThermalSensor.RefreshTemperatureAndStatusNoLock(smbusDriver, info.Key, td))
                        updated = true;
                }
            }
            finally
            {
                if (savedPort >= 0)
                    smbusDriver.ChangePortNoLock(savedPort);
            }

            return updated;
        }

        // Undoes a reservation that read nothing, unless a later refresh has reserved since.
        private void ReleaseTelemetryReservation(long reservedTick, long previousTick)
        {
            lock (telemetryThrottleLock)
            {
                if (LastTelemetryRefreshTick == reservedTick)
                    LastTelemetryRefreshTick = previousTick;
            }
        }

        private void ReadModulesInfo()
        {
            MemoryDevice[] devices = SMBiosSingleton.Instance.MemoryDevices;
            if (devices == null)
                return;

            foreach (var module in devices)
            {
                if (module != null && module.Size > 0)
                {
                    ulong sizeInBytes = (ulong)module.Size * 1024 * 1024;
                    var type = SMBiosDramTypeToMemType(module.Type);
                    Modules.Add(new MemoryModule(SafeTrim(module.PartNumber), SafeTrim(module.BankLocator),
                        SafeTrim(module.ManufacturerName), SafeTrim(module.DeviceLocator),
                        sizeInBytes, module.Speed, type));
                }
            }

            if (Modules.Count > 0)
            {
                ulong totalCapacity = 0UL;
                foreach (MemoryModule module in Modules)
                {
                    totalCapacity += module.Capacity.SizeInBytes;
                }
                TotalCapacity = new Capacity(totalCapacity);
                Type = Modules[0].Type;
            }
        }

        private static string SafeTrim(string value)
        {
            return value == null ? string.Empty : value.Trim();
        }

        // TODO: Use rank from spd with priority over register value
        /// <param name="address">LPDDR5: the DIMM's first address mask register.</param>
        /// <param name="channelOffset">The UMC offset of the channel.</param>
        /// <param name="dimm">The DIMM in the channel, 0 or 1.</param>
        private MemRank GetRank(uint address, uint channelOffset, int dimm)
        {
            if (Type == MemType.DDR4 || Type == MemType.LPDDR4 || Type == MemType.DDR5)
            {
                // The ranks are the chip selects in use: DIMM n has CS 2n and 2n+1, whose base address registers
                // (BaseAddr, 0x50000 + 4 x CS) have CSEnable, bit 0, set when enabled; the even CS of a pair is
                // populated whenever the odd one is. Bit 0 of DIMM_CFG, read before, is OnDimmMirror (see
                // DimmConfiguration), which only usually goes with a second rank.
                int ranks = 0;
                for (int cs = 2 * dimm; cs <= 2 * dimm + 1; cs++)
                {
                    if ((cpu.ReadDwordNoLock(channelOffset | (uint)(0x50000 + 4 * cs)) & 1) != 0)
                        ranks++;
                }
                return ranks > 1 ? MemRank.DR : MemRank.SR;
            }
            if (Type == MemType.LPDDR5)
            {
                var value = cpu.ReadDwordNoLock(address);
                if (value != 0 && (value == 0x07FFFBFE || Utils.GetBits(value, 9, 2) < 3))
                    return MemRank.DR;
                value = cpu.ReadDwordNoLock(address + 4);
                if (value != 0 && (value == 0x07FFFBFE || Utils.GetBits(value, 9, 2) < 3))
                    return MemRank.DR;
            }

            return MemRank.SR;
        }

        private DramAddressConfig GetAddressConfig(uint address, uint channelOffset, int dimm)
        {
            var value = cpu.ReadDwordNoLock(address);
            var config = new DramAddressConfig();
            if (value != 0)
            {
                config.NumBanks = Utils.GetBits(value, 20, 2);
                config.NumCol = 5 + Utils.GetBits(value, 16, 4);
                config.NumRow = 10 + Utils.GetBits(value, 8, 4);
                config.NumRM = Utils.GetBits(value, 4, 3);
                config.NumBankGroups = Utils.GetBits(value, 2, 2);
                config.Rank = GetRank(address - 0x20, channelOffset, dimm);
            }
            return config;
        }

        private void ReadChannelsNoLock()
        {
            int dimmIndex = 0;
            //uint dimmsPerChannel = 1;

            // Get the offset by probing the UMC0 to UMC7
            // It appears that offsets 0x80 and 0x84 are DIMM config registers
            // When a DIMM is DR, bit 0 is set to 1
            // 0x50000
            // offset 0, bit 0 when set to 1 means DIMM1 is installed
            // offset 8, bit 0 when set to 1 means DIMM2 is installed
            for (uint i = 0; i < MAX_CHANNELS * ChannelsPerDimm; i += ChannelsPerDimm)
            {
                try
                {
                    if (dimmIndex >= Modules.Count)
                        break;

                    uint offset = i << 20;
                    bool channel = Utils.GetBits(cpu.ReadDwordNoLock(offset | 0x50DF0), 19, 1) == 0;
                    bool dimm1 = Utils.GetBits(cpu.ReadDwordNoLock(offset | 0x50000), 0, 1) == 1;
                    bool dimm2 = Utils.GetBits(cpu.ReadDwordNoLock(offset | 0x50008), 0, 1) == 1;
                    bool enabled = channel && (dimm1 || dimm2);

                    Channels.Add(new Channel()
                    {
                        Enabled = enabled,
                        Offset = offset,
                    });

                    if (enabled)
                    {
                        if (dimm1)
                        {
                            var address = offset | ((Type == MemType.DDR4 || Type == MemType.LPDDR4) ? 0x50080u : 0x50020u);
                            MemoryModule module = Modules[dimmIndex];
                            module.Slot = $"{Convert.ToChar(i / ChannelsPerDimm + 65)}1";
                            module.DctOffset = offset;
                            module.Rank = GetRank(address, offset, 0);
                            module.AddressConfig = GetAddressConfig(offset | 0x50040, offset, 0);
                            dimmIndex += 1;
                        }

                        if (dimm2)
                        {
                            var address = offset | ((Type == MemType.DDR4 || Type == MemType.LPDDR4) ? 0x50084u : 0x50028u);
                            MemoryModule module = Modules[dimmIndex];
                            module.Slot = $"{Convert.ToChar(i / ChannelsPerDimm + 65)}2";
                            module.DctOffset = offset;
                            module.Rank = GetRank(address, offset, 1);
                            module.AddressConfig = GetAddressConfig(offset | 0x50048, offset, 1);
                            dimmIndex += 1;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"ReadChannelsNoLock: channel {i} skipped ({ex.GetType().Name}): {ex.Message}");
                }
            }
        }
    }
}
/*
0x0025060c
0x25060c    0010 0101 0000 0110 0000 1100
    numBanks[21:20]  32 banks(2h)
    numCol[19:16] 10 + 5
    NumRow[11:8] 10 + 6
    numRM[6:4] 0
    bank groups 8 (3h)

> 0x00150508
0x150508    0001 0101 0000 0101 0000 1000
    numBanks [21:20]  32 banks (2h)
    numCol [19:16] 10 + 5
    NumRow [11:8] 10 + 5
    numRM [6:4] 0
    bank groups [3:2] 4 (2h)

*/