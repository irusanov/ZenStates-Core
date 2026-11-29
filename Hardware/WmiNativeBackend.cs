#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace ZenStates.Core.Hardware
{
    /// <summary>
    /// The WMI COM interfaces (wbemcli.h) called through raw vtable pointers: no System.Management, no
    /// runtime COM marshalling and no reflection, so it works in a Native AOT build. WMI objects are
    /// only used from the multithreaded apartment: a caller on an STA thread (the WPF UI thread) is
    /// handed over to one background MTA thread, because an object created in an STA can't be used
    /// from another thread.
    /// </summary>
    internal static unsafe class NativeWmi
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

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

        [DllImport("ole32.dll")]
        private static extern int CoInitializeSecurity(IntPtr pSecDesc, int cAuthSvc, IntPtr asAuthSvc, IntPtr reserved1,
            uint authnLevel, uint impLevel, IntPtr authList, uint capabilities, IntPtr reserved3);

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(Guid* rclsid, IntPtr pUnkOuter, uint clsContext, Guid* riid, IntPtr* ppv);

        [DllImport("ole32.dll")]
        private static extern int CoSetProxyBlanket(IntPtr proxy, uint authnSvc, uint authzSvc, IntPtr serverPrincName,
            uint authnLevel, uint impLevel, IntPtr authInfo, uint capabilities);

        [DllImport("oleaut32.dll")]
        private static extern int VariantClear(Variant* variant);

        [DllImport("oleaut32.dll")]
        private static extern IntPtr SafeArrayCreateVector(ushort vt, int lowerBound, uint elements);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayDestroy(IntPtr psa);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayAccessData(IntPtr psa, void** data);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayUnaccessData(IntPtr psa);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayGetLBound(IntPtr psa, uint dim, int* bound);

        [DllImport("oleaut32.dll")]
        private static extern int SafeArrayGetUBound(IntPtr psa, uint dim, int* bound);

        private static int _securityInitialized;

        // ---- COM helpers ----

        public static void* Slot(IntPtr com, int index)
        {
            return (*(void***)com)[index];
        }

        public static void Release(IntPtr com)
        {
            if (com != IntPtr.Zero)
                ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(com, 2))(com);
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
            if (CoCreateInstance(&clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, &iid, &locator) < 0 || locator == IntPtr.Zero)
                return IntPtr.Zero;

            IntPtr resource = Marshal.StringToBSTR(scope);
            try
            {
                // slot 3: ConnectServer(resource, user, password, locale, securityFlags, authority, context, out services)
                IntPtr services;
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr, IntPtr*, int>)Slot(locator, 3))(
                    locator, resource, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, &services);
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
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr*, int>)Slot(services, 20))(
                    services, language, text, WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY, IntPtr.Zero, &enumerator);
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
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, uint, IntPtr*, uint*, int>)Slot(enumerator, 4))(
                enumerator, WBEM_INFINITE, 1, &obj, &returned);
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
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, IntPtr, IntPtr*, IntPtr, int>)Slot(services, 6))(
                    services, bstr, 0, IntPtr.Zero, &obj, IntPtr.Zero);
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
            Variant v = default;
            int type;
            int hr;
            fixed (char* name = property)
            {
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, char*, int, Variant*, int*, int*, int>)Slot(obj, 4))(
                    obj, name, 0, &v, &type, null);
            }

            value = v;
            cimType = hr >= 0 ? type : 0;
            return hr >= 0;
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
                VariantClear(&value);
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
                VariantClear(&value);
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
                VariantClear(&value);
            }
        }

        private static byte[] ReadBytes(Variant value)
        {
            if (value.Vt != (VT_ARRAY | VT_UI1) || value.Data == 0)
                return null;

            IntPtr psa = (IntPtr)value.Data;
            int lower, upper;
            if (SafeArrayGetLBound(psa, 1, &lower) < 0 || SafeArrayGetUBound(psa, 1, &upper) < 0 || upper < lower)
                return new byte[0];

            byte[] bytes = new byte[upper - lower + 1];
            void* data;
            if (SafeArrayAccessData(psa, &data) < 0)
                return null;

            try
            {
                Marshal.Copy((IntPtr)data, bytes, 0, bytes.Length);
            }
            finally
            {
                SafeArrayUnaccessData(psa);
            }

            return bytes;
        }

        // The elements of a one-dimensional SAFEARRAY of 32-bit integers or BSTRs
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
            if (SafeArrayGetLBound(psa, 1, &lower) < 0 || SafeArrayGetUBound(psa, 1, &upper) < 0)
                return false;

            count = upper >= lower ? upper - lower + 1 : 0;
            return true;
        }

        public static uint[] GetUIntArray(IntPtr obj, string property)
        {
            Variant value;
            IntPtr psa;
            int count;
            if (!TryReadArray(obj, property, VT_I4, out value, out psa, out count))
            {
                // Not an int array (or missing): nothing to clear when Get failed, clear otherwise
                VariantClear(&value);
                return null;
            }

            try
            {
                uint[] result = new uint[count];
                void* data;
                if (count > 0)
                {
                    if (SafeArrayAccessData(psa, &data) < 0)
                        return null;

                    try
                    {
                        for (int i = 0; i < count; i++)
                            result[i] = ((uint*)data)[i];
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
                VariantClear(&value);
            }
        }

        public static string[] GetStringArray(IntPtr obj, string property)
        {
            Variant value;
            IntPtr psa;
            int count;
            if (!TryReadArray(obj, property, VT_BSTR, out value, out psa, out count))
            {
                VariantClear(&value);
                return null;
            }

            try
            {
                string[] result = new string[count];
                void* data;
                if (count > 0)
                {
                    if (SafeArrayAccessData(psa, &data) < 0)
                        return null;

                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr bstr = ((IntPtr*)data)[i];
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
                VariantClear(&value);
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
                VariantClear(&value);
            }
        }

        // IUnknown::QueryInterface (slot 0)
        private static IntPtr QueryClassObject(IntPtr unknown)
        {
            Guid iid = IID_IWbemClassObject;
            IntPtr result;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(unknown, 0))(unknown, &iid, &result);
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
                VariantClear(&value);
            }
        }

        // IWbemClassObject::Put, slot 5
        public static bool PutUInt(IntPtr obj, string property, uint arg)
        {
            Variant value = default;
            value.Vt = VT_I4; // a uint32 property takes VT_I4
            value.Data = unchecked((int)arg);
            fixed (char* name = property)
            {
                return ((delegate* unmanaged[Stdcall]<IntPtr, char*, int, Variant*, int, int>)Slot(obj, 5))(obj, name, 0, &value, 0) >= 0;
            }
        }

        public static bool PutBytes(IntPtr obj, string property, byte[] data)
        {
            IntPtr psa = SafeArrayCreateVector(VT_UI1, 0, (uint)data.Length);
            if (psa == IntPtr.Zero)
                return false;

            try
            {
                void* target;
                if (SafeArrayAccessData(psa, &target) < 0)
                    return false;

                try
                {
                    Marshal.Copy(data, 0, (IntPtr)target, data.Length);
                }
                finally
                {
                    SafeArrayUnaccessData(psa);
                }

                Variant value = default;
                value.Vt = VT_ARRAY | VT_UI1;
                value.Data = (long)psa;
                fixed (char* name = property)
                {
                    // Put copies the array
                    return ((delegate* unmanaged[Stdcall]<IntPtr, char*, int, Variant*, int, int>)Slot(obj, 5))(obj, name, 0, &value, 0) >= 0;
                }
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

    internal sealed unsafe class NativeWmiOutput : IWmiOutput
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

    internal sealed unsafe class NativeWmiInstance : IWmiInstance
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
                    if (((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)NativeWmi.Slot(signature, 15))(signature, 0, &spawned) < 0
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
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int, IntPtr, IntPtr, IntPtr*, IntPtr, int>)NativeWmi.Slot(_services, 24))(
                    _services, objectPath, methodName, 0, IntPtr.Zero, inInstance, &outObject, IntPtr.Zero);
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
            int hr;
            fixed (char* name = method)
            {
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, char*, int, IntPtr*, IntPtr*, int>)NativeWmi.Slot(_classObject, 19))(
                    _classObject, name, 0, &inSignature, &outSignature);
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
