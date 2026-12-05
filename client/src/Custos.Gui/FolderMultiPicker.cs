#if CUSTOS_LEGACY
using System.Runtime.InteropServices;
#endif

namespace Custos.Gui;

/// <summary>Windows' folder picker supports selecting several folders since Vista. WinForms exposes this after .NET 6.</summary>
internal static class FolderMultiPicker
{
    public static string[] Show(IWin32Window owner, string title, string? initialFolder)
    {
#if CUSTOS_LEGACY
        try
        {
            return PickFolders(owner, title, initialFolder);
        }
        catch (COMException ex)
        {
            Ui.ShowWarning(owner, ex.Message);
            return [];
        }
#else
        using var picker = new FolderBrowserDialog
        {
            Multiselect = true,
            ShowNewFolderButton = false,
            UseDescriptionForTitle = true,
            Description = title,
        };
        if (Directory.Exists(initialFolder))
        {
            picker.InitialDirectory = initialFolder;
        }

        return picker.ShowDialog(owner) == DialogResult.OK ? picker.SelectedPaths : [];
#endif
    }

#if CUSTOS_LEGACY
    private const int UserCancelled = unchecked((int)0x800704C7);
    private const uint PickFoldersOption = 0x20;
    private const uint ForceFileSystem = 0x40;
    private const uint AllowMultiSelect = 0x200;
    private const uint FileSystemPath = 0x80058000; // SIGDN_FILESYSPATH

    private static string[] PickFolders(IWin32Window owner, string title, string? initialFolder)
    {
        var picker = (IFileOpenDialog)new FileOpenDialog();
        try
        {
            picker.GetOptions(out uint options);
            picker.SetOptions(options | PickFoldersOption | ForceFileSystem | AllowMultiSelect);
            picker.SetTitle(title);
            if (Directory.Exists(initialFolder) && SHCreateItemFromParsingName(initialFolder, IntPtr.Zero,
                typeof(IShellItem).GUID, out var initial) >= 0)
            {
                try
                {
                    picker.SetFolder(initial);
                }
                finally
                {
                    Marshal.ReleaseComObject(initial);
                }
            }

            int result = picker.Show(owner.Handle);
            if (result == UserCancelled)
            {
                return [];
            }

            Marshal.ThrowExceptionForHR(result);
            picker.GetResults(out var items);
            try
            {
                items.GetCount(out uint count);
                var paths = new string[count];
                for (uint i = 0; i < count; i++)
                {
                    items.GetItemAt(i, out var item);
                    try
                    {
                        item.GetDisplayName(FileSystemPath, out paths[i]);
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(item);
                    }
                }

                return paths;
            }
            finally
            {
                Marshal.ReleaseComObject(items);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(picker);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid interfaceId, out IShellItem item);

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialog;

    // Keep the native vtable order, including inherited IModalWindow and IFileDialog methods before GetResults.
    [ComImport, Guid("D57C7288-D4AD-4768-BE02-9D969532D960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(uint count, IntPtr filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IntPtr events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem folder);
        void SetFolder(IShellItem folder);
        void GetFolder(out IShellItem folder);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem folder, int location);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        void Close(int result);
        void SetClientGuid(in Guid id);
        void ClearClientData();
        void SetFilter(IntPtr filter);
        void GetResults(out IShellItemArray items);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(IntPtr bindContext, in Guid handler, in Guid interfaceId, out IntPtr result);
        void GetPropertyStore(int flags, in Guid interfaceId, out IntPtr store);
        void GetPropertyDescriptionList(IntPtr key, in Guid interfaceId, out IntPtr descriptions);
        void GetAttributes(int flags, uint mask, out uint attributes);
        void GetCount(out uint count);
        void GetItemAt(uint index, out IShellItem item);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr bindContext, in Guid handler, in Guid interfaceId, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string path);
    }
#endif
}
