using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace ZenStates.Core.Drivers
{
    /// <summary>Why the InpOut I/O driver is not usable. The first entries are definite, the last ones are circumstantial.</summary>
    public enum IODriverFailureReason
    {
        /// <summary>No failure found, or the cause could not be determined.</summary>
        Unknown = 0,
        NotAdministrator,
        DllMissing,
        DllBlockedByAntivirus,
        DllBlockedByPolicy,
        DllBadImage,
        DllDependencyMissing,
        DllLoadFailed,
        ServiceStopPending,
        ServiceMarkedForDeletion,
        ServiceDisabled,
        DriverFileMissing,
        DriverBlockedByWindows,
        DriverSignatureRejected,
        DriverStartFailed,
        /// <summary>The service is stopped and its start type is not on-demand, which the InpOut driver is installed with.</summary>
        ServiceConfigChanged,
        DeviceAccessDenied,
        AntiCheatActive,
        /// <summary>The service was stopped and could be started again by the diagnostics. Restart the application.</summary>
        Recovered
    }

    /// <summary>The result of <see cref="IODriverDiagnostics.Diagnose"/>.</summary>
    public sealed class IODriverDiagnosis
    {
        public IODriverFailureReason Reason { get; internal set; }

        /// <summary>One line: what is wrong.</summary>
        public string Headline { get; internal set; }

        /// <summary>What to do about it. Empty when there is nothing specific to suggest.</summary>
        public string Fix { get; internal set; }

        /// <summary>The Win32 error behind the reason, 0 when there is none.</summary>
        public int Win32Error { get; internal set; }

        /// <summary><see cref="Headline"/> as a code, for a translated text (see <see cref="IODriverMessage"/>).</summary>
        public IODriverMessage HeadlineCode { get; internal set; }

        /// <summary>The values that go with <see cref="HeadlineCode"/>; never null.</summary>
        public object[] HeadlineArgs { get; internal set; } = new object[0];

        /// <summary><see cref="Fix"/> as a code, <see cref="IODriverMessage.None"/> when there is no fix.</summary>
        public IODriverMessage FixCode { get; internal set; }

        /// <summary>The values that go with <see cref="FixCode"/>; never null.</summary>
        public object[] FixArgs { get; internal set; } = new object[0];

        /// <summary>What was found while checking, one fact per entry.</summary>
        public List<string> Details { get; } = new List<string>();

        /// <summary>Headline, suggested fix and the details as one text for a message box or a log.</summary>
        public string ToMessage(bool includeDetails = true)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(Headline);
            if (!string.IsNullOrEmpty(Fix))
                sb.Append("\n\n").Append(Fix);
            if (includeDetails && Details.Count > 0)
            {
                sb.Append("\n\nDetails:");
                foreach (string line in Details)
                    sb.Append("\n- ").Append(line);
            }
            return sb.ToString();
        }

        public override string ToString() => ToMessage();
    }

    /// <summary>Returns the name of a process that has the driver open, or null. (Func is not available on .NET 2.0.)</summary>
    public delegate string DriverUserLookup();

    /// <summary>
    /// Works out why the InpOut driver (inpoutx64.dll and the inpoutx64 kernel service it installs) is not usable.
    /// Reads the service state and the Win32 errors Windows gives for it, and looks at the settings that make
    /// Windows refuse such a driver. The checks only read, except one: a stopped service is started once to get
    /// the exact error from Windows.
    /// </summary>
    public static class IODriverDiagnostics
    {
        // The service and device name the 64-bit InpOut driver registers.
        private const string ServiceName = "inpoutx64";
        private const string DeviceName = @"\\.\inpoutx64";

        /// <summary>What is lost without the driver, for the messages. AOD values and the FCH clock registers (BCLK) need it.</summary>
        public const string FeatureLossText = "the memory impedance values (ProcODT, RTT, drive strengths) and BCLK detection are not available";

        /// <summary><see cref="FeatureLossText"/> as flags, for a translated text.</summary>
        public const IODriverFeature LostFeatures = IODriverFeature.MemoryImpedance | IODriverFeature.BclkDetection;

        // Shipped in the ZenTimings folder: removes the driver and its service.
        private const string RemoveScriptHint =
            "run uninstall_inpoutx64_driver.bat from the ZenTimings folder as administrator to remove the driver service";

        // Removing the service on a PC managed by an organization would go around the administrator's settings.
        private static string RemoveAdvice()
        {
            string how;
            return IsManagedDevice(out how)
                ? "contact your IT administrator (this PC looks managed by an organization) instead of removing the service yourself"
                : RemoveScriptHint;
        }

        // The disabled service (Start=4). Windows or an administrator can set it on purpose: it is the way to switch a
        // driver off from the registry, for example as a temporary mitigation on managed PCs.
        private static void FailDisabled(IODriverDiagnosis d, int error)
        {
            string how;
            bool managed = IsManagedDevice(out how);
            if (managed)
                d.Details.Add("This PC looks managed by an organization (" + how + ").");

            string headline = "The InpOut driver service is disabled (its start type is set to 4), so Windows will not load it. " +
                              "This is probably deliberate: a Windows or Microsoft security mitigation for this driver, a security tool " +
                              "or an administrator can switch drivers off this way.";
            // The line about what is lost without the driver is added by the application (see FeatureLossText).
            string fix = managed
                ? "Contact your IT administrator before changing it: it was most likely disabled on purpose, and re-enabling or removing it " +
                  "would go around your organization's settings."
                : "If you did not disable it yourself, a Windows update or a security tool probably did, because of known security problems with this driver. Keeping it disabled is the safe choice, and ZenTimings works without it, with limited functionality. If you still choose to use it, the service can be reset by running uninstall_inpoutx64_driver.bat from the ZenTimings folder as administrator, or by turning on \"Uninstall inpoutx64 driver on close\" in Options and closing ZenTimings (it asks before removing a disabled service). ZenTimings installs the driver again the next time it starts. This undoes the protection, so consider it only if you trust the driver.";
            Fail(d, IODriverFailureReason.ServiceDisabled, error,
                new IODriverText(IODriverMessage.ServiceDisabled, headline),
                new IODriverText(managed ? IODriverMessage.FixServiceDisabledManaged : IODriverMessage.FixServiceDisabled, fix));
        }

        private static bool? _managedDevice;
        private static string _managedHow = string.Empty;

        // Domain joined, or enrolled in device management (MDM). A heuristic: it only picks the wording of the advice.
        private static bool IsManagedDevice(out string how)
        {
            if (_managedDevice == null)
            {
                bool managed = false;
                string found = string.Empty;
                try
                {
                    IntPtr name;
                    int status;
                    if (NativeMethods.NetGetJoinInformation(null, out name, out status) == 0)
                    {
                        if (name != IntPtr.Zero)
                            NativeMethods.NetApiBufferFree(name);
                        if (status == 3) // NetSetupDomainName
                        {
                            managed = true;
                            found = "joined to a domain";
                        }
                    }
                }
                catch
                {
                    // ignored
                }

                if (!managed)
                {
                    try
                    {
                        using (RegistryKey enrollments = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Enrollments", false))
                        {
                            if (enrollments != null)
                            {
                                foreach (string sub in enrollments.GetSubKeyNames())
                                {
                                    using (RegistryKey key = enrollments.OpenSubKey(sub, false))
                                    {
                                        string provider = key == null ? null : key.GetValue("ProviderID") as string;
                                        if (!string.IsNullOrEmpty(provider))
                                        {
                                            managed = true;
                                            found = "enrolled in device management: " + provider;
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                        // ignored
                    }
                }

                _managedHow = found;
                _managedDevice = managed;
            }

            how = _managedHow;
            return _managedDevice.Value;
        }

        // Anti-cheat services and drivers that are known to block or strip access to third-party kernel drivers.
        private static readonly string[] AntiCheatServices =
        {
            "EasyAntiCheat", "EasyAntiCheat_EOS", "EasyAntiCheatSys", "BEService", "BEDaisy", "vgc", "vgk",
            "FACEIT", "ESEADriver2", "xhunter1", "npggsvc", "atvi-randgrid_sr", "PnkBstrA", "mhyprot2", "mhyprot3"
        };

        /// <summary>
        /// Set by the application: returns the name of a process that has the driver's device open, or null.
        /// Used to say which program keeps a stopping or deleted service from finishing.
        /// </summary>
        public static DriverUserLookup FindDriverUser { get; set; }

        private static string LookupDriverUser()
        {
            try
            {
                DriverUserLookup lookup = FindDriverUser;
                return lookup == null ? null : lookup();
            }
            catch
            {
                return null;
            }
        }

        // The text for a service that Windows can't finish stopping or deleting until the programs using it close.
        private static IODriverText WaitForUsersFix(IODriverDiagnosis d)
        {
            string how;
            bool managed = IsManagedDevice(out how);
            string user = LookupDriverUser();
            if (!string.IsNullOrEmpty(user))
            {
                d.Details.Add($"Process with the driver open: {user}");
                return new IODriverText(managed ? IODriverMessage.FixWaitForDriverUserManaged : IODriverMessage.FixWaitForDriverUser,
                       $"Close {user}: it has the driver open. The service recovers on its own once every program using it has closed; " +
                       "then start ZenTimings again. Restarting the computer also clears it, but it is not required. " +
                       "If it stays stuck after they have closed, " + RemoveAdvice() + ".", user);
            }

            return new IODriverText(managed ? IODriverMessage.FixWaitForDriverUsersManaged : IODriverMessage.FixWaitForDriverUsers,
                   "Close the programs that use I/O drivers (HWiNFO, other hardware monitors, other ZenTimings windows, game anti-cheat). " +
                   "The service recovers on its own once they have closed; then start ZenTimings again. " +
                   "Restarting the computer also clears it, but it is not required. " +
                   "If it stays stuck after they have closed, " + RemoveAdvice() + ".");
        }

        public static IODriverDiagnosis Diagnose()
        {
            IODriverDiagnosis d = new IODriverDiagnosis();
            try
            {
                Run(d);
            }
            catch (Exception ex)
            {
                // The diagnostics must never turn one error into another.
                d.Details.Add($"The check itself failed ({ex.GetType().Name}): {ex.Message}");
            }

            if (string.IsNullOrEmpty(d.Headline))
            {
                Fail(d, IODriverFailureReason.Unknown, d.Win32Error,
                    new IODriverText(IODriverMessage.NotDetermined,
                        "The I/O driver is not loaded, and the exact reason could not be determined."),
                    new IODriverText(IODriverMessage.FixNotDetermined,
                        "Another tool that uses an I/O driver (HWiNFO, OpenHardwareMonitor, game anti-cheat) or a Windows security feature may be interfering. Closing such tools, restarting the computer and running ZenTimings as administrator may help."));
            }

            return d;
        }

        private static void Run(IODriverDiagnosis d)
        {
            bool is64 = Utils.Is64BitProcess;
            string fileName = is64 ? "inpoutx64.dll" : "WinIo32.dll";
            string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? string.Empty;
            string dllPath = Path.Combine(baseDir, fileName);

            // 1. Rights. The driver can only be installed and opened by an administrator.
            bool admin = IsAdministrator();
            if (!admin)
            {
                Fail(d, IODriverFailureReason.NotAdministrator, 0,
                    new IODriverText(IODriverMessage.NotAdministrator, "ZenTimings is not running as administrator, so the I/O driver can't be installed or opened."),
                    new IODriverText(IODriverMessage.FixRunAsAdministrator, "Close ZenTimings and start it again with \"Run as administrator\"."));
                return;
            }

            // 2. The library next to the executable.
            if (!File.Exists(dllPath))
            {
                Fail(d, IODriverFailureReason.DllMissing, 2,
                    new IODriverText(IODriverMessage.DllMissing, $"{fileName} was not found in the ZenTimings folder.", fileName),
                    new IODriverText(IODriverMessage.FixDllMissing, "Reinstalling or re-extracting ZenTimings restores the file. If it keeps disappearing, your antivirus is probably deleting it. If you trust ZenTimings, restoring the file and adding its folder to the antivirus exclusions is possible, but optional, and it lowers protection for that folder."));
                d.Details.Add($"Expected at: {dllPath}");
                return;
            }

            // 3. Whether Windows lets the library load at all.
            int dllError = TryLoadLibrary(dllPath);
            if (dllError != 0)
            {
                d.Details.Add($"Loading {fileName} failed: {Describe(dllError)}");
                DiagnoseDllError(d, fileName, dllError);
                return;
            }

            if (!is64)
            {
                // The 32-bit library registers a service of its own that is not checked here.
                d.Details.Add("32-bit process: the driver service is not checked.");
                return;
            }

            // 4. The kernel service.
            DiagnoseService(d);

            // 5. Settings that make Windows refuse such drivers, and anti-cheat software.
            AddWindowsPolicyDetails(d);
            List<string> antiCheat = FindAntiCheat();
            if (antiCheat.Count > 0)
            {
                string names = string.Join(", ", antiCheat.ToArray());
                d.Details.Add($"Anti-cheat software is running: {names}");
                if (d.Reason == IODriverFailureReason.Unknown || d.Reason == IODriverFailureReason.DeviceAccessDenied)
                {
                    Fail(d, IODriverFailureReason.AntiCheatActive, d.Win32Error,
                        new IODriverText(IODriverMessage.AntiCheatActive, "An anti-cheat driver is running and is probably blocking the I/O driver: " + names + ".", names),
                        new IODriverText(IODriverMessage.FixAntiCheatActive, "Close the game and its anti-cheat (or stop its service), then restart ZenTimings. " +
                        "Some anti-cheats stay active until the computer is restarted."));
                }
            }
        }

        private static void DiagnoseDllError(IODriverDiagnosis d, string fileName, int error)
        {
            switch (error)
            {
                case 225: // ERROR_VIRUS_INFECTED
                case 226: // ERROR_VIRUS_DELETED
                    Fail(d, IODriverFailureReason.DllBlockedByAntivirus, error,
                        new IODriverText(IODriverMessage.DllBlockedByAntivirus, $"Your antivirus blocked {fileName}.", fileName),
                        new IODriverText(IODriverMessage.FixDllBlockedByAntivirus, "Your antivirus may consider the file a threat. ZenTimings works without the driver, with limited functionality. If you trust ZenTimings, restoring the file from quarantine and adding its folder to the antivirus exclusions is possible, but optional, and it lowers protection for that folder."));
                    break;
                case 1260: // ERROR_ACCESS_DISABLED_BY_POLICY
                case 1261: // ERROR_ACCESS_DISABLED_NO_SAFER_UI_BY_POLICY
                    Fail(d, IODriverFailureReason.DllBlockedByPolicy, error,
                        new IODriverText(IODriverMessage.DllBlockedByPolicy, $"Windows blocked {fileName} by policy (Smart App Control, AppLocker or a Group Policy).", fileName),
                        new IODriverText(IODriverMessage.FixDllBlockedByPolicy, "Smart App Control or a policy is blocking the file. This protection is there for your safety, and ZenTimings works without the driver, with limited functionality. Allowing the file anyway is your decision; it lowers protection for the whole system and is not worth it just for ZenTimings."));
                    break;
                case 193: // ERROR_BAD_EXE_FORMAT
                case 216: // ERROR_EXE_MACHINE_TYPE_MISMATCH
                    Fail(d, IODriverFailureReason.DllBadImage, error,
                        new IODriverText(IODriverMessage.DllBadImage, $"{fileName} is damaged or is not built for this version of Windows.", fileName),
                        new IODriverText(IODriverMessage.FixDllBadImage, "Re-download ZenTimings and replace the whole folder."));
                    break;
                case 126: // ERROR_MOD_NOT_FOUND
                case 127: // ERROR_PROC_NOT_FOUND
                    Fail(d, IODriverFailureReason.DllDependencyMissing, error,
                        new IODriverText(IODriverMessage.DllDependencyMissing, $"{fileName} could not be loaded because a library it needs is missing.", fileName),
                        new IODriverText(IODriverMessage.FixDllDependencyMissing, "Install the latest Microsoft Visual C++ Redistributable (x64) and make sure the ZenTimings folder was extracted completely."));
                    break;
                default:
                    Fail(d, IODriverFailureReason.DllLoadFailed, error,
                        new IODriverText(IODriverMessage.DllLoadFailed, $"{fileName} could not be loaded: {Describe(error)}.", fileName, error),
                        new IODriverText(IODriverMessage.FixDllLoadFailed, "Re-download ZenTimings, extract it to a folder of its own and start it as administrator."));
                    break;
            }
        }

        private static void DiagnoseService(IODriverDiagnosis d)
        {
            IntPtr scm = NativeMethods.OpenSCManager(null, null, NativeMethods.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                d.Details.Add($"Service manager: {Describe(Marshal.GetLastWin32Error())}");
                return;
            }

            try
            {
                IntPtr svc = NativeMethods.OpenService(scm, ServiceName,
                    NativeMethods.SERVICE_QUERY_STATUS | NativeMethods.SERVICE_QUERY_CONFIG | NativeMethods.SERVICE_START);
                if (svc == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 1060) // ERROR_SERVICE_DOES_NOT_EXIST
                    {
                        d.Details.Add($"Service \"{ServiceName}\" does not exist.");
                        ProbeDevice(d);
                        // inpoutx64.dll creates the service when it loads. If that does not happen, Windows or a
                        // security product refused it; the exact error is not available from outside the DLL.
                        Fail(d, IODriverFailureReason.DriverStartFailed, 0,
                            new IODriverText(IODriverMessage.ServiceNotCreated, "The InpOut driver service was not created. Another application may have removed it, " +
                            "or Windows or a security product refused to install the driver."),
                            new IODriverText(IODriverMessage.FixServiceNotCreated, "Possible reasons are an anti-cheat driver running on this PC, Memory Integrity, or the Microsoft Vulnerable Driver Blocklist (the details show which of these are active). Restarting the computer and starting ZenTimings as administrator may also help."));
                    }
                    else
                    {
                        d.Details.Add($"Opening service \"{ServiceName}\": {Describe(error)}");
                        if (error == 5)
                        {
                            Fail(d, IODriverFailureReason.DeviceAccessDenied, error,
                                new IODriverText(IODriverMessage.ServiceAccessDenied, "Access to the InpOut driver service was denied, although ZenTimings runs as administrator. " +
                                "A security product or anti-cheat is probably protecting it."),
                                new IODriverText(IODriverMessage.FixServiceAccessDenied, "A security product or an anti-cheat is probably protecting the service. Closing the game or its anti-cheat and restarting the computer may help. Turning off security software is not needed: ZenTimings works without the driver, with limited functionality."));
                        }
                    }
                    return;
                }

                try
                {
                    InspectService(d, svc);
                }
                finally
                {
                    NativeMethods.CloseServiceHandle(svc);
                }
            }
            finally
            {
                NativeMethods.CloseServiceHandle(scm);
            }
        }

        private static void InspectService(IODriverDiagnosis d, IntPtr svc)
        {
            // Start type and the driver file.
            uint startType = uint.MaxValue;
            string imagePath = null;
            IntPtr buffer = Marshal.AllocHGlobal(8192);
            try
            {
                uint needed;
                if (NativeMethods.QueryServiceConfig(svc, buffer, 8192, out needed))
                {
                    // QUERY_SERVICE_CONFIG is read field by field: dwServiceType, dwStartType and dwErrorControl,
                    // then lpBinaryPathName, aligned to the pointer size. No marshalling, which keeps it AOT-safe.
                    startType = (uint)Marshal.ReadInt32(buffer, 4);
                    IntPtr pathPtr = Marshal.ReadIntPtr(buffer, IntPtr.Size == 8 ? 16 : 12);
                    imagePath = pathPtr == IntPtr.Zero ? null : Marshal.PtrToStringUni(pathPtr);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            if (startType != uint.MaxValue)
                d.Details.Add($"Service start type: {StartTypeName(startType)}");

            string imageFile = ResolveImagePath(imagePath);
            if (imageFile != null)
            {
                bool exists = File.Exists(imageFile);
                d.Details.Add($"Driver file: {imageFile} ({(exists ? "present" : "missing")})");
                if (!exists)
                {
                    Fail(d, IODriverFailureReason.DriverFileMissing, 2,
                        new IODriverText(IODriverMessage.DriverFileDeleted, "The InpOut driver file is missing: it was deleted, probably by an antivirus."),
                        new IODriverText(IODriverMessage.FixDriverFileDeleted, "Restarting ZenTimings extracts the driver again. If the file is deleted again, your antivirus is probably the cause. If you trust ZenTimings, restoring it from quarantine and adding the ZenTimings folder to the antivirus exclusions is possible, but optional, and it lowers protection for that folder."));
                }
            }

            // Current state.
            uint currentState;
            uint exitCode;
            if (!QueryState(svc, out currentState, out exitCode))
            {
                d.Details.Add($"Querying the service: {Describe(Marshal.GetLastWin32Error())}");
                return;
            }

            d.Details.Add($"Service state: {StateName(currentState)}" +
                          (exitCode != 0 ? $", last exit code {Describe((int)exitCode)}" : string.Empty));

            if (d.Reason == IODriverFailureReason.DriverFileMissing)
                return;

            if (startType == 4) // SERVICE_DISABLED
            {
                FailDisabled(d, 1058);
                return;
            }

            switch (currentState)
            {
                case 3: // SERVICE_STOP_PENDING
                    Fail(d, IODriverFailureReason.ServiceStopPending, 0,
                        new IODriverText(IODriverMessage.ServiceStopPending, "The InpOut driver service is in the \"stopping\" state, so it can't be used right now. " +
                        "Windows can't finish stopping it while a program still has the driver open, " +
                        "for example after another application tried to remove it."),
                        WaitForUsersFix(d));
                    ProbeDevice(d);
                    break;

                case 1: // SERVICE_STOPPED
                    ProbeStart(d, svc);
                    // The driver is installed on demand. Another start type on a stopped service, with a start that
                    // fails (or is denied), means the service configuration was changed.
                    string how;
                    if (startType != uint.MaxValue && startType != 3 &&
                        (d.Reason == IODriverFailureReason.DriverStartFailed ||
                         d.Reason == IODriverFailureReason.DeviceAccessDenied ||
                         d.Reason == IODriverFailureReason.Unknown))
                    {
                        Fail(d, IODriverFailureReason.ServiceConfigChanged, d.Win32Error,
                            new IODriverText(IODriverMessage.ServiceConfigChanged, $"The InpOut driver service is stopped and can't be started: its start type is \"{StartTypeName(startType)}\", " +
                            "but the driver is installed as on-demand. Another program or a tweak changed the service settings.", (IODriverStartType)startType),
                            new IODriverText(IsManagedDevice(out how) ? IODriverMessage.FixServiceConfigChangedManaged : IODriverMessage.FixServiceConfigChanged, "Set it back with \"sc config inpoutx64 start= demand\" in an administrator command prompt, then start ZenTimings again. " +
                            "If that is refused, " + RemoveAdvice() + "."));
                    }
                    break;

                case 4: // SERVICE_RUNNING: the service is fine but the device could not be opened
                    bool deviceOpens = ProbeDevice(d);
                    if (d.Reason == IODriverFailureReason.Unknown)
                    {
                        if (deviceOpens)
                        {
                            // The state is read now, after the failure. The service can have been started (by a program or
                            // by hand) after ZenTimings tried to open it, and ZenTimings keeps the failed result until restart.
                            Fail(d, IODriverFailureReason.Unknown, 0,
                                new IODriverText(IODriverMessage.RunningButNotAvailableAtStart, "The InpOut driver is running and can be opened now, but it was not available when ZenTimings started. " +
                                "It was most likely stopped or blocked at that moment and started afterwards."),
                                new IODriverText(IODriverMessage.FixRunningButNotAvailableAtStart, "Restart ZenTimings. If this keeps happening, check the service start type (see details) and what else starts or stops the driver."));
                        }
                        else
                        {
                            Fail(d, IODriverFailureReason.Unknown, 0,
                                new IODriverText(IODriverMessage.RunningButNotResponding, "The InpOut driver service is running but ZenTimings could not talk to it."),
                                new IODriverText(IODriverMessage.FixRunningButNotResponding, "Another application may hold the driver in an exclusive state, or it may be marked for deletion. " +
                                "Close other hardware monitoring tools; restarting the computer also clears it, but is not required."));
                        }
                    }
                    break;
            }
        }

        // The service is stopped: ask Windows to start it once. This is the only way to get the real error.
        private static void ProbeStart(IODriverDiagnosis d, IntPtr svc)
        {
            if (NativeMethods.StartService(svc, 0, IntPtr.Zero))
            {
                d.Details.Add("Starting the service by hand worked.");
                Fail(d, IODriverFailureReason.Recovered, 0,
                    new IODriverText(IODriverMessage.Recovered, "The InpOut driver service was stopped. It could be started now."),
                    new IODriverText(IODriverMessage.FixRecovered, "Restart ZenTimings to use it."));
                return;
            }

            int error = Marshal.GetLastWin32Error();
            d.Details.Add($"Starting the service: {Describe(error)}");

            switch (error)
            {
                case 1056: // ERROR_SERVICE_ALREADY_RUNNING
                    return;

                case 1072: // ERROR_SERVICE_MARKED_FOR_DELETE
                    Fail(d, IODriverFailureReason.ServiceMarkedForDeletion, error,
                        new IODriverText(IODriverMessage.ServiceMarkedForDeletion, "The InpOut driver service is marked for deletion, so it can't be started. " +
                        "Another application removed it while a program still had the driver open."),
                        WaitForUsersFix(d));
                    break;

                case 1058: // ERROR_SERVICE_DISABLED
                    FailDisabled(d, error);
                    break;

                case 1275: // ERROR_DRIVER_BLOCKED
                    Fail(d, IODriverFailureReason.DriverBlockedByWindows, error,
                        DescribeBlock(),
                        new IODriverText(IODriverMessage.FixDriverBlocked,
                        "This is Windows security working as intended, and keeping it on is the safe choice. ZenTimings works without this driver, with limited functionality. Memory Integrity and the Microsoft Vulnerable Driver Blocklist can be turned off by those who choose to, but that lowers protection for the whole system, and it is not worth it just for ZenTimings."));
                    break;

                case 577: // ERROR_INVALID_IMAGE_HASH
                    Fail(d, IODriverFailureReason.DriverSignatureRejected, error,
                        new IODriverText(IODriverMessage.DriverSignatureRejected, "Windows rejected the signature of the InpOut driver file (it is unsigned, tampered with, or its signing certificate is no longer accepted)."),
                        new IODriverText(IODriverMessage.FixDriverSignatureRejected, "Re-download ZenTimings to get an unmodified driver. If the problem persists, Smart App Control or Memory Integrity may be blocking it (see details)."));
                    break;

                case 2:   // ERROR_FILE_NOT_FOUND
                case 3:   // ERROR_PATH_NOT_FOUND
                    Fail(d, IODriverFailureReason.DriverFileMissing, error,
                        new IODriverText(IODriverMessage.DriverFileNotFound, "The InpOut driver file the service points to was not found."),
                        new IODriverText(IODriverMessage.FixDriverFileNotFound, "Restart ZenTimings so the driver is extracted again. If the file vanishes, an antivirus is probably deleting it."));
                    break;

                case 5:   // ERROR_ACCESS_DENIED
                    Fail(d, IODriverFailureReason.DeviceAccessDenied, error,
                        new IODriverText(IODriverMessage.ServiceStartDenied, "Windows denied starting the InpOut driver service. Security software or an anti-cheat is probably protecting the service control manager."),
                        new IODriverText(IODriverMessage.FixServiceStartDenied, "Security software or an anti-cheat may be protecting the service control manager. Closing the game or its anti-cheat and starting ZenTimings again may help. Turning off security software is not needed: ZenTimings works without the driver, with limited functionality."));
                    break;

                default:
                    Fail(d, IODriverFailureReason.DriverStartFailed, error,
                        new IODriverText(IODriverMessage.DriverStartFailed, $"The InpOut driver service could not be started: {Describe(error)}.", error),
                        new IODriverText(IODriverMessage.FixDriverStartFailed, "Restart the computer and start ZenTimings as administrator."));
                    break;
            }
        }

        // Tries to open the driver's device without asking for any access, to see which error Windows gives.
        private static bool ProbeDevice(IODriverDiagnosis d)
        {
            IntPtr handle = NativeMethods.CreateFile(DeviceName, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle == NativeMethods.InvalidHandle)
            {
                int error = Marshal.GetLastWin32Error();
                d.Details.Add($"Opening the device {DeviceName}: {Describe(error)}");
                if (error == 5 && d.Reason == IODriverFailureReason.Unknown)
                {
                    Fail(d, IODriverFailureReason.DeviceAccessDenied, error,
                        new IODriverText(IODriverMessage.DeviceAccessDenied, "Access to the InpOut device is denied, although ZenTimings runs as administrator. " +
                        "Another application or an anti-cheat has restricted the device."),
                        new IODriverText(IODriverMessage.FixDeviceAccessDenied, "Another hardware monitoring tool or an anti-cheat may be restricting the driver. Closing those tools and restarting the computer may help. Turning off security software is not needed: ZenTimings works without the driver, with limited functionality."));
                }
                return false;
            }

            d.Details.Add($"The device {DeviceName} can be opened.");
            NativeMethods.CloseHandle(handle);
            return true;
        }

        // The headline for a driver Windows refused to load, with the probable cause
        private static IODriverText DescribeBlock()
        {
            const string blocked = "Windows blocked the InpOut driver from loading. ";
            if (ReadDword(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled") == 1)
                return new IODriverText(IODriverMessage.DriverBlockedByHvci,
                    blocked + "Memory Integrity (HVCI) is on and does not allow drivers that are not compatible with it.");

            // The blocklist is on by default on current Windows 11 when the value is absent.
            int? blocklist = ReadDword(@"SYSTEM\CurrentControlSet\Control\CI\Config", "VulnerableDriverBlocklistEnable");
            if (blocklist != 0)
                return new IODriverText(IODriverMessage.DriverBlockedByBlocklist,
                    blocked + "The driver is probably on the Microsoft Vulnerable Driver Blocklist, which is on.");

            return new IODriverText(IODriverMessage.DriverBlockedByPolicy,
                blocked + "Memory Integrity, the Vulnerable Driver Blocklist or a code integrity policy may be the cause.");
        }

        private static void AddWindowsPolicyDetails(IODriverDiagnosis d)
        {
            int? hvci = ReadDword(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled");
            d.Details.Add("Memory Integrity (HVCI): " + (hvci == null ? "not configured" : hvci == 1 ? "ON" : "off"));

            int? blocklist = ReadDword(@"SYSTEM\CurrentControlSet\Control\CI\Config", "VulnerableDriverBlocklistEnable");
            d.Details.Add("Vulnerable Driver Blocklist: " + (blocklist == null ? "not configured (on by default on current Windows 11)" : blocklist == 1 ? "ON" : "off"));

            int? sac = ReadDword(@"SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState");
            if (sac != null)
                d.Details.Add("Smart App Control: " + (sac == 1 ? "ON" : sac == 2 ? "evaluation mode" : "off"));
        }

        private static List<string> FindAntiCheat()
        {
            List<string> found = new List<string>();
            IntPtr scm = NativeMethods.OpenSCManager(null, null, NativeMethods.SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
                return found;

            try
            {
                foreach (string name in AntiCheatServices)
                {
                    IntPtr svc = NativeMethods.OpenService(scm, name, NativeMethods.SERVICE_QUERY_STATUS);
                    if (svc == IntPtr.Zero)
                        continue;

                    try
                    {
                        uint state;
                        uint exitCode;
                        if (QueryState(svc, out state, out exitCode) && state != 1)
                        {
                            found.Add(name);
                        }
                    }
                    finally
                    {
                        NativeMethods.CloseServiceHandle(svc);
                    }
                }
            }
            finally
            {
                NativeMethods.CloseServiceHandle(scm);
            }

            return found;
        }

        // SERVICE_STATUS_PROCESS is 36 bytes: dwServiceType, dwCurrentState (offset 4), dwControlsAccepted,
        // dwWin32ExitCode (offset 12), and more. Read by offset to avoid marshalling.
        private static bool QueryState(IntPtr svc, out uint state, out uint exitCode)
        {
            state = 0;
            exitCode = 0;
            IntPtr buffer = Marshal.AllocHGlobal(64);
            try
            {
                uint needed;
                if (!NativeMethods.QueryServiceStatusEx(svc, 0, buffer, 36, out needed))
                    return false;

                state = (uint)Marshal.ReadInt32(buffer, 4);
                exitCode = (uint)Marshal.ReadInt32(buffer, 12);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        // Returns 0 when the library loads, otherwise the Win32 error.
        private static int TryLoadLibrary(string path)
        {
            // Already loaded by the driver class: nothing to find out, and loading it again must not run its start-up code.
            if (NativeMethods.GetModuleHandle(Path.GetFileName(path)) != IntPtr.Zero)
                return 0;

            IntPtr module = NativeMethods.LoadLibrary(path);
            if (module == IntPtr.Zero)
                return Marshal.GetLastWin32Error();

            // Only drops the reference taken here; a module loaded by the driver class stays.
            NativeMethods.FreeLibrary(module);
            return 0;
        }

        private static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                // Can't tell: don't blame the missing rights.
                return true;
            }
        }

        private static int? ReadDword(string subKey, string valueName)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(subKey, false))
                {
                    object value = key?.GetValue(valueName);
                    if (value is int)
                        return (int)value;
                }
            }
            catch
            {
                // ignored
            }
            return null;
        }

        private static string ResolveImagePath(string imagePath)
        {
            if (string.IsNullOrEmpty(imagePath))
                return null;

            string path = imagePath.Trim('"');
            string systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";

            if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(systemRoot, path.Substring(12));
            if (path.StartsWith(@"\??\", StringComparison.Ordinal))
                return path.Substring(4);
            if (path.Length > 1 && path[1] == ':')
                return path;
            return Path.Combine(systemRoot, path);
        }

        private static void Fail(IODriverDiagnosis d, IODriverFailureReason reason, int win32Error, IODriverText headline, IODriverText fix)
        {
            d.Reason = reason;
            d.Win32Error = win32Error;
            d.Headline = headline.English;
            d.HeadlineCode = headline.Code;
            d.HeadlineArgs = headline.Args;
            d.Fix = fix.English;
            d.FixCode = fix.Code;
            d.FixArgs = fix.Args;
        }

        private static string Describe(int error)
        {
            string text;
            try
            {
                text = new Win32Exception(error).Message;
            }
            catch
            {
                text = "unknown error";
            }
            return $"{text} (error {error})";
        }

        private static string StateName(uint state)
        {
            switch (state)
            {
                case 1: return "stopped";
                case 2: return "start pending";
                case 3: return "STOP PENDING (stuck)";
                case 4: return "running";
                case 5: return "continue pending";
                case 6: return "pause pending";
                case 7: return "paused";
                default: return "unknown (" + state + ")";
            }
        }

        private static string StartTypeName(uint type)
        {
            switch (type)
            {
                case 0: return "boot";
                case 1: return "system";
                case 2: return "automatic";
                case 3: return "manual";
                case 4: return "DISABLED";
                default: return "unknown (" + type + ")";
            }
        }

        private static class NativeMethods
        {
            public const uint SC_MANAGER_CONNECT = 0x0001;
            public const uint SERVICE_QUERY_CONFIG = 0x0001;
            public const uint SERVICE_QUERY_STATUS = 0x0004;
            public const uint SERVICE_START = 0x0010;
            public static readonly IntPtr InvalidHandle = new IntPtr(-1);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr OpenSCManager(string machineName, string databaseName, uint desiredAccess);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr OpenService(IntPtr scManager, string serviceName, uint desiredAccess);

            [DllImport("advapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CloseServiceHandle(IntPtr handle);

            [DllImport("advapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, IntPtr status, uint bufferSize, out uint bytesNeeded);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool QueryServiceConfig(IntPtr service, IntPtr config, uint bufferSize, out uint bytesNeeded);

            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool StartService(IntPtr service, uint numArgs, IntPtr args);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr security, uint creationDisposition, uint flags, IntPtr template);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CloseHandle(IntPtr handle);

            [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
            public static extern int NetGetJoinInformation(string server, out IntPtr name, out int joinStatus);

            [DllImport("netapi32.dll")]
            public static extern int NetApiBufferFree(IntPtr buffer);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr GetModuleHandle(string moduleName);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr LoadLibrary(string fileName);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool FreeLibrary(IntPtr module);
        }
    }
}
