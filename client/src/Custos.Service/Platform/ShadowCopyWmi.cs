using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Custos.Service.Platform;

/// <summary>
/// Local WMI automation supplied by Windows (wbemdisp.idl). System.Management needs the separate
/// .NET Framework 4 wminet_utils.dll, which can be absent on Windows 7 even with .NET 6 installed.
/// A session and its COM references are private to one synchronous operation.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ShadowCopyWmi : IDisposable
{
    private const string ClassName = "Win32_ShadowCopy";
    private const int NotFound = unchecked((int)0x80041002); // WBEM_E_NOT_FOUND
    private readonly List<object> _references = [];
    private readonly ISWbemServices _services;
    private readonly ISWbemNamedValueSet? _context;

    public ShadowCopyWmi()
    {
        try
        {
            // Legacy runs under WOW64 on x64 Windows. Use the native provider for every operation.
            if (Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess)
            {
                _context = Own((ISWbemNamedValueSet)new SWbemNamedValueSet());
                object architecture = 64, required = true;
                Own(_context.Add("__ProviderArchitecture", ref architecture, 0));
                Own(_context.Add("__RequiredArchitecture", ref required, 0));
            }

            var locator = Own((ISWbemLocator)new SWbemLocator());
            _services = Own(locator.ConnectServer(".", @"root\cimv2", null, null, null, null, 0, _context));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public (uint Code, string? Id) Create(string volume)
    {
        var type = Own(_services.Get(ClassName, 0, _context));
        var method = Own(Own(type.Methods_).Item("Create", 0));
        var input = Own(Own(method.InParameters).SpawnInstance_(0));
        var arguments = Own(input.Properties_);
        Own(arguments.Item("Volume", 0)).Value = volume;
        Own(arguments.Item("Context", 0)).Value = "ClientAccessible";

        var result = Own(_services.ExecMethod(ClassName, "Create", input, 0, _context));
        var values = Own(result.Properties_);
        uint code = Convert.ToUInt32(Own(values.Item("ReturnValue", 0)).Value, CultureInfo.InvariantCulture);
        return (code, code == 0 ? Own(values.Item("ShadowID", 0)).Value as string : null);
    }

    public string? Device(Guid id)
    {
        try
        {
            var shadow = Own(_services.Get(Instance(id), 0, _context));
            return Own(Own(shadow.Properties_).Item("DeviceObject", 0)).Value as string;
        }
        catch (COMException ex) when (ex.HResult == NotFound)
        {
            return null;
        }
    }

    public bool Delete(Guid id)
    {
        try
        {
            _services.Delete(Instance(id), 0, _context);
            return true;
        }
        catch (COMException ex) when (ex.HResult == NotFound)
        {
            return false;
        }
    }

    // Only address the exact object returned by Create, including during crash recovery.
    private static string Instance(Guid id) => $@"{ClassName}.ID=""{id:B}""";

    private T Own<T>(T value) where T : class
    {
        _references.Add(value);
        return value;
    }

    public void Dispose()
    {
        for (int i = _references.Count - 1; i >= 0; i--)
        {
            Marshal.ReleaseComObject(_references[i]);
        }
        _references.Clear();
    }

    // Only the automation members used above. DISPIDs are independent of vtable layout and process bitness.
    [ComImport, Guid("76A64158-CB41-11D1-8B02-00600806D9B6")]
    private class SWbemLocator;

    [ComImport, Guid("9AED384E-CE8B-11D1-8B05-00600806D9B6")]
    private class SWbemNamedValueSet;

    [ComImport, Guid("CF2376EA-CE8C-11D1-8B05-00600806D9B6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ISWbemNamedValueSet
    {
        [DispId(2)]
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object Add(string name, [In] ref object value, int flags);
    }

    [ComImport, Guid("76A6415B-CB41-11D1-8B02-00600806D9B6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ISWbemLocator
    {
        [DispId(1)]
        ISWbemServices ConnectServer(string server, string ns, string? user, string? password, string? locale,
            string? authority, int flags, [MarshalAs(UnmanagedType.IDispatch)] object? context);
    }

    [ComImport, Guid("76A6415C-CB41-11D1-8B02-00600806D9B6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ISWbemServices
    {
        [DispId(1)] ISWbemObject Get(string path, int flags, [MarshalAs(UnmanagedType.IDispatch)] object? context);
        [DispId(3)] void Delete(string path, int flags, [MarshalAs(UnmanagedType.IDispatch)] object? context);
        [DispId(17)] ISWbemObject ExecMethod(string path, string name, [MarshalAs(UnmanagedType.IDispatch)] object input,
            int flags, [MarshalAs(UnmanagedType.IDispatch)] object? context);
    }

    [ComImport, Guid("76A6415A-CB41-11D1-8B02-00600806D9B6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ISWbemObject
    {
        [DispId(18)] ISWbemObject SpawnInstance_(int flags);
        [DispId(21)] ISWbemPropertySet Properties_ { get; }
        [DispId(22)] ISWbemMethodSet Methods_ { get; }
    }

    [ComImport, Guid("C93BA292-D955-11D1-8B09-00600806D9B6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ISWbemMethodSet
    {
        [DispId(0)] ISWbemMethod Item(string name, int flags);
    }

    [ComImport, Guid("422E8E90-D955-11D1-8B09-00600806D9B6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ISWbemMethod
    {
        [DispId(3)] ISWbemObject InParameters { get; }
    }

    [ComImport, Guid("DEA0A7B2-D4BA-11D1-8B09-00600806D9B6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ISWbemPropertySet
    {
        [DispId(0)] ISWbemProperty Item(string name, int flags);
    }

    [ComImport, Guid("1A388F98-D4BA-11D1-8B09-00600806D9B6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface ISWbemProperty
    {
        [DispId(0)] object? Value { get; set; }
    }
}
