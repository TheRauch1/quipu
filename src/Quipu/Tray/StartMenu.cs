using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;

namespace Quipu.Tray;

/// <summary>
/// Keeps a "Quipu" shortcut in the user's Start menu, so Windows search and the app list find it.
/// Quipu is a single loose exe with no installer, so nothing else would create one. The shortcut is
/// refreshed on every start (it follows the exe if you move it) unless it was turned off in the tray menu.
/// </summary>
public static class StartMenu
{
    private const string SettingsKey = @"Software\Quipu";
    private const string OptOutValue = "NoStartMenuShortcut";

    public static string ShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Quipu.lnk");

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            return key?.GetValue(OptOutValue) is not int i || i == 0;
        }
    }

    /// <summary>Creates or updates the shortcut, unless the user turned it off. Never throws.</summary>
    public static void Ensure(string? configArg, ILogger? log = null)
    {
        if (!Enabled) return;
        try { Write(configArg); }
        catch (Exception ex) { log?.LogWarning(ex, "Could not create the Start menu shortcut {Path}", ShortcutPath); }
    }

    /// <summary>Turns the shortcut on (creates it) or off (deletes it and remembers that).</summary>
    public static void SetEnabled(bool enable, string? configArg)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(SettingsKey))
            key.SetValue(OptOutValue, enable ? 0 : 1, RegistryValueKind.DWord);
        if (enable) Write(configArg);
        else if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath);
    }

    private static void Write(string? configArg)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("unknown exe path");
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(exe);
        link.SetArguments(configArg is null ? "" : $"--config \"{configArg}\"");
        link.SetWorkingDirectory(Path.GetDirectoryName(exe)!);
        link.SetDescription("Quipu: llama.cpp manager (opens the dashboard)");
        link.SetIconLocation(exe, 0); // the icon embedded in Quipu.exe (ApplicationIcon)
        Directory.CreateDirectory(Path.GetDirectoryName(ShortcutPath)!);
        ((IPersistFile)link).Save(ShortcutPath, true);
        Marshal.FinalReleaseComObject(link);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
