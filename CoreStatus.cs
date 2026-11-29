namespace ZenStates.Core
{
    /// <summary>
    /// Identifies a user-facing error of the library, so that an application can show its own (translated) text for it.
    /// Carried by <see cref="CoreException.Status"/>, <see cref="Hardware.Apob.Apob.ErrorStatus"/>,
    /// <see cref="Hardware.Apob.ApcbBlob.ErrorStatus"/> and <see cref="Cpu.CpuInitError.Status"/>; the English text stays
    /// in the exception message or error string. The values that go with a status (an address, a timeout, a driver
    /// name) are in the matching Args, in the order the English text uses them.
    /// </summary>
    /// <remarks>
    /// The names are a contract: applications look up their text by name (e.g. "Core.PciBusTimeout"). Add new values,
    /// do not rename or reuse existing ones.
    /// </remarks>
    public enum CoreStatus
    {
        /// <summary>No error, or an error the library does not classify.</summary>
        None = 0,

        // CPU initialization
        /// <summary>The PawnIO driver is not installed.</summary>
        PawnIoNotInstalled = 100,
        /// <summary>The CPU vendor is not AMD or Hygon.</summary>
        NotAmdCpu = 101,
        /// <summary>A required CPUID leaf could not be read.</summary>
        CpuInitFailed = 102,
        /// <summary>Creating the PawnIO modules failed; the inner exception has the cause.</summary>
        PawnIoAmdModuleInitFailed = 103,
        /// <summary>The PawnIO Ryzen SMN (AMDFamily17) module could not be loaded.</summary>
        PawnIoSmnModuleNotLoaded = 104,
        /// <summary>The PawnIO Ryzen SMU module could not be loaded.</summary>
        PawnIoSmuModuleNotLoaded = 105,

        // I/O driver
        /// <summary>The InpOut I/O module could not be initialized; the inner exception has the cause.</summary>
        IoModuleInitFailed = 200,
        /// <summary>A native DLL could not be loaded. Args: file name.</summary>
        DllLoadFailed = 201,

        // SPD
        /// <summary>The SPD of a module could not be read. Args: SMBus address (byte).</summary>
        SpdReadFailed = 300,
        /// <summary>Only part of the SPD of a module could be read. Args: SMBus address (byte).</summary>
        SpdReadIncomplete = 301,
        /// <summary>No DDR5 module was found on the SMBus.</summary>
        NoDdr5Modules = 302,

        // Bus locks
        /// <summary>The PCI bus lock was not acquired in time. Args: timeout in ms (int).</summary>
        PciBusTimeout = 400,
        /// <summary>The ISA bus lock was not acquired in time. Args: timeout in ms (int).</summary>
        IsaBusTimeout = 401,
        /// <summary>The SMBus lock was not acquired in time. Args: timeout in ms (int).</summary>
        SmbusTimeout = 402,

        // SMU / power table
        /// <summary>The PM table could not be resolved. Args: HRESULT (int), number of values returned (uint).</summary>
        PmTableResolveFailed = 500,
        /// <summary>The PM table could not be read. Args: HRESULT (int).</summary>
        PmTableReadFailed = 501,
        /// <summary>The PM table version has no known size.</summary>
        PowerTableInvalidSize = 502,

        // WMI
        /// <summary>The Windows Management Instrumentation service is not running.</summary>
        WmiServiceNotRunning = 600,
        /// <summary>The WMI scope could not be connected. Args: scope (string).</summary>
        WmiConnectFailed = 601,

        // ACPI
        /// <summary>The memory region holding the RSDP could not be read.</summary>
        AcpiRsdpReadFailed = 700,
        /// <summary>No RSDP signature in the region.</summary>
        AcpiRsdpNotFound = 701,
        /// <summary>The RSDP is cut off at the end of the region.</summary>
        AcpiRsdpTruncated = 702,
        /// <summary>The RSDP checksum is wrong.</summary>
        AcpiRsdpChecksumFailed = 703,

        // PawnIO modules
        /// <summary>A PawnIO module is missing from the embedded resources. Args: resource name (string).</summary>
        PawnIoResourceNotFound = 800,
        /// <summary>A PawnIO module file does not exist. Args: file path (string).</summary>
        PawnIoModuleFileNotFound = 801,

        // APOB
        /// <summary>Neither the PawnIO AMDAPOB module nor the I/O driver could be loaded.</summary>
        ApobNoDriver = 900,
        /// <summary>The APOB driver is not available. Args: driver name (string).</summary>
        ApobDriverUnavailable = 901,
        /// <summary>The APOB table was not found. Args: driver name (string).</summary>
        ApobNotFound = 902,
        /// <summary>The APOB table could not be read. Args: size (uint), address (uint), driver name (string).</summary>
        ApobReadFailed = 903,
        /// <summary>The APOB header could not be parsed. Args: address (uint).</summary>
        ApobHeaderInvalid = 904,
        /// <summary>A raw table does not start with the APOB signature.</summary>
        ApobRawSignatureMissing = 905,
        /// <summary>A raw table has an invalid header size.</summary>
        ApobRawHeaderSizeInvalid = 906,
        /// <summary>The APOB table has no valid entries.</summary>
        ApobNoEntries = 907,
        /// <summary>No APOB layout for this CPU family. Args: family (Cpu.Family).</summary>
        ApobUnsupportedFamily = 908,
        /// <summary>The primary APOB config block was not found or did not validate.</summary>
        ApobMainConfigMissing = 909,
        /// <summary>A debug report has no APOB "Raw Data" section.</summary>
        ApobReportRawDataMissing = 910,
        /// <summary>The APOB data offsets in a debug report exceed the supported range.</summary>
        ApobReportOffsetsOutOfRange = 911,
        /// <summary>The APOB data offsets and sizes in a debug report exceed the supported buffer length.</summary>
        ApobReportBufferTooLarge = 912,

        // APCB
        /// <summary>The APCB size does not fit its BIOS directory slot. Args: size (uint), slot size (uint).</summary>
        ApcbSizeMismatch = 1000,
        /// <summary>The APCB could not be read from the SPI flash.</summary>
        ApcbFlashReadFailed = 1001,
        /// <summary>The data is not an APCB.</summary>
        ApcbInvalidSignature = 1002,
        /// <summary>The APCB version is not decoded. Args: version (ushort).</summary>
        ApcbVersionUnsupported = 1003,
        /// <summary>The APCB header size is invalid.</summary>
        ApcbHeaderSizeInvalid = 1004,
        /// <summary>An APCB group header is invalid. Args: offset (int).</summary>
        ApcbGroupHeaderInvalid = 1005,
        /// <summary>An APCB type header is invalid. Args: offset (int).</summary>
        ApcbTypeHeaderInvalid = 1006,
    }
}
