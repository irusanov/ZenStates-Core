using System;

namespace ZenStates.Core.Drivers
{
    /// <summary>
    /// The texts of <see cref="IODriverDiagnosis"/> as codes, so that an application can show its own (translated) text:
    /// <see cref="IODriverDiagnosis.HeadlineCode"/> (100-199) and <see cref="IODriverDiagnosis.FixCode"/> (200-299). The
    /// English text stays in <see cref="IODriverDiagnosis.Headline"/> and <see cref="IODriverDiagnosis.Fix"/>. The values
    /// that go with a code are in HeadlineArgs / FixArgs, in the order the English text uses them: a file or process name
    /// (string), a Win32 error (int), an <see cref="IODriverStartType"/> or an <see cref="IODriverFeature"/> set.
    /// </summary>
    /// <remarks>
    /// The names are a contract: applications look up their text by name (e.g. "IODriver.DllMissing"). Add new values,
    /// do not rename or reuse existing ones.
    /// </remarks>
    public enum IODriverMessage
    {
        None = 0,

        // Headlines
        NotAdministrator = 100,
        /// <summary>Args: file name.</summary>
        DllMissing = 101,
        /// <summary>Args: file name.</summary>
        DllBlockedByAntivirus = 102,
        /// <summary>Args: file name.</summary>
        DllBlockedByPolicy = 103,
        /// <summary>Args: file name.</summary>
        DllBadImage = 104,
        /// <summary>Args: file name.</summary>
        DllDependencyMissing = 105,
        /// <summary>Args: file name, Win32 error (int).</summary>
        DllLoadFailed = 106,
        /// <summary>Args: the anti-cheat service names, comma separated.</summary>
        AntiCheatActive = 107,
        ServiceNotCreated = 108,
        ServiceAccessDenied = 109,
        DriverFileDeleted = 110,
        ServiceStopPending = 111,
        /// <summary>Args: the start type (<see cref="IODriverStartType"/>).</summary>
        ServiceConfigChanged = 112,
        RunningButNotAvailableAtStart = 113,
        RunningButNotResponding = 114,
        Recovered = 115,
        ServiceMarkedForDeletion = 116,
        ServiceDisabled = 117,
        DriverBlockedByHvci = 118,
        DriverBlockedByBlocklist = 119,
        DriverBlockedByPolicy = 120,
        DriverSignatureRejected = 121,
        DriverFileNotFound = 122,
        ServiceStartDenied = 123,
        /// <summary>Args: Win32 error (int).</summary>
        DriverStartFailed = 124,
        DeviceAccessDenied = 125,
        NotDetermined = 126,

        // Suggested fixes
        FixRunAsAdministrator = 200,
        FixDllMissing = 201,
        FixDllBlockedByAntivirus = 202,
        FixDllBlockedByPolicy = 203,
        FixDllBadImage = 204,
        FixDllDependencyMissing = 205,
        FixDllLoadFailed = 206,
        FixAntiCheatActive = 207,
        FixServiceNotCreated = 208,
        FixServiceAccessDenied = 209,
        FixDriverFileDeleted = 210,
        /// <summary>Args: the process that has the driver open.</summary>
        FixWaitForDriverUser = 211,
        /// <summary>Args: the process that has the driver open. On a PC managed by an organization.</summary>
        FixWaitForDriverUserManaged = 212,
        FixWaitForDriverUsers = 213,
        /// <summary>On a PC managed by an organization.</summary>
        FixWaitForDriverUsersManaged = 214,
        FixServiceConfigChanged = 215,
        /// <summary>On a PC managed by an organization.</summary>
        FixServiceConfigChangedManaged = 216,
        FixRunningButNotAvailableAtStart = 217,
        FixRunningButNotResponding = 218,
        FixRecovered = 219,
        /// <summary>Args: the features lost without the driver (<see cref="IODriverFeature"/>).</summary>
        FixServiceDisabled = 220,
        /// <summary>Args: the features lost without the driver (<see cref="IODriverFeature"/>). On a PC managed by an organization.</summary>
        FixServiceDisabledManaged = 221,
        FixDriverBlocked = 222,
        FixDriverSignatureRejected = 223,
        FixDriverFileNotFound = 224,
        FixServiceStartDenied = 225,
        FixDriverStartFailed = 226,
        FixDeviceAccessDenied = 227,
        FixNotDetermined = 228,
    }

    /// <summary>What ZenTimings can't show without the I/O driver (<see cref="IODriverDiagnostics.LostFeatures"/>).</summary>
    [Flags]
    public enum IODriverFeature
    {
        None = 0,
        /// <summary>The memory impedance values from AOD (ProcODT, RTT, drive strengths).</summary>
        MemoryImpedance = 1,
        /// <summary>BCLK detection through the FCH clock registers.</summary>
        BclkDetection = 2,
    }

    /// <summary>The start type of a Windows service (SERVICE_BOOT_START ... SERVICE_DISABLED).</summary>
    public enum IODriverStartType
    {
        Boot = 0,
        System = 1,
        Automatic = 2,
        Manual = 3,
        Disabled = 4,
    }

    /// <summary>One text of a diagnosis: its code, the values that go with it and the English text.</summary>
    internal sealed class IODriverText
    {
        public IODriverText(IODriverMessage code, string english, params object[] args)
        {
            Code = code;
            English = english;
            Args = args ?? new object[0];
        }

        public IODriverMessage Code { get; }
        public string English { get; }
        public object[] Args { get; }
    }
}
