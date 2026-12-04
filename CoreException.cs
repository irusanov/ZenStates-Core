using System;

namespace ZenStates.Core
{
    /// <summary>
    /// A user-facing error of the library. <see cref="Exception.Message"/> keeps the English text (logs, crash reports,
    /// consumers that do not translate); <see cref="Status"/> and <see cref="Args"/> let an application show its own text.
    /// </summary>
    public class CoreException : ApplicationException
    {
        private static readonly object[] NoArgs = new object[0];

        public CoreException(CoreStatus status, string message, params object[] args)
            : base(message)
        {
            Status = status;
            Args = args ?? NoArgs;
        }

        public CoreException(CoreStatus status, string message, Exception innerException, params object[] args)
            : base(message, innerException)
        {
            Status = status;
            Args = args ?? NoArgs;
        }

        /// <summary>What went wrong.</summary>
        public CoreStatus Status { get; }

        /// <summary>
        /// The values that go with <see cref="Status"/> (numbers, names, addresses), in the order the English text uses
        /// them; never null.
        /// </summary>
        public object[] Args { get; }

        /// <summary>True for a bus lock (PCI, ISA, SMBus) that was not acquired in time.</summary>
        public bool IsTimeout
        {
            get
            {
                return Status == CoreStatus.PciBusTimeout || Status == CoreStatus.IsaBusTimeout ||
                       Status == CoreStatus.SmbusTimeout;
            }
        }

        /// <summary>
        /// True when <paramref name="ex"/> is a bus lock timeout: a <see cref="CoreException"/> with
        /// <see cref="IsTimeout"/>, or a <see cref="TimeoutException"/>.
        /// </summary>
        public static bool IsTimeoutException(Exception ex)
        {
            CoreException core = ex as CoreException;
            return core != null ? core.IsTimeout : ex is TimeoutException;
        }

        /// <summary>The status of <paramref name="ex"/>, <see cref="CoreStatus.None"/> when it is not a <see cref="CoreException"/>.</summary>
        public static CoreStatus GetStatus(Exception ex)
        {
            CoreException core = ex as CoreException;
            return core != null ? core.Status : CoreStatus.None;
        }
    }
}
