using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using ZenStates.Core.Common;
using ZenStates.Core.Hardware.MutexLock;
using Mutexes = ZenStates.Core.Hardware.Mutexes;

namespace ZenStates.Core.PawnIo
{
    /// <summary>
    /// Provides access to AMD Ryzen SMU (System Management Unit) functionality
    /// for reading PM table sensors and system information.
    /// Adopted from LibreHardwareMonitor
    /// </summary>
    public class RyzenSmu : IDisposable
    {
        #region Command Constants
        private const string IOCTL_GET_SMU_VERSION = "ioctl_get_smu_version";
        private const string IOCTL_SEND_SMU_COMMAND = "ioctl_send_smu_command";
        private const string IOCTL_READ_SMU_REGISTER = "ioctl_read_smu_register";
        private const string IOCTL_WRITE_SMU_REGISTER = "ioctl_write_smu_register";
        private const string IOCTL_RESOLVE_PM_TABLE = "ioctl_resolve_pm_table";
        private const string IOCTL_READ_PM_TABLE = "ioctl_read_pm_table";
        private const string IOCTL_UPDATE_PM_TABLE = "ioctl_update_pm_table";
        private const string IOCTL_GET_CODE_NAME = "ioctl_get_code_name";
        #endregion

        #region Private Fields

        private readonly PawnIo _pawnIo;
        private readonly CpuCodeName _cpuCodeName;
        private bool _isSupported;
        private Exception _initializationException;
        private uint _pmTableVersion;
        private long _dramBaseAddress;
        private volatile bool _pmTableResolvePending;
        private readonly object _resolveLock = new object();
        private uint _pmTableSize;
        private uint _pmTableSizeAlt;
        private uint _detectedPmTableSize;
        private volatile bool _disposed;
        private readonly object _disposeLock = new object();

        #endregion

        #region Static Data

        /// <summary>
        /// Dictionary mapping PM table versions to their supported sensor definitions.
        /// Each version corresponds to different CPU architectures (Zen, Zen 2, Zen 3, Zen 4).
        /// </summary>
        private static readonly Dictionary<uint, Dictionary<uint, SmuSensorDefinition>> SupportedPmTableVersions =
            new Dictionary<uint, Dictionary<uint, SmuSensorDefinition>>()
            {
                {
                    // Zen Raven Ridge APU
                    0x001E0004, new Dictionary<uint, SmuSensorDefinition>
                    {
                        { 7, new SmuSensorDefinition("TDC", SensorType.Current, 1.0f) },
                        { 11, new SmuSensorDefinition("EDC", SensorType.Current, 1.0f) },
                        { 66, new SmuSensorDefinition("SoC", SensorType.Current, 1.0f) },
                        { 67, new SmuSensorDefinition("SoC", SensorType.Power, 1.0f) },
                        { 108, new SmuSensorDefinition("Core #1", SensorType.Temperature, 1.0f) },
                        { 109, new SmuSensorDefinition("Core #2", SensorType.Temperature, 1.0f) },
                        { 110, new SmuSensorDefinition("Core #3", SensorType.Temperature, 1.0f) },
                        { 111, new SmuSensorDefinition("Core #4", SensorType.Temperature, 1.0f) },
                        { 150, new SmuSensorDefinition("GFX", SensorType.Voltage, 1.0f) },
                        { 151, new SmuSensorDefinition("GFX", SensorType.Temperature, 1.0f) },
                        { 154, new SmuSensorDefinition("GFX", SensorType.Clock, 1.0f) },
                        { 156, new SmuSensorDefinition("GFX", SensorType.Load, 1.0f) },
                        { 166, new SmuSensorDefinition("Fabric", SensorType.Clock, 1.0f) },
                        { 177, new SmuSensorDefinition("Uncore", SensorType.Clock, 1.0f) },
                        { 178, new SmuSensorDefinition("Memory", SensorType.Clock, 1.0f) },
                        { 342, new SmuSensorDefinition("Displays", SensorType.Factor, 1.0f) }
                    }
                },
                {
                    // Zen 2
                    0x00240903, new Dictionary<uint, SmuSensorDefinition>
                    {
                        { 15, new SmuSensorDefinition("TDC", SensorType.Current, 1.0f) },
                        { 21, new SmuSensorDefinition("EDC", SensorType.Current, 1.0f) },
                        { 48, new SmuSensorDefinition("Fabric", SensorType.Clock, 1.0f) },
                        { 50, new SmuSensorDefinition("Uncore", SensorType.Clock, 1.0f) },
                        { 51, new SmuSensorDefinition("Memory", SensorType.Clock, 1.0f) },
                        { 115, new SmuSensorDefinition("SoC", SensorType.Temperature, 1.0f) }
                    }
                },
                {
                    // Zen 3
                    0x00380805, new Dictionary<uint, SmuSensorDefinition>
                    {
                        { 3, new SmuSensorDefinition("TDC", SensorType.Current, 1.0f) },
                        // Note: EDC requires post-processing for this version
                        { 48, new SmuSensorDefinition("Fabric", SensorType.Clock, 1.0f) },
                        { 50, new SmuSensorDefinition("Uncore", SensorType.Clock, 1.0f) },
                        { 51, new SmuSensorDefinition("Memory", SensorType.Clock, 1.0f) },
                        { 127, new SmuSensorDefinition("SoC", SensorType.Temperature, 1.0f) }
                    }
                },
                {
                    // Zen 4
                    0x00540004, new Dictionary<uint, SmuSensorDefinition>
                    {
                        { 3, new SmuSensorDefinition("CPU PPT", SensorType.Power, 1.0f) },
                        { 11, new SmuSensorDefinition("Package", SensorType.Temperature, 1.0f) },
                        { 20, new SmuSensorDefinition("Core Power", SensorType.Power, 1.0f) },
                        { 21, new SmuSensorDefinition("SOC Power", SensorType.Power, 1.0f) },
                        { 22, new SmuSensorDefinition("Misc Power", SensorType.Power, 1.0f) },
                        { 26, new SmuSensorDefinition("Total Power", SensorType.Power, 1.0f) },
                        { 47, new SmuSensorDefinition("VDDCR", SensorType.Voltage, 1.0f) },
                        { 48, new SmuSensorDefinition("TDC", SensorType.Current, 1.0f) },
                        { 49, new SmuSensorDefinition("EDC", SensorType.Current, 1.0f) },
                        { 52, new SmuSensorDefinition("VDDCR SoC", SensorType.Voltage, 1.0f) },
                        { 57, new SmuSensorDefinition("VDD Misc", SensorType.Voltage, 1.0f) },
                        { 70, new SmuSensorDefinition("Fabric", SensorType.Clock, 1.0f) },
                        { 74, new SmuSensorDefinition("Uncore", SensorType.Clock, 1.0f) },
                        { 78, new SmuSensorDefinition("Memory", SensorType.Clock, 1.0f) },
                        { 211, new SmuSensorDefinition("IOD Hotspot", SensorType.Temperature, 1.0f) },
                        { 268, new SmuSensorDefinition("LDO VDD", SensorType.Voltage, 1.0f) },
                        { 539, new SmuSensorDefinition("L3 (CCD1)", SensorType.Temperature, 1.0f) },
                        { 540, new SmuSensorDefinition("L3 (CCD2)", SensorType.Temperature, 1.0f) }
                    }
                }
            };

        #endregion

        #region Constructor and Initialization

        /// <summary>
        /// Initializes a new instance of the RyzenSmu class.
        /// Automatically detects CPU and initializes PM table access.
        /// </summary>
        public RyzenSmu()
        {
            try
            {
                // Load the PawnIO module from embedded resource
                string resourceName = "ZenStates.Core.Resources.PawnIo.RyzenSMU.bin";
                _pawnIo = PawnIo.LoadModuleFromResource(typeof(RyzenSmu).Assembly, resourceName);
                //_pawnIo = PawnIo.LoadModuleFromFile("RyzenSMU.amx");

                // Get CPU information
                _cpuCodeName = (CpuCodeName)GetCodeName();

                // Resolve PM table information
                try
                {
                    ResolvePmTable(out _pmTableVersion, out _dramBaseAddress, DEFAULT_LOCK_TIMEOUT_MS);
                }
                catch (Exception ex) when (CoreException.IsTimeoutException(ex))
                {
                    _pmTableResolvePending = true;
                    _isSupported = false;
                    _initializationException = ex;
                    Debug.WriteLine("RyzenSmu: PM table resolution deferred (PCI bus lock timeout): " + ex.Message);
                    return;
                }

                // Configure PM table size based on CPU and version
                ConfigurePmTableSize();

                _isSupported = true;
            }
            catch (Exception ex)
            {
                _isSupported = false;
                _initializationException = ex;
                Debug.WriteLine("RyzenSmu initialization failed: " + ex.Message);
            }
        }

        #endregion

        #region Public Properties

        /// <summary>
        /// Gets a value indicating whether the PawnIO module is loaded.
        /// </summary>
        public bool IsLoaded => _pawnIo?.IsLoaded ?? false;

        /// <summary>
        /// Gets a value indicating whether the current CPU is supported.
        /// </summary>
        public bool IsSupported => _isSupported;

        /// <summary>
        /// Gets the CPU code name.
        /// </summary>
        public CpuCodeName CpuCodeName => _cpuCodeName;

        /// <summary>
        /// Gets the PM table version.
        /// </summary>
        public uint PmTableVersion => _pmTableVersion;

        /// <summary>
        /// Gets the PM table size.
        /// Temporary add setter to update from legacy PowerTable if needed
        /// </summary>
        public uint PmTableSize
        {
            get => _pmTableSize;
            set => _pmTableSize = value;
        }

        /// <summary>
        /// Gets the DRAM base address for the PM table.
        /// </summary>
        public long DramBaseAddress => _dramBaseAddress;

        /// <summary>
        /// Gets a value indicating whether the PM table layout is defined for this CPU.
        /// </summary>
        public bool IsPmTableLayoutDefined => SupportedPmTableVersions.ContainsKey(_pmTableVersion);

        /// <summary>
        /// Gets a value indicating whether PM table resolution was deferred because the PCI bus
        /// lock timed out during initialization. Call <see cref="TryResolvePmTable"/> to retry.
        /// </summary>
        public bool IsPmTableResolvePending => _pmTableResolvePending;

        #endregion

        private const int DEFAULT_LOCK_TIMEOUT_MS = 5000;

        /// <summary>
        /// Retries a PM table resolution that was deferred by a PCI bus lock timeout.
        /// Returns true once the table is resolved (or was already resolved and supported).
        /// A genuine resolution failure is final and is not retried again.
        /// </summary>
        public bool TryResolvePmTable(int lockTimeoutMs = DEFAULT_LOCK_TIMEOUT_MS)
        {
            ThrowIfDisposed();

            if (!_pmTableResolvePending)
                return _isSupported;

            lock (_resolveLock)
            {
                if (!_pmTableResolvePending)
                    return _isSupported;

                try
                {
                    ResolvePmTable(out uint version, out long baseAddress, lockTimeoutMs);
                    _pmTableVersion = version;
                    _dramBaseAddress = baseAddress;
                    ConfigurePmTableSize();
                    _initializationException = null;
                    _isSupported = true;
                    _pmTableResolvePending = false;
                    return true;
                }
                catch (Exception ex) when (CoreException.IsTimeoutException(ex))
                {
                    // Still contended; stay pending and let a later refresh try again.
                    Debug.WriteLine("RyzenSmu: PM table resolution still pending: " + ex.Message);
                    return false;
                }
                catch (Exception ex)
                {
                    _initializationException = ex;
                    _pmTableResolvePending = false;
                    Debug.WriteLine("RyzenSmu: PM table resolution failed: " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>
        /// Gets the SMU version.
        /// </summary>
        /// <returns>
        /// The SMU version as a 32-bit unsigned integer, or 0 when it could not be read (the driver call failed or
        /// the PCI bus lock timed out).
        /// </returns>
        public uint GetSmuVersion()
        {
            ThrowIfDisposed();

            if (!Mutexes.WaitPciBus(DEFAULT_LOCK_TIMEOUT_MS))
            {
                Debug.WriteLine("RyzenSmu: timed out waiting for the PCI bus lock, SMU version not read.");
                return 0;
            }

            try
            {
                long[] output = new long[1];
                int hr = _pawnIo.ExecuteHr(IOCTL_GET_SMU_VERSION, new long[0], 0, output, 1, out uint returnSize);
                if (hr != 0 || returnSize == 0)
                {
                    Debug.WriteLine($"RyzenSmu: ioctl_get_smu_version failed (0x{hr:X8}, {returnSize} value(s) returned).");
                    return 0;
                }

                return unchecked((uint)(output[0] & 0xffffffff));
            }
            finally
            {
                Mutexes.ReleasePciBus();
            }
        }

        /// <summary>
        /// Send the SMU Command to RSMU. PawnIO module does not support other mailboxes.
        /// </summary>
        /// <returns>The SMU status converted to HR result.</returns>
        public int SendRsmuCommand(uint command, ref uint[] args)
        {
            ThrowIfDisposed();

            if (args == null) throw new ArgumentNullException(nameof(args));
            if (args.Length < 6) throw new ArgumentException("args must have at least 6 elements.", nameof(args));

            using (new PciBusLock())
            {
                long[] inputBuffer = new long[7];
                inputBuffer[0] = command;
                for (int i = 0; i < 6; i++)
                    inputBuffer[i + 1] = args[i];

                long[] outBuffer = new long[6];
                int result = _pawnIo.ExecuteHr(IOCTL_SEND_SMU_COMMAND, inputBuffer, 7, outBuffer, 6, out uint returnSize);

                if (result == 0)
                {
                    int count = (int)Math.Min(6u, returnSize == 0 ? 6u : returnSize);
                    for (int i = 0; i < count; i++)
                        args[i] = (uint)outBuffer[i];
                }

                return result;
            }
        }

        /// <summary>
        /// Read the SMU Register.
        /// </summary>
        /// <returns>Reading status: true - success, false - failed.</returns>
        internal bool SmuReadRegNoLock(uint register, out uint value)
        {
            ThrowIfDisposed();

            try
            {
                long[] inputBuffer = new long[1];
                inputBuffer[0] = register;
                long[] outBuffer = new long[1];
                int result = _pawnIo.ExecuteHr(IOCTL_READ_SMU_REGISTER, inputBuffer, 1, outBuffer, 1, out uint returnSize);
                value = (uint)outBuffer[0];
                return result == 0;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SmuReadRegNoLock failed: " + ex.Message);
                value = 0;
                return false;
            }
        }

        /// <returns>False when the read failed or the PCI bus lock timed out; <paramref name="value"/> is then 0.</returns>
        public bool SmuReadReg(uint register, out uint value)
        {
            ThrowIfDisposed();

            value = 0;
            if (!Mutexes.WaitPciBus(DEFAULT_LOCK_TIMEOUT_MS))
                return false;

            try
            {
                return SmuReadRegNoLock(register, out value);
            }
            finally
            {
                Mutexes.ReleasePciBus();
            }
        }

        /// <summary>
        /// Write the SMU Register.
        /// </summary>
        /// <returns>Reading status: true - success, false - failed.</returns>
        internal bool SmuWriteRegNoLock(uint register, uint value)
        {
            ThrowIfDisposed();

            try
            {
                long[] inputBuffer = new long[2];
                inputBuffer[0] = register;
                inputBuffer[1] = value;
                long[] outBuffer = new long[0];
                int result = _pawnIo.ExecuteHr(IOCTL_WRITE_SMU_REGISTER, inputBuffer, 2, outBuffer, 0, out uint returnSize);
                return result == 0;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("SmuWriteRegNoLock failed: " + ex.Message);
                return false;
            }
        }

        /// <returns>False when the write failed or the PCI bus lock timed out.</returns>
        public bool SmuWriteReg(uint register, uint value)
        {
            ThrowIfDisposed();

            if (!Mutexes.WaitPciBus(DEFAULT_LOCK_TIMEOUT_MS))
                return false;

            try
            {
                return SmuWriteRegNoLock(register, value);
            }
            finally
            {
                Mutexes.ReleasePciBus();
            }
        }

        /// <summary>
        /// Gets the PM table structure definition for the current CPU.
        /// </summary>
        /// <returns>A dictionary mapping table indices to sensor definitions.</returns>
        public Dictionary<uint, SmuSensorDefinition> GetPmTableStructure()
        {
            ThrowIfDisposed();

            if (!IsPmTableLayoutDefined)
                return new Dictionary<uint, SmuSensorDefinition>();

            return new Dictionary<uint, SmuSensorDefinition>(SupportedPmTableVersions[_pmTableVersion]);
        }

        /// <summary>
        /// Reads the current PM table values.
        /// </summary>
        /// <returns>An array of float values representing the PM table contents.</returns>
        public float[] GetPmTable()
        {
            ThrowIfDisposed();

            if (!_isSupported)
                return new float[] { 0 };

            float[] table = null;

            // Retry mechanism for PM table reading
            for (int retriesLeft = 2; retriesLeft > 0; retriesLeft--)
            {
                try
                {
                    table = UpdateAndReadPmTable(out bool transferred);

                    // Without a confirmed transfer the DRAM copy is whatever was transferred last: not returned as
                    // the current table
                    if (!transferred)
                    {
                        Debug.WriteLine("GetPmTable: the SMU did not confirm the PM table transfer.");
                        table = null;
                        continue;
                    }

                    // Check if table is valid (not empty and first value is not zero)
                    if (table.Length > 0 && table[0] != 0)
                        return table;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("GetPmTable attempt failed: " + ex.Message);
                }
            }

            return table == null || table.Length == 0 ? new float[] { 0 } : table;
        }

        /// <summary>
        /// Gets the CPU code name from the SMU.
        /// </summary>
        /// <returns>The CPU code name as a int value.</returns>
        private int GetCodeName()
        {
            long[] input = new long[0];
            long[] output = new long[1];

            int status = _pawnIo.ExecuteHr(IOCTL_GET_CODE_NAME, input, 0, output, 1, out uint returnSize);
            if (status != 0 || returnSize == 0 || output.Length == 0)
            {
                Debug.WriteLine($"ioctl_get_code_name failed with status: 0x{status:X8}, output length: {output.Length}, returnSize: {returnSize}");
                return (int)CpuCodeName.Undefined;
            }
            return Convert.ToInt32(output[0] & 0xffffffff);
        }

        /// <summary>
        /// Resolves PM table information including version and base address.
        /// </summary>
        /// <param name="version">The PM table version.</param>
        /// <param name="baseAddress">The PM table base address.</param>
        private void ResolvePmTable(out uint version, out long baseAddress, int lockTimeoutMs)
        {
            using (new PciBusLock(lockTimeoutMs))
            {
                // ExecuteHr, not Execute: a failed call must not pass for "version 0, base address 0"
                long[] result = new long[2];
                int hr = _pawnIo.ExecuteHr(IOCTL_RESOLVE_PM_TABLE, new long[0], 0, result, 2, out uint returnSize);
                if (hr != 0 || returnSize == 0)
                    throw new CoreException(CoreStatus.PmTableResolveFailed,
                        $"The PM table could not be resolved (0x{hr:X8}, {returnSize} value(s) returned).", hr, returnSize);

                version = unchecked((uint)(result[0] & 0xffffffff));
                baseAddress = result[1];
            }
        }

        public long[] ReadPmTable(int size)
        {
            long[] outArray = _pawnIo.Execute(IOCTL_READ_PM_TABLE, new long[0], size);
            return outArray;
        }

        public void UpdatePmTable()
        {
            UpdatePmTable(DEFAULT_LOCK_TIMEOUT_MS);
        }

        /// <summary>
        /// Asks the SMU to transfer the PM table to DRAM. Only this step talks to the SMU mailbox,
        /// so only this step holds the PCI bus lock; reading the table back is a plain read of the
        /// mapped DRAM buffer (ioctl_read_pm_table) and needs no lock.
        /// Throws a <see cref="CoreException"/> with <see cref="CoreStatus.PciBusTimeout"/> if the lock cannot be taken in time.
        /// </summary>
        /// <returns>
        /// True when the module reported the transfer as done. False when it failed (SMU busy or rejected, module not
        /// loaded): the DRAM copy then still holds whatever was transferred last.
        /// </returns>
        internal bool UpdatePmTable(int lockTimeoutMs)
        {
            ThrowIfDisposed();

            using (new PciBusLock(lockTimeoutMs))
            {
                return UpdatePmTableNoLock();
            }
        }

        // The caller holds the PCI bus lock.
        private bool UpdatePmTableNoLock()
        {
            int hr = _pawnIo.ExecuteHr(IOCTL_UPDATE_PM_TABLE, new long[0], 0, new long[0], 0, out uint returnSize);
            if (hr != 0)
                Debug.WriteLine($"RyzenSmu: PM table transfer failed (0x{hr:X8}).");

            return hr == 0;
        }

        /// <summary>
        /// Triggers the SMU transfer and reads the table from DRAM, both under one hold of the PCI bus lock so that
        /// no other transfer can land between the two.
        /// </summary>
        /// <param name="transferred">
        /// False when the SMU did not confirm the transfer: the data read is then whatever was transferred last.
        /// </param>
        /// <exception cref="CoreException">The PCI bus lock could not be taken (<see cref="CoreStatus.PciBusTimeout"/>), or the
        /// table could not be read (<see cref="CoreStatus.PmTableReadFailed"/>).</exception>
        private long[] UpdateAndReadPmTableRaw(int longs, out bool transferred)
        {
            ThrowIfDisposed();

            transferred = false;
            if (longs <= 0)
                return new long[0];

            using (new PciBusLock(DEFAULT_LOCK_TIMEOUT_MS))
            {
                transferred = UpdatePmTableNoLock();

                long[] raw = new long[longs];
                int hr = _pawnIo.ExecuteHr(IOCTL_READ_PM_TABLE, new long[0], 0, raw, (uint)longs, out uint returnSize);
                if (hr != 0)
                    throw new CoreException(CoreStatus.PmTableReadFailed, $"The PM table could not be read (0x{hr:X8}).", hr);

                return raw;
            }
        }

        /// <summary>
        /// Copies as much of <paramref name="source"/> into <paramref name="destination"/> as both
        /// buffers allow, capped at <paramref name="requestedBytes"/>. Every length involved is
        /// either driver-reported or externally settable via <see cref="PmTableSize"/>, so the copy
        /// is clamped rather than trusted; an unclamped BlockCopy threw and was swallowed upstream,
        /// which is what made a short read look like an all-zero power table.
        /// </summary>
        internal static int CopyClamped(long[] source, float[] destination, uint requestedBytes)
        {
            if (source == null || destination == null)
                return 0;

            int available = Math.Min(source.Length * 8, destination.Length * 4);
            int bytes = (int)Math.Min(requestedBytes, (uint)available);

            if (bytes <= 0)
                return 0;

            Buffer.BlockCopy(source, 0, destination, 0, bytes);

            if (requestedBytes > (uint)available)
            {
                Debug.WriteLine(
                    $"PM table short read: wanted {requestedBytes} bytes, {available} available " +
                    $"(driver returned {source.Length} longs).");
            }

            return bytes;
        }

        /// <summary>
        /// Updates and reads the PM table from DRAM.
        /// </summary>
        /// <param name="transferred">False when the SMU did not confirm the transfer and the values may be stale.</param>
        /// <returns>An array of float values from the PM table.</returns>
        private float[] UpdateAndReadPmTable(out bool transferred)
        {
            uint tableBytes = _pmTableSize;
            float[] table = new float[(tableBytes + 3) / 4];

            long[] rawData = UpdateAndReadPmTableRaw((int)((tableBytes + 7) / 8), out transferred);
            CopyClamped(rawData, table, tableBytes);

            return table;
        }

        /// <summary>
        /// Generates a detailed report of the SMU status and PM table contents.
        /// </summary>
        /// <returns>A formatted string containing the SMU report.</returns>
        public string GetReport()
        {
            ThrowIfDisposed();

            StringBuilder report = new StringBuilder();

            report.AppendLine(ReportBuilder.Heading("Ryzen SMU"));
            report.AppendLine(new string('=', 50));
            report.AppendLine();
            report.AppendLine($"CPU Code Name: {_cpuCodeName}");
            report.AppendLine($"PM Table Version: 0x{_pmTableVersion:X8}");
            report.AppendLine($"CPU Supported: {_isSupported}");
            report.AppendLine($"PM Table Layout Defined: {IsPmTableLayoutDefined}");

            if (_isSupported)
            {
                report.AppendLine($"PM Table Size: 0x{_pmTableSize:X}");
                report.AppendLine($"PM Table Size (detected): 0x{_detectedPmTableSize:X}");
                report.AppendLine($"PM Table Base Address: 0x{_dramBaseAddress:X16}");
                report.AppendLine();

                AppendPmTableDump(report);
            }
            else
            {
                report.AppendLine();
                report.AppendLine(_initializationException != null
                    ? $"Initialization Error: {_initializationException.Message}"
                    : "Initialization Error: Unknown error");
            }

            return report.ToString();
        }

        /// <summary>
        /// Appends PM table dump information to the report.
        /// </summary>
        /// <param name="report">The StringBuilder to append to.</param>
        private void AppendPmTableDump(StringBuilder report)
        {
            report.AppendLine("PM Table Dump:");
            report.AppendLine("  Index  Offset   Value      Sensor");
            report.AppendLine(new string('-', 60));

            try
            {
                float[] pmValues = UpdateAndReadPmTable(out bool transferred);
                if (!transferred)
                    report.AppendLine("  (the SMU did not confirm the table transfer, the values below may be stale)");

                Dictionary<uint, SmuSensorDefinition> sensorMap = GetPmTableStructure();

                for (int i = 0; i < pmValues.Length; i++)
                {
                    uint index = (uint)i;
                    string sensorInfo = sensorMap.ContainsKey(index)
                        ? $"{sensorMap[index].Name} ({sensorMap[index].Type})"
                        : "Unknown";

                    report.AppendFormat("  {0,5}  0x{1:X3}   {2,8:F2}   {3}\n",
                        i, i * 4, pmValues[i], sensorInfo);
                }
            }
            catch (Exception ex)
            {
                report.AppendFormat("  Error reading PM table: {0}\n", ex.Message);
            }
        }

        /// <summary>
        /// Throws an ObjectDisposedException if the object has been disposed.
        /// </summary>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RyzenSmu));
        }

        #region PM Table Size Configuration Methods

        /// <summary>
        /// Configures the PM table size based on the CPU code name and PM table version.
        /// </summary>
        private void ConfigurePmTableSize()
        {
            switch (_cpuCodeName)
            {
                case CpuCodeName.Matisse:
                    ConfigureMatissePmTableSize();
                    break;

                case CpuCodeName.Vermeer:
                    ConfigureVermeerPmTableSize();
                    break;

                case CpuCodeName.Renoir:
                case CpuCodeName.Rembrandt:
                    ConfigureRenoirPmTableSize();
                    break;

                case CpuCodeName.Cezanne:
                    ConfigureCezannePmTableSize();
                    break;

                case CpuCodeName.Carrizo:
                case CpuCodeName.BristolRidge:
                case CpuCodeName.StoneyRidge:
                    ConfigureCarrizoPmTableSize();
                    break;

                case CpuCodeName.Picasso:
                case CpuCodeName.RavenRidge:
                case CpuCodeName.RavenRidge2:
                    ConfigureRavenRidgePmTableSize();
                    break;

                case CpuCodeName.Raphael:
                case CpuCodeName.GraniteRidge:
                    ConfigureRaphaelPmTableSize();
                    break;

                // TODO: Implement all codenames and known table sizes; add fallback
                // Temporary use big enough default table size
                // The actual table refresh does not care about the size and the handling of supported codenames are done in the driver module
                default:
                    _pmTableSize = 0x994; // Default size for unsupported CPUs
                    break;
                    //throw new NotSupportedException($"CPU code name {_cpuCodeName} is not supported");
            }

            _detectedPmTableSize = _pmTableSize;
        }

        private void ConfigureMatissePmTableSize()
        {
            switch (_pmTableVersion)
            {
                case 0x240902: _pmTableSize = 0x514; break;
                case 0x240903: _pmTableSize = 0x518; break;
                case 0x240802: _pmTableSize = 0x7E0; break;
                case 0x240803: _pmTableSize = 0x7E4; break;
                default: _pmTableSize = 0x994; break;
            }
        }

        private void ConfigureVermeerPmTableSize()
        {
            switch (_pmTableVersion)
            {
                case 0x2D0903: _pmTableSize = 0x594; break;
                case 0x380904: _pmTableSize = 0x5A4; break;
                case 0x380905: _pmTableSize = 0x5D0; break;
                case 0x2D0803: _pmTableSize = 0x894; break;
                case 0x380804: _pmTableSize = 0x8A4; break;
                case 0x380805: _pmTableSize = 0x8F0; break;
                default: _pmTableSize = 0x994; break;
            }
        }

        private void ConfigureRenoirPmTableSize()
        {
            switch (_pmTableVersion)
            {
                case 0x370000: _pmTableSize = 0x794; break;
                case 0x370001: _pmTableSize = 0x884; break;
                case 0x370002:
                case 0x370003: _pmTableSize = 0x88C; break;
                case 0x370004: _pmTableSize = 0x8AC; break;
                case 0x370005: _pmTableSize = 0x8C8; break;
                case 0x450005: _pmTableSize = 0xAA4; break;
                default: _pmTableSize = 0x994; break;
            }
        }

        private void ConfigureCezannePmTableSize()
        {
            switch (_pmTableVersion)
            {
                case 0x400005: _pmTableSize = 0x944; break;
                default: _pmTableSize = 0x994; break;
            }
        }

        private void ConfigureRavenRidgePmTableSize()
        {
            uint pmTableSizeAlt = 0xA4;
            _pmTableSizeAlt = pmTableSizeAlt;
            _pmTableSize = 0x608 + pmTableSizeAlt;
        }

        private void ConfigureCarrizoPmTableSize()
        {
            _pmTableSize = 180 * 4;
        }

        private void ConfigureRaphaelPmTableSize()
        {
            switch (_pmTableVersion)
            {
                case 0x00540004: _pmTableSize = 0x948; break;
                case 0x00540104: _pmTableSize = 0x950; break;
                case 0x00620205: _pmTableSize = 0x994; break;
                default: _pmTableSize = 0x994; break;
            }
        }

        #endregion

        #region IDisposable Implementation

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the unmanaged resources used by the RyzenSmu and optionally releases the managed resources.
        /// </summary>
        /// <param name="disposing">true to release both managed and unmanaged resources; false to release only unmanaged resources.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
                return;

            lock (_disposeLock)
            {
                if (_disposed)
                    return;

                if (disposing)
                {
                    _pawnIo?.Close();
                }

                _disposed = true;
            }
        }

        /// <summary>
        /// Finalizer for RyzenSmu class.
        /// </summary>
        //~RyzenSmu()
        //{
        //    Dispose(false);
        //}

        #endregion
    }

    #region Supporting Types

    /// <summary>
    /// Represents a sensor definition in the PM table.
    /// </summary>
    public readonly struct SmuSensorDefinition
    {
        /// <summary>
        /// The name of the sensor.
        /// </summary>
        public string Name
        {
            get;
        }

        /// <summary>
        /// The type of sensor measurement.
        /// </summary>
        public SensorType Type
        {
            get;
        }

        /// <summary>
        /// The scale factor to apply to the raw sensor value.
        /// </summary>
        public float Scale
        {
            get;
        }

        /// <summary>
        /// Initializes a new instance of the SmuSensorDefinition struct.
        /// </summary>
        /// <param name="name">The sensor name.</param>
        /// <param name="type">The sensor type.</param>
        /// <param name="scale">The scale factor.</param>
        public SmuSensorDefinition(string name, SensorType type, float scale)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Type = type;
            Scale = scale;
        }
    }

    /// <summary>
    /// Defines the types of sensors available.
    /// </summary>
    public enum SensorType
    {
        /// <summary>Voltage measurement in volts (V)</summary>
        Voltage,
        /// <summary>Current measurement in amperes (A)</summary>
        Current,
        /// <summary>Power measurement in watts (W)</summary>
        Power,
        /// <summary>Clock frequency in MHz</summary>
        Clock,
        /// <summary>Temperature in degrees Celsius (°C)</summary>
        Temperature,
        /// <summary>Load percentage (%)</summary>
        Load,
        /// <summary>Frequency in Hz</summary>
        Frequency,
        /// <summary>Fan speed in RPM</summary>
        Fan,
        /// <summary>Flow rate in L/h</summary>
        Flow,
        /// <summary>Control percentage (%)</summary>
        Control,
        /// <summary>Level percentage (%)</summary>
        Level,
        /// <summary>Unitless factor (1)</summary>
        Factor,
        /// <summary>Data in GB (2^30 Bytes)</summary>
        Data,
        /// <summary>Small data in MB (2^20 Bytes)</summary>
        SmallData,
        /// <summary>Throughput in B/s</summary>
        Throughput,
        /// <summary>Time span in seconds</summary>
        TimeSpan,
        /// <summary>Timing in nanoseconds (ns)</summary>
        Timing,
        /// <summary>Energy in milliwatt-hours (mWh)</summary>
        Energy,
        /// <summary>Noise in dBA</summary>
        Noise,
        /// <summary>Conductivity in µS/cm</summary>
        Conductivity,
        /// <summary>Humidity percentage (%)</summary>
        Humidity
    }

    /// <summary>
    /// Defines the CPU code names for different AMD processor families.
    /// This enum should match the enum in RyzenSmu PawnIO module.
    /// https://github.com/namazso/PawnIO.Modules/blob/main/RyzenSMU.p#L22
    /// </summary>
    public enum CpuCodeName
    {
        Undefined = -1,
        Colfax,
        Renoir,
        Picasso,
        Matisse,
        Threadripper,
        CastlePeak,
        RavenRidge,
        RavenRidge2,
        SummitRidge,
        PinnacleRidge,
        Rembrandt,
        Vermeer,
        Vangogh,
        Cezanne,
        Milan,
        Dali,
        Raphael,
        GraniteRidge,
        Naples,
        FireFlight,
        Rome,
        Chagall,
        Lucienne,
        Phoenix,
        Phoenix2,
        Mendocino,
        Genoa,
        StormPeak,
        DragonRange,
        Mero,
        HawkPoint,
        StrixPoint,
        StrixHalo,
        KrackanPoint,
        KrackanPoint2,
        Turin,
        TurinD,
        Bergamo,
        ShimadaPeak,
        Carrizo,
        BristolRidge,
        StoneyRidge,
    }

    #endregion
}
