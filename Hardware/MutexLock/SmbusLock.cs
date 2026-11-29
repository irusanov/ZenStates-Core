using System;
namespace ZenStates.Core.Hardware.MutexLock
{
    public sealed class SmbusLock : IDisposable
    {
        private bool _acquired;

        public SmbusLock(int timeoutMs = 5000)
        {
            _acquired = Mutexes.WaitSmbus(timeoutMs);
            if (!_acquired)
                throw new CoreException(CoreStatus.SmbusTimeout, $"Timed out waiting for SMBus lock after {timeoutMs} ms.", timeoutMs);
        }

        public void Dispose()
        {
            if (_acquired)
            {
                Mutexes.ReleaseSmbus();
                _acquired = false;
            }
        }
    }
}
