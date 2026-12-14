#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;

namespace LenzDev.EditorCustomizer
{
    /// <summary>
    /// On Windows, the title bar and the drop-down menus of Unity's windows are drawn by Windows,
    /// not by Unity, so they stay light even with Unity's dark theme. This asks Windows to draw them
    /// dark for this process:
    /// - Title bars: the documented DWM "immersive dark mode" attribute; on Windows 11 the caption is
    ///   also tinted to Unity's own toolbar color so the two meet without a seam.
    /// - Drop-down and context menus: uxtheme's preferred app mode (undocumented, the same switch
    ///   Windows' own apps use; Windows 10 1903+). If it isn't there, menus simply stay as they were.
    /// The menu strip itself (File, Edit, ...) can't be themed by Windows and stays light.
    /// Nothing here hooks Unity's window procedure, so script reloads can't leave Windows holding
    /// a stale callback.
    /// </summary>
    [InitializeOnLoad]
    internal static class WindowsDarkChrome
    {
        private const string PrefKey = "LenzDev_DarkWindowChrome";
        private const string MenuPath = "Tools/LenzDev/Editor Enhancer/Dark Window Title Bars";
        private const double ScanIntervalSeconds = 1.0;

        // Unity's dark-theme toolbar and text tones, as COLORREF (0x00BBGGRR).
        private const uint CaptionColor = 0x00191919;
        private const uint CaptionTextColor = 0x00D2D2D2;
        private const uint DwmColorDefault = 0xFFFFFFFF;

        private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaBorderColor = 34;
        private const int DwmwaCaptionColor = 35;
        private const int DwmwaTextColor = 36;

        private const int Windows10_1903 = 18362;
        private const int Windows10_20H1 = 19041;
        private const int Windows11 = 22000;

        private enum PreferredAppMode
        {
            Default = 0,
            ForceDark = 2,
        }

        private static readonly HashSet<IntPtr> Applied = new HashSet<IntPtr>();
        private static readonly int ProcessId = Process.GetCurrentProcess().Id;
        private static readonly int WindowsBuild = ReadWindowsBuild();

        private static double _nextScan;
        private static bool _appliedDark;
        private static EnumWindowsProc _enumCallback;

        static WindowsDarkChrome()
        {
            EditorApplication.update += Tick;
            EditorApplication.delayCall += () => Refresh(true);
        }

        /// <summary>On by default; applied as soon as it changes.</summary>
        internal static bool Enabled
        {
            get => EditorPrefs.GetBool(PrefKey, true);
            set
            {
                EditorPrefs.SetBool(PrefKey, value);
                Refresh(true);
            }
        }

        // Follows Unity's own theme: a light-skin Editor keeps light Windows chrome.
        private static bool WantDark => Enabled && EditorGUIUtility.isProSkin;

        [MenuItem(MenuPath, priority = 100)]
        private static void Toggle()
        {
            Enabled = !Enabled;
        }

        [MenuItem(MenuPath, true)]
        private static bool ToggleValidate()
        {
            Menu.SetChecked(MenuPath, Enabled);
            return true;
        }

        private static void Tick()
        {
            if (EditorApplication.timeSinceStartup < _nextScan)
                return;

            _nextScan = EditorApplication.timeSinceStartup + ScanIntervalSeconds;
            Refresh(WantDark != _appliedDark);
        }

        // Re-applies to every window when the wanted state changed; otherwise only to windows
        // that appeared since the last scan (floating windows, dialogs, Preferences, ...).
        private static void Refresh(bool all)
        {
            if (WindowsBuild < Windows10_1903)
                return;

            bool dark = WantDark;
            if (all || dark != _appliedDark)
            {
                Applied.Clear();
                ApplyAppMode(dark);
            }

            _appliedDark = dark;
            Applied.RemoveWhere(hwnd => !IsWindow(hwnd));

            try
            {
                _enumCallback = OnWindow;
                EnumWindows(_enumCallback, IntPtr.Zero);
            }
            finally
            {
                _enumCallback = null;
            }
        }

        private static bool OnWindow(IntPtr hwnd, IntPtr _)
        {
            if (Applied.Contains(hwnd) || !IsWindowVisible(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != ProcessId)
                return true;

            // Only framed windows have a title bar to theme; skip tooltips, popups and helpers.
            long style = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
            if ((style & WsCaption) != WsCaption)
                return true;

            ApplyToWindow(hwnd, _appliedDark);
            Applied.Add(hwnd);
            return true;
        }

        private static void ApplyToWindow(IntPtr hwnd, bool dark)
        {
            UxTheme.AllowDarkModeForWindow(hwnd, dark);

            int on = dark ? 1 : 0;
            int attribute = WindowsBuild >= Windows10_20H1 ? DwmwaUseImmersiveDarkMode : DwmwaUseImmersiveDarkModeBefore20H1;
            DwmSetWindowAttribute(hwnd, attribute, ref on, sizeof(int));

            if (WindowsBuild >= Windows11)
            {
                uint caption = dark ? CaptionColor : DwmColorDefault;
                uint text = dark ? CaptionTextColor : DwmColorDefault;
                DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(uint));
                DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref caption, sizeof(uint));
                DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(uint));
            }

            // Windows 10 only redraws the frame on its next activation unless asked to.
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }

        private static void ApplyAppMode(bool dark)
        {
            UxTheme.SetPreferredAppMode(dark ? PreferredAppMode.ForceDark : PreferredAppMode.Default);
            UxTheme.FlushMenuThemes();
        }

        private static int ReadWindowsBuild()
        {
            var info = new OsVersionInfo { Size = Marshal.SizeOf<OsVersionInfo>() };
            return RtlGetVersion(ref info) == 0 ? info.BuildNumber : 0;
        }

        // ---------------------------------------------------------------- uxtheme (by ordinal)

        /// <summary>
        /// uxtheme exports these by ordinal only. Their meaning is stable from Windows 10 1903 on,
        /// which is the only range they are looked up in; a missing export leaves menus untouched.
        /// </summary>
        private static class UxTheme
        {
            private delegate int SetPreferredAppModeFn(int mode);
            private delegate void FlushMenuThemesFn();
            private delegate bool AllowDarkModeForWindowFn(IntPtr hwnd, bool allow);

            private static readonly SetPreferredAppModeFn SetPreferredAppModeImpl;
            private static readonly FlushMenuThemesFn FlushMenuThemesImpl;
            private static readonly AllowDarkModeForWindowFn AllowDarkModeForWindowImpl;

            static UxTheme()
            {
                if (WindowsBuild < Windows10_1903)
                    return;

                IntPtr module = LoadLibraryExW("uxtheme.dll", IntPtr.Zero, LoadLibrarySearchSystem32);
                if (module == IntPtr.Zero)
                    return;

                SetPreferredAppModeImpl = Get<SetPreferredAppModeFn>(module, 135);
                FlushMenuThemesImpl = Get<FlushMenuThemesFn>(module, 136);
                AllowDarkModeForWindowImpl = Get<AllowDarkModeForWindowFn>(module, 133);
            }

            private static T Get<T>(IntPtr module, int ordinal) where T : Delegate
            {
                IntPtr proc = GetProcAddress(module, (IntPtr)ordinal);
                return proc == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(proc);
            }

            public static void SetPreferredAppMode(PreferredAppMode mode) => SetPreferredAppModeImpl?.Invoke((int)mode);
            public static void FlushMenuThemes() => FlushMenuThemesImpl?.Invoke();
            public static void AllowDarkModeForWindow(IntPtr hwnd, bool allow) => AllowDarkModeForWindowImpl?.Invoke(hwnd, allow);
        }

        // ---------------------------------------------------------------- Win32

        private const int GwlStyle = -16;
        private const long WsCaption = 0x00C00000;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpFrameChanged = 0x0020;
        private const uint LoadLibrarySearchSystem32 = 0x00000800;

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OsVersionInfo
        {
            public int Size;
            public int MajorVersion;
            public int MinorVersion;
            public int BuildNumber;
            public int PlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string CsdVersion;
        }

        [DllImport("ntdll.dll")]
        private static extern int RtlGetVersion(ref OsVersionInfo info);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint value, int size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string fileName, IntPtr reserved, uint flags);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
    }
}
#endif
