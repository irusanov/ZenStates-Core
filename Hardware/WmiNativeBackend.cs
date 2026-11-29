#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace ZenStates.Core.Hardware
{
    /// <summary>
    /// The WMI COM interfaces (wbemcli.h) called through their vtables: no System.Management, no
    /// reflection, no unsafe code, and no runtime-generated marshalling, so it works in a Native AOT build.
    /// The vtable slots are read with Marshal.ReadIntPtr and turned into delegates of known, concrete
    /// types with Marshal.GetDelegateForFunctionPointer&lt;T&gt; (the AOT compiler generates those stubs
    /// ahead of time; the generic wrapper-free call sites below are deliberate). WMI objects are only
    /// used from the multithreaded apartment: a caller on an STA thread (the WPF UI thread) is handed
    /// over to one background MTA thread, because an object created in an STA can't be used from another thread.
    /// </summary>
    internal static class NativeWmi
    {
        public const int VT_I2 = 2;
        public const int VT_I4 = 3;
        public const int VT_BSTR = 8;
        public const int VT_BOOL = 11;
        public const int VT_UNKNOWN = 13;
        public const int VT_I1 = 16;
        public const int VT_UI1 = 17;
        public const int VT_UI2 = 18;
        public const int VT_UI4 = 19;
        public const int VT_ARRAY = 0x2000;

        public const int WBEM_FLAG_FORWARD_ONLY = 0x20;
        public const int WBEM_FLAG_RETURN_IMMEDIATELY = 0x10;
        public const int WBEM_INFINITE = -1;

        private static readonly Guid CLSID_WbemLocator = new Guid("4590f811-1d3a-11d0-891f-00aa004b2e24");
        private static readonly Guid IID_IWbemLocator = new Guid("dc12a687-737f-11cf-884d-00aa004b2e24");
        private static readonly Guid IID_IWbemClassObject = new Guid("dc12a681-737f-11cf-884d-00aa004b2e24");

        // 24 bytes covers VARIANT on both 32 and 64 bit; the payload sits at offset 8.
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        public struct Variant
        {
            [FieldOffset(0)] public ushort Vt;
            [FieldOffset(8)] public long Data;
        }

        // COM vtable entries. Strings are passed as pointers (BSTR or LPCWSTR) so nothing needs string marshalling.
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate uint ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int ConnectServerFn(IntPtr self, IntPtr resource, IntPtr user, IntPtr password, IntPtr locale, int securityFlags, IntPtr authority, IntPtr context, out IntPtr services);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int ExecQueryFn(IntPtr self, IntPtr language, IntPtr query, int flags, IntPtr context, out IntPtr enumerator);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int NextFn(IntPtr self, int timeout, uint count, out IntPtr obj, out uint returned);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GetObjectFn(IntPtr self, IntPtr path, int flags, IntPtr context, out IntPtr obj, IntPtr callResult);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GetFn(IntPtr self, IntPtr name, int flags, ref Variant value, out int cimType, IntPtr flavor);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int PutFn(IntPtr self, IntPtr name, int flags, ref Variant value, int cimType);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int SpawnInstanceFn(IntPtr self, int flags, out IntPtr instance);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GetMethodFn(IntPtr self, IntPtr name, int flags, out IntPtr inSignature, out IntPtr outSignature);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int ExecMethodFn(IntPtr self, IntPtr path, IntPtr method, int flags, IntPtr context, IntPtr inParams, out IntPtr outParams, IntPtr callResult);

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

        [DllImport("ole32.dll")]
        private static extern int CoInitializeSecurity(IntPtr pSecDesc, int cAuthSvc, IntPtr asAuthSvc, IntPtr reserved1,
            uint authnLevel, uint impLevel, IntPtr authList, uint capabilities, IntPtr reserved3);

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint clsContext, ref Guid riid, out IntPtr ppv);

        [DllImport("ole32.dll")]
        private static extern int CoSetProxyBlanket(IntPtr proxy, uint authnSvc, uint authzSvc, IntPtr serverPrincName,
            uint authnLevel, uint impLevel, IntPtr authInfo, uint capabilities);

        [DllImport("oleaut32.dll")]
        private static extern int VariantClear(ref Variant variant);

        [DllImport("oleaut32.dll")]
        private static extern IntPtr SafeArrayCreateVector(ushort vt, int lowerBound, uint elements);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayDestroy(IntPtr psa);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayAccessData(IntPtr psa, out IntPtr data);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayUnaccessData(IntPtr psa);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayGetLBound(IntPtr psa, uint dim, out int bound);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayGetUBound(IntPtr psa, uint dim, out int bound);

        private static int _securityInitialized;

        // ---- COM helpers ----

        /// <summary>The address of a method of a COM object: slot <paramref name="index"/> of its vtable.</summary>
        public static IntPtr Slot(IntPtr com, int index)
        {
            return Marshal.ReadIntPtr(Marshal.ReadIntPtr(com), index * IntPtr.Size);
        }

        public static void Release(IntPtr com)
        {
            if (com != IntPtr.Zero)
                Marshal.GetDelegateForFunctionPointer<ReleaseFn>(Slot(com, 2))(com);
        }

        // RPC_C_AUTHN_WINNT, RPC_C_AUTHZ_NONE, RPC_C_AUTHN_LEVEL_CALL, RPC_C_IMP_LEVEL_IMPERSONATE, EOAC_NONE
        private static void SetBlanket(IntPtr proxy)
        {
            CoSetProxyBlanket(proxy, 10, 0, IntPtr.Zero, 3, 3, IntPtr.Zero, 0);
        }

        /// <summary>IWbemLocator::ConnectServer. Zero when WMI or the namespace isn't available. MTA only.</summary>
        public static IntPtr Connect(string scope)
        {
            if (Interlocked.Exchange(ref _securityInitialized, 1) == 0)
            {
                // RPC_C_AUTHN_LEVEL_DEFAULT, RPC_C_IMP_LEVEL_IMPERSONATE, EOAC_NONE. Fails with RPC_E_TOO_LATE when the
                // process has already set its security (a host that does so wins), which is fine.
                CoInitializeSecurity(IntPtr.Zero, -1, IntPtr.Zero, IntPtr.Zero, 0, 3, IntPtr.Zero, 0, IntPtr.Zero);
            }

            Guid clsid = CLSID_WbemLocator;
            Guid iid = IID_IWbemLocator;
            IntPtr locator;
            const uint CLSCTX_INPROC_SERVER = 1;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out locator) < 0 || locator == IntPtr.Zero)
                return IntPtr.Zero;

            IntPtr resource = Marshal.StringToBSTR(scope);
            try
            {
                // slot 3: ConnectServer(resource, user, password, locale, securityFlags, authority, context, out services)
                IntPtr services;
                int hr = Marshal.GetDelegateForFunctionPointer<ConnectServerFn>(Slot(locator, 3))(
                    locator, resource, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out services);
                if (hr < 0 || services == IntPtr.Zero)
                    return IntPtr.Zero;

                SetBlanket(services);
                return services;
            }
            finally
            {
                Marshal.FreeBSTR(resource);
                Release(locator);
            }
        }

        /// <summary>IWbemServices::ExecQuery (slot 20): the enumerator, zero on failure.</summary>
        public static IntPtr ExecQuery(IntPtr services, string query)
        {
            IntPtr language = Marshal.StringToBSTR("WQL");
            IntPtr text = Marshal.StringToBSTR(query);
            try
            {
                IntPtr enumerator;
                int hr = Marshal.GetDelegateForFunctionPointer<ExecQueryFn>(Slot(services, 20))(
                    services, language, text, WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY, IntPtr.Zero, out enumerator);
                if (hr < 0 || enumerator == IntPtr.Zero)
                    return IntPtr.Zero;

                SetBlanket(enumerator);
                return enumerator;
            }
            finally
            {
                Marshal.FreeBSTR(language);
                Marshal.FreeBSTR(text);
            }
        }

        /// <summary>IEnumWbemClassObject::Next (slot 4) for one object; zero at the end.</summary>
        public static IntPtr Next(IntPtr enumerator)
        {
            IntPtr obj;
            uint returned;
            int hr = Marshal.GetDelegateForFunctionPointer<NextFn>(Slot(enumerator, 4))(enumerator, WBEM_INFINITE, 1, out obj, out returned);
            return hr >= 0 && returned == 1 ? obj : IntPtr.Zero;
        }

        /// <summary>The first object of a query, zero when there is none or the query fails.</summary>
        public static IntPtr QueryFirst(IntPtr services, string query)
        {
            IntPtr enumerator = ExecQuery(services, query);
            if (enumerator == IntPtr.Zero)
                return IntPtr.Zero;

            try
            {
                return Next(enumerator);
            }
            finally
            {
                Release(enumerator);
            }
        }

        /// <summary>One string property of every object of a query.</summary>
        public static List<string> QueryStrings(IntPtr services, string query, string property)
        {
            List<string> values = new List<string>();
            IntPtr enumerator = ExecQuery(services, query);
            if (enumerator == IntPtr.Zero)
                return values;

            try
            {
                IntPtr obj;
                while ((obj = Next(enumerator)) != IntPtr.Zero)
                {
                    try
                    {
                        string value = GetString(obj, property);
                        if (value != null)
                            values.Add(value);
                    }
                    finally
                    {
                        Release(obj);
                    }
                }
            }
            finally
            {
                Release(enumerator);
            }

            return values;
        }

        /// <summary>IWbemServices::GetObject (slot 6)</summary>
        public static IntPtr GetObject(IntPtr services, string path)
        {
            IntPtr bstr = Marshal.StringToBSTR(path);
            try
            {
                IntPtr obj;
                int hr = Marshal.GetDelegateForFunctionPointer<GetObjectFn>(Slot(services, 6))(services, bstr, 0, IntPtr.Zero, out obj, IntPtr.Zero);
                return hr >= 0 ? obj : IntPtr.Zero;
            }
            finally
            {
                Marshal.FreeBSTR(bstr);
            }
        }

        // ---- properties of an IWbemClassObject ----

        // IWbemClassObject::Get, slot 4
        private static bool TryGet(IntPtr obj, string property, out Variant value, out int cimType)
        {
            Variant v = default(Variant);
            IntPtr name = Marshal.StringToCoTaskMemUni(property);
            try
            {
                int type;
                int hr = Marshal.GetDelegateForFunctionPointer<GetFn>(Slot(obj, 4))(obj, name, 0, ref v, out type, IntPtr.Zero);
                value = v;
                cimType = hr >= 0 ? type : 0;
                return hr >= 0;
            }
            finally
            {
                Marshal.FreeCoTaskMem(name);
            }
        }

        public static string GetString(IntPtr obj, string property)
        {
            Variant value;
            int cimType;
            if (!TryGet(obj, property, out value, out cimType))
                return null;

            try
            {
                return value.Vt == VT_BSTR && value.Data != 0 ? Marshal.PtrToStringBSTR((IntPtr)value.Data) : null;
            }
            finally
            {
                VariantClear(ref value);
            }
        }

        public static bool TryGetUInt(IntPtr obj, string property, out uint result)
        {
            result = 0;
            Variant value;
            int cimType;
            if (!TryGet(obj, property, out value, out cimType))
                return false;

            try
            {
                unchecked
                {
                    switch (value.Vt)
                    {
                        case VT_I4:
                        case VT_UI4:
                            result = (uint)value.Data;
                            return true;
                        case VT_I2:
                            result = (uint)(int)(short)value.Data;
                            return true;
                        case VT_UI2:
                            result = (ushort)value.Data;
                            return true;
                        case VT_I1:
                            result = (uint)(int)(sbyte)value.Data;
                            return true;
                        case VT_UI1:
                            result = (byte)value.Data;
                            return true;
                        default:
                            // WMI returns 64-bit integers as strings
                            if (value.Vt == VT_BSTR && value.Data != 0)
                                return uint.TryParse(Marshal.PtrToStringBSTR((IntPtr)value.Data), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);

                            return false;
                    }
                }
            }
            finally
            {
                VariantClear(ref value);
            }
        }

        public static byte[] GetBytes(IntPtr obj, string property)
        {
            Variant value;
            int cimType;
            if (!TryGet(obj, property, out value, out cimType))
                return null;

            try
            {
                return ReadBytes(value);
            }
            finally
            {
                VariantClear(ref value);
            }
        }

        private static byte[] ReadBytes(Variant value)
        {
            if (value.Vt != (VT_ARRAY | VT_UI1) || value.Data == 0)
                return null;

            IntPtr psa = (IntPtr)value.Data;
            int lower, upper;
            if (SafeArrayGetLBound(psa, 1, out lower) < 0 || SafeArrayGetUBound(psa, 1, out upper) < 0 || upper < lower)
                return new byte[0];

            byte[] bytes = new byte[upper - lower + 1];
            IntPtr data;
            if (SafeArrayAccessData(psa, out data) < 0)
                return null;

            try
            {
                Marshal.Copy(data, bytes, 0, bytes.Length);
            }
            finally
            {
                SafeArrayUnaccessData(psa);
            }

            return bytes;
        }

        // The element count of a one-dimensional SAFEARRAY property of this element type
        private static bool TryReadArray(IntPtr obj, string property, ushort elementType, out Variant value, out IntPtr psa, out int count)
        {
            psa = IntPtr.Zero;
            count = 0;
            int cimType;
            if (!TryGet(obj, property, out value, out cimType))
                return false;

            if (value.Vt != (VT_ARRAY | elementType) || value.Data == 0)
                return false;

            psa = (IntPtr)value.Data;
            int lower, upper;
            if (SafeArrayGetLBound(psa, 1, out lower) < 0 || SafeArrayGetUBound(psa, 1, out upper) < 0)
                return false;

            count = upper >= lower ? upper - lower + 1 : 0;
            return true;
        }

        public static uint[] GetUIntArray(IntPtr obj, string property)
        {
            Variant value;
            IntPtr psa;
            int count;
            bool ok = TryReadArray(obj, property, VT_I4, out value, out psa, out count);

            try
            {
                if (!ok)
                    return null;

                uint[] result = new uint[count];
                if (count > 0)
                {
                    IntPtr data;
                    if (SafeArrayAccessData(psa, out data) < 0)
                        return null;

                    try
                    {
                        int[] raw = new int[count];
                        Marshal.Copy(data, raw, 0, count);
                        for (int i = 0; i < count; i++)
                            result[i] = unchecked((uint)raw[i]);
                    }
                    finally
                    {
                        SafeArrayUnaccessData(psa);
                    }
                }

                return result;
            }
            finally
            {
                VariantClear(ref value);
            }
        }

        public static string[] GetStringArray(IntPtr obj, string property)
        {
            Variant value;
            IntPtr psa;
            int count;
            bool ok = TryReadArray(obj, property, VT_BSTR, out value, out psa, out count);

            try
            {
                if (!ok)
                    return null;

                string[] result = new string[count];
                if (count > 0)
                {
                    IntPtr data;
                    if (SafeArrayAccessData(psa, out data) < 0)
                        return null;

                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr bstr = Marshal.ReadIntPtr(data, i * IntPtr.Size);
                            result[i] = bstr != IntPtr.Zero ? Marshal.PtrToStringBSTR(bstr) : null;
                        }
                    }
                    finally
                    {
                        SafeArrayUnaccessData(psa);
                    }
                }

                return result;
            }
            finally
            {
                VariantClear(ref value);
            }
        }

        /// <summary>An embedded object property, as an IWbemClassObject to release; zero when there is none.</summary>
        public static IntPtr GetObjectProperty(IntPtr obj, string property)
        {
            Variant value;
            int cimType;
            if (!TryGet(obj, property, out value, out cimType))
                return IntPtr.Zero;

            try
            {
                return value.Vt == VT_UNKNOWN && value.Data != 0 ? QueryClassObject((IntPtr)value.Data) : IntPtr.Zero;
            }
            finally
            {
                VariantClear(ref value);
            }
        }

        // IUnknown::QueryInterface (slot 0)
        private static IntPtr QueryClassObject(IntPtr unknown)
        {
            Guid iid = IID_IWbemClassObject;
            IntPtr result;
            int hr = Marshal.GetDelegateForFunctionPointer<QueryInterfaceFn>(Slot(unknown, 0))(unknown, ref iid, out result);
            return hr >= 0 ? result : IntPtr.Zero;
        }

        /// <summary>A property as a plain value, by its CIM type. Null for types that aren't supported.</summary>
        public static object GetValue(IntPtr obj, string property)
        {
            Variant value;
            int cimType;
            if (!TryGet(obj, property, out value, out cimType))
                return null;

            try
            {
                unchecked
                {
                    if (value.Vt == (VT_ARRAY | VT_UI1))
                        return ReadBytes(value);

                    switch (value.Vt)
                    {
                        case VT_BSTR:
                            return value.Data != 0 ? Marshal.PtrToStringBSTR((IntPtr)value.Data) : null;
                        case VT_BOOL:
                            return (short)value.Data != 0;
                        case VT_I4:
                            // The variant doesn't tell signed from unsigned: the CIM type does
                            return cimType == VT_UI4 ? (object)(uint)value.Data : (int)value.Data;
                        case VT_UI4:
                            return (uint)value.Data;
                        case VT_I2:
                            return cimType == VT_UI2 ? (object)(ushort)value.Data : (short)value.Data;
                        case VT_UI2:
                            return (ushort)value.Data;
                        case VT_I1:
                            return (sbyte)value.Data;
                        case VT_UI1:
                            return (byte)value.Data;
                        default:
                            return null;
                    }
                }
            }
            finally
            {
                VariantClear(ref value);
            }
        }

        // IWbemClassObject::Put, slot 5
        private static bool Put(IntPtr obj, string property, ref Variant value)
        {
            IntPtr name = Marshal.StringToCoTaskMemUni(property);
            try
            {
                return Marshal.GetDelegateForFunctionPointer<PutFn>(Slot(obj, 5))(obj, name, 0, ref value, 0) >= 0;
            }
            finally
            {
                Marshal.FreeCoTaskMem(name);
            }
        }

        public static bool PutUInt(IntPtr obj, string property, uint arg)
        {
            Variant value = default(Variant);
            value.Vt = VT_I4; // a uint32 property takes VT_I4
            value.Data = unchecked((int)arg);
            return Put(obj, property, ref value);
        }

        public static bool PutBytes(IntPtr obj, string property, byte[] data)
        {
            IntPtr psa = SafeArrayCreateVector(VT_UI1, 0, (uint)data.Length);
            if (psa == IntPtr.Zero)
                return false;

            try
            {
                IntPtr target;
                if (SafeArrayAccessData(psa, out target) < 0)
                    return false;

                try
                {
                    Marshal.Copy(data, 0, target, data.Length);
                }
                finally
                {
                    SafeArrayUnaccessData(psa);
                }

                Variant value = default(Variant);
                value.Vt = VT_ARRAY | VT_UI1;
                value.Data = (long)psa;

                // Put copies the array
                return Put(obj, property, ref value);
            }
            finally
            {
                SafeArrayDestroy(psa);
            }
        }

        // ---- apartment ----

        /// <summary>Runs a job in the multithreaded apartment: inline when the calling thread is one, else on a worker thread.</summary>
        public static class Mta
        {
            private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

            private static readonly object RunLock = new object();
            private static readonly object Gate = new object();
            private static Thread _thread;
            private static Func<object> _job;
            private static object _result;
            private static Exception _error;
            private static bool _done;

            public static T Invoke<T>(Func<T> job)
            {
                // COINIT_MULTITHREADED. S_FALSE means the thread already was an MTA one.
                int hr = CoInitializeEx(IntPtr.Zero, 0);
                if (hr != RPC_E_CHANGED_MODE)
                    return job();

                lock (RunLock)
                {
                    lock (Gate)
                    {
                        if (_thread == null)
                        {
                            _thread = new Thread(Loop);
                            _thread.IsBackground = true;
                            _thread.Name = "WMI";
                            _thread.SetApartmentState(ApartmentState.MTA);
                            _thread.Start();
                        }

                        _job = delegate { return job(); };
                        _error = null;
                        _result = null;
                        _done = false;
                        Monitor.PulseAll(Gate);

                        while (!_done)
                            Monitor.Wait(Gate);

                        if (_error != null)
                            throw new InvalidOperationException(_error.Message, _error);

                        return (T)_result;
                    }
                }
            }

            private static void Loop()
            {
                CoInitializeEx(IntPtr.Zero, 0);

                while (true)
                {
                    Func<object> job;
                    lock (Gate)
                    {
                        while (_job == null)
                            Monitor.Wait(Gate);

                        job = _job;
                        _job = null;
                    }

                    object result = null;
                    Exception error = null;
                    try
                    {
                        result = job();
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                    }

                    lock (Gate)
                    {
                        _result = result;
                        _error = error;
                        _done = true;
                        Monitor.PulseAll(Gate);
                    }
                }
            }
        }
    }

    internal sealed class NativeWmiOutput : IWmiOutput
    {
        private IntPtr _object;

        public NativeWmiOutput(IntPtr obj)
        {
            _object = obj;
        }

        private T Run<T>(Func<IntPtr, T> read, T fallback)
        {
            try
            {
                return NativeWmi.Mta.Invoke(delegate { return _object == IntPtr.Zero ? fallback : read(_object); });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {ex.Message}");
                return fallback;
            }
        }

        public bool TryGetUInt32(string name, out uint value)
        {
            uint result = 0;
            bool ok = Run(delegate (IntPtr obj) { return NativeWmi.TryGetUInt(obj, name, out result); }, false);
            value = ok ? result : 0;
            return ok;
        }

        public string GetString(string name)
        {
            return Run(delegate (IntPtr obj) { return NativeWmi.GetString(obj, name); }, (string)null);
        }

        public byte[] GetBytes(string name)
        {
            return Run(delegate (IntPtr obj) { return NativeWmi.GetBytes(obj, name); }, (byte[])null);
        }

        public uint[] GetUInt32Array(string name)
        {
            return Run(delegate (IntPtr obj) { return NativeWmi.GetUIntArray(obj, name); }, (uint[])null);
        }

        public string[] GetStringArray(string name)
        {
            return Run(delegate (IntPtr obj) { return NativeWmi.GetStringArray(obj, name); }, (string[])null);
        }

        public IWmiOutput GetObject(string name)
        {
            IntPtr child = Run(delegate (IntPtr obj) { return NativeWmi.GetObjectProperty(obj, name); }, IntPtr.Zero);
            return child != IntPtr.Zero ? new NativeWmiOutput(child) : null;
        }

        public object GetValue(string name)
        {
            return Run(delegate (IntPtr obj) { return NativeWmi.GetValue(obj, name); }, (object)null);
        }

        public void Dispose()
        {
            IntPtr obj = Interlocked.Exchange(ref _object, IntPtr.Zero);
            if (obj == IntPtr.Zero)
                return;

            try
            {
                NativeWmi.Mta.Invoke(delegate { NativeWmi.Release(obj); return true; });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {ex.Message}");
            }
        }
    }

    internal sealed class NativeWmiInstance : IWmiInstance
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, IntPtr> _inSignatures = new Dictionary<string, IntPtr>();
        private IntPtr _services;
        private IntPtr _classObject;
        private string _path;
        private bool _disposed;

        private NativeWmiInstance()
        {
        }

        public string InstanceName { get; private set; }

        public static IWmiInstance TryOpen(string scope, string className)
        {
            NativeWmiInstance instance = new NativeWmiInstance();
            bool opened;

            try
            {
                opened = NativeWmi.Mta.Invoke(delegate { return instance.Open(scope, className); });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {className}: {ex.Message}");
                opened = false;
            }

            if (!opened)
            {
                instance.Dispose();
                return null;
            }

            return instance;
        }

        // Connects and finds the first instance of the class. False when there is none.
        private bool Open(string scope, string className)
        {
            _services = NativeWmi.Connect(scope);
            if (_services == IntPtr.Zero)
                return false;

            // The class may not exist at all: the query then fails
            IntPtr first = NativeWmi.QueryFirst(_services, "SELECT * FROM " + className);
            if (first == IntPtr.Zero)
                return false;

            try
            {
                // __RELPATH is the correctly escaped object path of the instance
                _path = NativeWmi.GetString(first, "__RELPATH");
                InstanceName = NativeWmi.GetString(first, "InstanceName");
            }
            finally
            {
                NativeWmi.Release(first);
            }

            if (string.IsNullOrEmpty(_path))
                return false;

            // The class object gives the in-parameter definitions of the methods
            _classObject = NativeWmi.GetObject(_services, className);
            return _classObject != IntPtr.Zero;
        }

        public IWmiOutput Invoke(string method)
        {
            return Call(method, null, 0, null);
        }

        public IWmiOutput Invoke(string method, string inParam, uint arg)
        {
            return Call(method, inParam, arg, null);
        }

        public IWmiOutput InvokeBytes(string method, string inParam, byte[] data)
        {
            return data == null ? null : Call(method, inParam, 0, data);
        }

        private IWmiOutput Call(string method, string inParam, uint arg, byte[] data)
        {
            try
            {
                IntPtr output = NativeWmi.Mta.Invoke(delegate
                {
                    lock (_sync)
                    {
                        return _disposed ? IntPtr.Zero : CallMethod(method, inParam, arg, data);
                    }
                });

                return output != IntPtr.Zero ? new NativeWmiOutput(output) : null;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {method}: {ex.Message}");
                return null;
            }
        }

        // Calls the method on the instance; returns its output object (to release) or zero
        private IntPtr CallMethod(string method, string inParam, uint arg, byte[] data)
        {
            IntPtr inInstance = IntPtr.Zero;
            IntPtr methodName = IntPtr.Zero;
            IntPtr objectPath = IntPtr.Zero;

            try
            {
                if (!string.IsNullOrEmpty(inParam))
                {
                    IntPtr signature = GetInSignature(method);
                    if (signature == IntPtr.Zero)
                        return IntPtr.Zero;

                    // IWbemClassObject::SpawnInstance, slot 15
                    IntPtr spawned;
                    if (Marshal.GetDelegateForFunctionPointer<NativeWmi.SpawnInstanceFn>(NativeWmi.Slot(signature, 15))(signature, 0, out spawned) < 0
                        || spawned == IntPtr.Zero)
                        return IntPtr.Zero;

                    inInstance = spawned;

                    bool put = data != null
                        ? NativeWmi.PutBytes(inInstance, inParam, data)
                        : NativeWmi.PutUInt(inInstance, inParam, arg);
                    if (!put)
                        return IntPtr.Zero;
                }

                objectPath = Marshal.StringToBSTR(_path);
                methodName = Marshal.StringToBSTR(method);

                // IWbemServices::ExecMethod, slot 24
                IntPtr outObject;
                int hr = Marshal.GetDelegateForFunctionPointer<NativeWmi.ExecMethodFn>(NativeWmi.Slot(_services, 24))(
                    _services, objectPath, methodName, 0, IntPtr.Zero, inInstance, out outObject, IntPtr.Zero);
                return hr >= 0 ? outObject : IntPtr.Zero;
            }
            finally
            {
                if (objectPath != IntPtr.Zero)
                    Marshal.FreeBSTR(objectPath);

                if (methodName != IntPtr.Zero)
                    Marshal.FreeBSTR(methodName);

                NativeWmi.Release(inInstance);
            }
        }

        // IWbemClassObject::GetMethod, slot 19, cached per method
        private IntPtr GetInSignature(string method)
        {
            IntPtr signature;
            if (_inSignatures.TryGetValue(method, out signature))
                return signature;

            IntPtr inSignature, outSignature;
            IntPtr name = Marshal.StringToCoTaskMemUni(method);
            int hr;
            try
            {
                hr = Marshal.GetDelegateForFunctionPointer<NativeWmi.GetMethodFn>(NativeWmi.Slot(_classObject, 19))(
                    _classObject, name, 0, out inSignature, out outSignature);
            }
            finally
            {
                Marshal.FreeCoTaskMem(name);
            }

            if (hr < 0)
                return IntPtr.Zero;

            NativeWmi.Release(outSignature);
            if (inSignature != IntPtr.Zero)
                _inSignatures[method] = inSignature;

            return inSignature;
        }

        public void Dispose()
        {
            try
            {
                NativeWmi.Mta.Invoke(delegate
                {
                    lock (_sync)
                    {
                        if (_disposed)
                            return true;

                        _disposed = true;
                        foreach (IntPtr signature in _inSignatures.Values)
                            NativeWmi.Release(signature);

                        _inSignatures.Clear();
                        NativeWmi.Release(_classObject);
                        NativeWmi.Release(_services);
                        _classObject = IntPtr.Zero;
                        _services = IntPtr.Zero;
                        return true;
                    }
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {ex.Message}");
            }
        }

        public static List<string> GetNamespaces(string root)
        {
            List<string> namespaces = new List<string>();
            try
            {
                NativeWmi.Mta.Invoke(delegate { CollectNamespaces(root, namespaces); return true; });
                namespaces.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {ex.Message}");
            }

            return namespaces;
        }

        private static void CollectNamespaces(string root, List<string> namespaces)
        {
            IntPtr services = NativeWmi.Connect(root);
            if (services == IntPtr.Zero)
                return;

            List<string> names;
            try
            {
                names = NativeWmi.QueryStrings(services, "SELECT * FROM __NAMESPACE", "Name");
            }
            finally
            {
                NativeWmi.Release(services);
            }

            foreach (string name in names)
            {
                string full = root + "\\" + name;
                namespaces.Add(full);
                CollectNamespaces(full, namespaces);
            }
        }

        public static List<string> GetClassNames(string scope)
        {
            List<string> classes = new List<string>();
            try
            {
                classes = NativeWmi.Mta.Invoke(delegate
                {
                    IntPtr services = NativeWmi.Connect(scope);
                    if (services == IntPtr.Zero)
                        return new List<string>();

                    try
                    {
                        return NativeWmi.QueryStrings(services, "SELECT * FROM meta_class", "__CLASS");
                    }
                    finally
                    {
                        NativeWmi.Release(services);
                    }
                });
                classes.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"WMI: {ex.Message}");
            }

            return classes;
        }
    }
}
#endif
