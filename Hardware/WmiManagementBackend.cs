#if !NET8_0_OR_GREATER
using System;
using System.Globalization;
using System.Management;

namespace ZenStates.Core.Hardware
{
    internal sealed class ManagementWmiOutput : IWmiOutput
    {
        private ManagementBaseObject _object;

        public ManagementWmiOutput(ManagementBaseObject obj)
        {
            _object = obj;
        }

        public bool TryGetUInt32(string name, out uint value)
        {
            value = 0;
            try
            {
                object v = _object[name];
                if (v == null)
                    return false;

                value = Convert.ToUInt32(v, CultureInfo.InvariantCulture);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {name}: {ex.Message}");
                return false;
            }
        }

        public string GetString(string name)
        {
            return GetValue(name) as string;
        }

        public byte[] GetBytes(string name)
        {
            byte[] bytes = GetValue(name) as byte[];
            return bytes != null ? (byte[])bytes.Clone() : null;
        }

        public uint[] GetUInt32Array(string name)
        {
            uint[] values = GetValue(name) as uint[];
            return values != null ? (uint[])values.Clone() : null;
        }

        public string[] GetStringArray(string name)
        {
            string[] values = GetValue(name) as string[];
            return values != null ? (string[])values.Clone() : null;
        }

        public IWmiOutput GetObject(string name)
        {
            try
            {
                ManagementBaseObject obj = _object.Properties[name].Value as ManagementBaseObject;
                return obj != null ? new ManagementWmiOutput(obj) : null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {name}: {ex.Message}");
                return null;
            }
        }

        public object GetValue(string name)
        {
            try
            {
                return _object[name];
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {name}: {ex.Message}");
                return null;
            }
        }

        public void Dispose()
        {
            if (_object != null)
            {
                _object.Dispose();
                _object = null;
            }
        }
    }

    internal sealed class ManagementWmiInstance : IWmiInstance
    {
        private ManagementObject _object;

        private ManagementWmiInstance(ManagementObject obj, string instanceName)
        {
            _object = obj;
            InstanceName = instanceName;
        }

        public string InstanceName { get; }

        public static IWmiInstance TryOpen(string scope, string className)
        {
            try
            {
                WMI.Connect(scope);

                string instanceName = WMI.GetInstanceName(scope, className);
                if (string.IsNullOrEmpty(instanceName))
                    return null;

                return new ManagementWmiInstance(
                    new ManagementObject(scope, $"{className}.InstanceName='{instanceName}'", null), instanceName);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {className}: {ex.Message}");
                return null;
            }
        }

        public IWmiOutput Invoke(string method)
        {
            return Invoke(method, null, 0);
        }

        public IWmiOutput Invoke(string method, string inParam, uint arg)
        {
            if (_object == null)
                return null;

            ManagementBaseObject result = WMI.InvokeMethod(_object, method, inParam, arg);
            return result != null ? new ManagementWmiOutput(result) : null;
        }

        public IWmiOutput InvokeBytes(string method, string inParam, byte[] data)
        {
            if (_object == null)
                return null;

            try
            {
                using (ManagementBaseObject inParams = _object.GetMethodParameters(method))
                {
                    inParams[inParam] = data;
                    ManagementBaseObject result = _object.InvokeMethod(method, inParams, null);
                    return result != null ? new ManagementWmiOutput(result) : null;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {method}: {ex.Message}");
                return null;
            }
        }

        public void Dispose()
        {
            if (_object != null)
            {
                _object.Dispose();
                _object = null;
            }
        }
    }
}
#endif
