using System;
using System.Collections.Generic;

namespace ZenStates.Core.Hardware
{
    /// <summary>
    /// A value read from the output of a WMI method call, or from an embedded object in it.
    /// </summary>
    public interface IWmiOutput : IDisposable
    {
        /// <summary>Any integer property as an unsigned 32-bit value (a numeric string is parsed).</summary>
        bool TryGetUInt32(string name, out uint value);

        /// <summary>A string property; null when it is missing or not a string.</summary>
        string GetString(string name);

        /// <summary>A byte array property (a copy); null when it is missing or not a byte array.</summary>
        byte[] GetBytes(string name);

        /// <summary>A uint32 array property (a copy); null when it is missing or not such an array.</summary>
        uint[] GetUInt32Array(string name);

        /// <summary>A string array property (a copy); null when it is missing or not such an array.</summary>
        string[] GetStringArray(string name);

        /// <summary>An embedded object property, to dispose; null when it is missing or not an object.</summary>
        IWmiOutput GetObject(string name);

        /// <summary>
        /// A property as a plain value (uint, int, ushort, short, byte, sbyte, bool, string, byte[]),
        /// null when it is missing or of another type.
        /// </summary>
        object GetValue(string name);
    }

    /// <summary>One instance of a WMI class, with its methods.</summary>
    public interface IWmiInstance : IDisposable
    {
        /// <summary>The InstanceName property of the instance, null when the class has none.</summary>
        string InstanceName { get; }

        /// <summary>Calls a method without arguments. Null when the call fails.</summary>
        IWmiOutput Invoke(string method);

        /// <summary>Calls a method with one uint32 argument (inParam is its name; null for none). Null when the call fails.</summary>
        IWmiOutput Invoke(string method, string inParam, uint arg);

        /// <summary>Calls a method with one byte array argument. Null when the call fails.</summary>
        IWmiOutput InvokeBytes(string method, string inParam, byte[] data);
    }

    /// <summary>
    /// WMI access for all of ZenStates-Core. On net8.0 it talks to the WMI COM interfaces directly (no
    /// System.Management, so it works in a Native AOT build); on net20 and netstandard2.1 it uses
    /// System.Management. The API is the same on all targets.
    /// </summary>
    public static class WmiClient
    {
        /// <summary>
        /// Connects to the namespace and returns the first instance of the class; null when WMI is not
        /// available or there is no instance. Dispose the result.
        /// </summary>
        public static IWmiInstance Open(string scope, string className)
        {
#if NET8_0_OR_GREATER
            return NativeWmiInstance.TryOpen(scope, className);
#else
            return ManagementWmiInstance.TryOpen(scope, className);
#endif
        }

        /// <summary>All namespaces below root (for example "root"), as full paths, sorted.</summary>
        public static List<string> GetNamespaces(string root)
        {
#if NET8_0_OR_GREATER
            return NativeWmiInstance.GetNamespaces(root);
#else
            return WMI.GetWmiNamespaces(root);
#endif
        }

        /// <summary>The names of the classes of a namespace (for example "root\\wmi"), sorted.</summary>
        public static List<string> GetClassNames(string scope)
        {
#if NET8_0_OR_GREATER
            return NativeWmiInstance.GetClassNames(scope);
#else
            return WMI.GetClassNamesWithinWmiNamespace(scope);
#endif
        }

        /// <summary>
        /// Runs a command of the AMD ACPI WMI interface (RunCommand: Inbuf is the command id and its
        /// argument, Outbuf.Result the answer). Null when the call fails.
        /// </summary>
        public static byte[] RunCommand(IWmiInstance instance, uint commandId, uint commandArg)
        {
            if (instance == null)
                return null;

            byte[] buffer = new byte[8];
            Buffer.BlockCopy(BitConverter.GetBytes(commandId), 0, buffer, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(commandArg), 0, buffer, 4, 4);

            using (IWmiOutput output = instance.InvokeBytes("RunCommand", "Inbuf", buffer))
            {
                if (output == null)
                    return null;

                using (IWmiOutput pack = output.GetObject("Outbuf"))
                {
                    return pack != null ? pack.GetBytes("Result") : null;
                }
            }
        }
    }
}
